using System;
using FFS.Libraries.StaticEcs;
using Fixed;
using Fixed32;
using Shenanicode.Rollback;

namespace Space.GameCore;

/// <summary>An explosion for <c>PhysicsExplosion.Explode</c>, box3d's b3ExplosionDef.</summary>
public struct ExplosionDef {
	/// <summary>Mask bits to filter shapes, matched against each shape's category bits.</summary>
	public ulong MaskBits;

	/// <summary>Center of the explosion in world space.</summary>
	public FPos Position;

	/// <summary>Shapes within this distance get the full impulse.</summary>
	public FP Radius;

	/// <summary>Distance beyond <see cref="Radius"/> over which the impulse falls off linearly to zero.</summary>
	public FP Falloff;

	/// <summary>
	/// Impulse per unit of shape area facing the explosion. Negative values implode. Scaled per
	/// shape by <see cref="Shape.ExplosionScale"/>.
	/// </summary>
	public FP ImpulsePerArea;

	public static ExplosionDef Default => new() { MaskBits = ulong.MaxValue };
}

public abstract partial class Core<TWorld> where TWorld : struct, ISessionType, IWorldType {
	/// <summary>
	/// Radial impulses for explosions, ported from box3d's b3World_Explode (physics_world.c). Only
	/// dynamic bodies are affected. Each shape is pushed away from the center along the direction to
	/// its closest point, with an impulse proportional to its area facing the explosion, applied at
	/// that closest point so off-center hits also spin the body.
	///
	/// Unlike box3d, sensor shapes are skipped: they have no physical surface, and counting them
	/// would push a body with a trigger volume more than an identical body without one.
	/// </summary>
	public static class PhysicsExplosion {
		public static void Explode(BroadPhase broadPhase, in ExplosionDef def) {
			if (def.Radius < FP.Zero || def.Falloff < FP.Zero) {
				throw new ArgumentOutOfRangeException(nameof(def), "Explosion radius and falloff must not be negative.");
			}

			var extent = def.Radius + def.Falloff;
			var queryAabb = FWorldTransform.OffsetAABB(new FAABB(new FVector3(-extent, -extent, -extent), new FVector3(extent, extent, extent)), def.Position);

			var runtime = PhysicsRuntime.Get();
			var candidates = runtime.RentGidList();
			try {
				broadPhase.Query(queryAabb, def.MaskBits, BodyType.Dynamic, candidates);
				// Tree order depends on insertion history; sort so the result is deterministic.
				candidates.Sort(static (a, b) => a.Raw.CompareTo(b.Raw));
				for (var i = 0; i < candidates.Count; i++) {
					ApplyToShape(candidates[i], def);
				}
			} finally {
				runtime.Return(candidates);
			}
		}

		private static void ApplyToShape(EntityGID shapeGid, in ExplosionDef def) {
			if (!shapeGid.TryUnpack<TWorld>(out var shapeEntity) || !shapeEntity.Has<Shape>() || !shapeEntity.Has<W.Link<BodyOwner>>()) {
				return;
			}
			ref readonly var shape = ref shapeEntity.Read<Shape>();
			if (shape.ExplosionScale == FP.Zero || shape.IsSensor) {
				return;
			}
			if (!shapeEntity.Read<W.Link<BodyOwner>>().Value.TryUnpack<TWorld>(out var bodyEntity) || !bodyEntity.Has<Body>()) {
				return;
			}
			ref var body = ref bodyEntity.Ref<Body>();
			if (body.Type != BodyType.Dynamic || !BodyOperations.IsEnabled(body)) {
				return;
			}

			// Re-center the explosion into the body frame so distance and direction stay precise far
			// from the origin; everything below runs in that near-origin frame.
			var xf = body.Transform;
			var localPosition = FWorldTransform.InvTransformPoint(xf, def.Position);
			var input = new DistanceInput {
				ProxyA = shape.MakeProxy(),
				ProxyB = ShapeProxy.MakePoint(localPosition, FP.Zero),
				Transform = FTransform.Identity,
				UseRadii = true,
			};
			var cache = SimplexCache.Empty;
			var output = Distance.ShapeDistance(input, ref cache);
			if (output.Distance > def.Radius + def.Falloff) {
				return;
			}

			var closestPoint = output.Distance == FP.Zero ? shape.LocalCentroid : output.PointA;
			var direction = closestPoint - localPosition;
			direction = FVector3.LengthSqr(direction) > FP.CalculationsEpsilonSqr ? FVector3.Normalize(direction) : FVector3.Right;

			var scale = FP.One;
			if (output.Distance > def.Radius && def.Falloff > FP.Zero) {
				scale = FP.Clamp((def.Radius + def.Falloff - output.Distance) / def.Falloff, FP.Zero, FP.One);
			}

			// Saturate instead of wrapping: a strong blast on a large face passes the Q16.16 range.
			var strength = JointMath.Saturate(def.ImpulsePerArea.To64() * ProjectedArea(shape, direction).To64() * scale.To64());
			var magnitude = JointMath.Saturate(strength.To64() * shape.ExplosionScale.To64());
			var impulse = magnitude * (xf.Rotation * direction);

			// Lever arm from the center of mass to the closest point, rotated to world.
			var r = xf.Rotation * (closestPoint - body.LocalCenter);
			BodyOperations.ApplyImpulse(ref body, impulse, r.To64());

			// A character's pogo would otherwise pull it straight back down (box3d's sample launches its
			// dynamic mover after an explosion).
			CharacterMoverOperations.Launch(bodyEntity);
		}

		/// <summary>
		/// Area of <paramref name="shape"/> facing along unit <paramref name="direction"/> (body frame),
		/// box3d's b3GetShapeProjectedArea. A box shows each face's area times how squarely it faces
		/// the direction, which equals box3d's hull face sum.
		/// </summary>
		internal static FP ProjectedArea(in Shape shape, FVector3 direction) {
			switch (shape.Type) {
				case ShapeType.Sphere:
					return FP.Pi * shape.SphereShape.Radius * shape.SphereShape.Radius;
				case ShapeType.Capsule: {
					var capsule = shape.CapsuleShape;
					var projectedLength = FVector3.Length(FVector3.Cross(capsule.Center2 - capsule.Center1, direction));
					return FP.Pi * capsule.Radius * capsule.Radius + 2 * capsule.Radius * projectedLength;
				}
				case ShapeType.Hull: {
					var hull = shape.HullShape;
					var local = FQuaternion.Inverse(hull.Rotation) * direction;
					var h = hull.HalfExtents;
					return 4 * (FP.Abs(local.X) * h.Y * h.Z + FP.Abs(local.Y) * h.X * h.Z + FP.Abs(local.Z) * h.X * h.Y);
				}
				case ShapeType.Convex:
					return shape.Convex.ProjectedArea(direction);
				default:
					return FP.Zero;
			}
		}
	}
}
