using FFS.Libraries.StaticEcs;
using Fixed;
using Fixed32;
using Shenanicode.Rollback;

namespace Space.GameCore;

public abstract partial class Core<TWorld> where TWorld : struct, ISessionType, IWorldType {
	/// <summary>
	/// Setup, teardown and queries for box3d-style dynamic character movers (<see cref="Mover"/>), shared
	/// by <see cref="CharacterMoverSystem"/> and gameplay code. A character's physics is a dynamic body
	/// with locked rotation on the character entity itself, a solid capsule, a sensor capsule that
	/// reaches the feet (so trigger sensors such as pressure plates see the character even though its
	/// solid capsule floats), and two joint entities: the <see cref="MoverJoint"/> and the
	/// <see cref="PogoJoint"/>. Both joints live as long as the character. Box3d's sample destroys the
	/// pogo in the air and recreates it on landing; here an airborne pogo is anchored to the world with
	/// zero stiffness instead, so movement never creates entities (see <see cref="CharacterSpawnHook{TWorld}"/>
	/// for why that matters under rollback).
	/// </summary>
	public static class CharacterMoverOperations {
		/// <summary>Number of skirt rays cast around the capsule (box3d's m_skirtCount).</summary>
		public const int SkirtCount = 8;

		/// <summary>
		/// Gives a character entity its body, shapes and joints at the position of its
		/// <see cref="Transform"/> (or the origin without one; <see cref="CharacterMoverSystem"/> moves the
		/// body to a <see cref="Transform"/> set afterwards). Characters get this on creation through
		/// <see cref="CharacterSpawnHook{TWorld}"/>; the mover system covers any character without a body.
		/// </summary>
		public static void CreateCharacterBody(W.Entity entity, CharacterRes characterRes) {
#pragma warning disable FFSECS0042 // Callers pass characters, which always have a Mover.
			ref readonly var mover = ref entity.Read<Mover>();
#pragma warning restore FFSECS0042
			var position = entity.Has<Transform>() ? entity.Read<Transform>().ToWorldTransform().Position : FPos.Zero;
			BodyOperations.CreateBody(entity, BodyType.Dynamic, new FWorldTransform(position, FQuaternion.Identity));

#pragma warning disable FFSECS0042 // CreateBody above adds the Body.
			ref var body = ref entity.Ref<Body>();
#pragma warning restore FFSECS0042
			// The capsule never tips over: the mover and pogo joints own all of its motion.
			body.MotionLocks = new MotionLocks { AngularX = true, AngularY = true, AngularZ = true };
			body.EnableSleep = false;
			var worldGravity = FVector3.Length(W.GetResource<PhysicsWorld>().Gravity);
			body.GravityScale = worldGravity > FP.Zero ? characterRes.Gravity.To32() / worldGravity : FP.One;

			var solid = Shape.MakeCapsule(mover.CapsuleCenter1, mover.CapsuleCenter2, mover.CapsuleRadius);
			solid.Density = characterRes.Density.To32();
			// The mover and pogo joints handle all the movement; surface friction would fight them.
			solid.Material.Friction = FP.Zero;
			solid.Material.Restitution = FP.Zero;
			solid.Filter.GroupIndex = mover.FilterGroup;
			ShapeFactory.CreateShape(entity, solid);

			var feet = new FVector3(mover.CapsuleCenter1.X, mover.FootOffset + mover.CapsuleRadius, mover.CapsuleCenter1.Z);
			var trigger = Shape.MakeCapsule(feet, mover.CapsuleCenter2, mover.CapsuleRadius);
			trigger.Density = FP.Zero;
			trigger.IsSensor = true;
			trigger.EnableSensorEvents = true;
			trigger.Filter = Filter.CharacterTrigger;
			ShapeFactory.CreateShape(entity, trigger);

			ref var moverState = ref entity.Ref<Mover>();
			EnsureMoverJoint(entity, ref moverState, default);
			EnsurePogoJoint(entity, ref moverState);
		}

		/// <summary>The character's pogo joint, created inert (anchored to the world, zero stiffness) if missing.</summary>
		internal static W.Entity EnsurePogoJoint(W.Entity entity, ref Mover mover) {
			if (mover.PogoJoint.TryUnpack<TWorld>(out var jointEntity) && jointEntity.Has<Joint>()) {
				return jointEntity;
			}
			var def = PogoJointDef.Default;
			def.Base.BodyB = entity.GID;
			def.Base.CollideConnected = true;
			def.Base.LocalFrameB = new FTransform(mover.CapsuleCenter1, FQuaternion.Identity);
			def.RestLength = mover.PogoRestLength;
			jointEntity = JointOperations.CreatePogoJoint(def);
			mover.PogoJoint = jointEntity.GID;
			return jointEntity;
		}

		/// <summary>Detaches the pogo from the ground: anchored to the world with zero stiffness, it does nothing.</summary>
		internal static void MakePogoInert(W.Entity pogoEntity) {
			JointOperations.SetBodyA(pogoEntity, default);
#pragma warning disable FFSECS0042 // Callers pass the character's pogo joint after checking or creating it.
			ref var pogo = ref pogoEntity.Ref<Joint>().Data.Pogo;
#pragma warning restore FFSECS0042
			pogo.Hertz = FP.Zero;
			pogo.Impulse = FP.Zero;
			pogo.Velocity = FP.Zero;
			pogo.MaxTensionForce = FP.Zero;
			pogo.MaxCompressionForce = FP.Zero;
		}

		/// <summary>
		/// The mover joint, attached to <paramref name="baseBody"/> (the world when default). Retargets it
		/// when the base changes; box3d recreates the joint there, which also drops its warm start.
		/// </summary>
		internal static W.Entity EnsureMoverJoint(W.Entity entity, ref Mover mover, EntityGID baseBody) {
			if (mover.MoverJoint.TryUnpack<TWorld>(out var jointEntity) && jointEntity.Has<Joint>()) {
				if (jointEntity.Read<Joint>().BodyA != baseBody) {
					JointOperations.SetBodyA(jointEntity, baseBody);
				}
				return jointEntity;
			}

			var def = MoverJointDef.Default;
			def.Base.BodyA = baseBody;
			def.Base.BodyB = entity.GID;
			def.Base.CollideConnected = true;
			def.LinearVelocity = mover.Velocity;
			jointEntity = JointOperations.CreateMoverJoint(def);
			mover.MoverJoint = jointEntity.GID;
			return jointEntity;
		}

		/// <summary>
		/// Releases the ground so an external impulse (an explosion, a launch pad) can carry the character
		/// into the air; otherwise the pogo pulls it back down (box3d's DynamicMover::Launch).
		/// </summary>
		public static void Launch(W.Entity entity) {
			if (entity.Has<Mover>()) {
				Launch(ref entity.Ref<Mover>());
			}
		}

		internal static void Launch(ref Mover mover) {
			mover.OnGround = false;
			mover.Walkable = false;
			mover.Grounded = false;
			mover.Jumping = true;
			mover.JumpTicks = 0;
		}

		/// <summary>Moves a character to <paramref name="position"/> at rest, dropping its ground state.</summary>
		public static void Teleport(W.Entity entity, FPos position) {
			if (!entity.Has<Body>()) {
#pragma warning disable FFSECS0042 // Callers pass characters, which always have a Transform.
				ref var transform = ref entity.Ref<Transform>();
#pragma warning restore FFSECS0042
				transform.Position = new Fixed64.FVector3(position.X, position.Y, position.Z);
				return;
			}

			BodyOperations.SetTransform(entity, new FWorldTransform(position, FQuaternion.Identity));
			BodyOperations.SetLinearVelocity(entity, FVector3.Zero);
#pragma warning disable FFSECS0042 // Callers pass characters, which always have a Mover.
			ref var mover = ref entity.Ref<Mover>();
#pragma warning restore FFSECS0042
			if (mover.PogoJoint.TryUnpack<TWorld>(out var pogo) && pogo.Has<Joint>()) {
				MakePogoInert(pogo);
			}
			mover.SurfaceBody = default;
			mover.Velocity = FVector3.Zero;
			mover.SupportVelocity = FVector3.Zero;
			mover.OnGround = mover.Walkable = mover.Grounded = mover.Jumping = mover.GroundHit = false;
			mover.JumpTicks = 0;
			mover.TimeSliding = FP.Zero;
			mover.PogoLength = FP.Zero;
		}

		/// <summary>Destroys a character with its body, shapes, contacts and joints.</summary>
		public static void DestroyCharacter(W.Entity entity) {
			if (entity.Has<Body>()) {
				PhysicsBodyLifecycle.DestroyBody(entity);
			} else {
				entity.Destroy();
			}
		}

		/// <summary>The filter the mover's own queries use: everything, minus its own projectiles.</summary>
		internal static Filter QueryFilter(in Mover mover) {
			var filter = Filter.Default;
			filter.GroupIndex = mover.FilterGroup;
			return filter;
		}

		internal static Probe GetProbe() => PhysicsRuntime.Get().MoverProbe ??= new Probe();

		internal struct ProbeResult {
			public FPos Point;
			public FVector3 Normal;
			public FP Fraction;
			public EntityGID Shape;
			public EntityGID Body;
			public FP BounceSpeed;
			/// <summary>The hit shape's surface tangent velocity (conveyors), in the shape body's frame.</summary>
			public FVector3 TangentVelocity;
		}

		/// <summary>
		/// Closest-hit pogo ray that skips the mover's own body and sensors (box3d's CastCallback), with a
		/// cached callback so the per-tick probes allocate nothing.
		/// </summary>
		internal sealed class Probe {
			private readonly PhysicsQueries.WorldRayCastCallback _callback;
			private EntityGID _exclude;
			private bool _hit;
			private ProbeResult _result;

			public Probe() => _callback = OnHit;

			public bool Cast(BroadPhase broadPhase, EntityGID excludeBody, FPos origin, FVector3 translation, Filter filter, out ProbeResult result) {
				_exclude = excludeBody;
				_hit = false;
				_result = default;
				PhysicsQueries.CastRay(broadPhase, origin, translation, filter, _callback);
				result = _result;
				return _hit;
			}

			private FP OnHit(EntityGID shapeGid, in FPos point, in FVector3 normal, FP fraction) {
				// The probes start inside or on the capsule.
				if (!PhysicsSleep.TryGetBodyOfShape(shapeGid, out var bodyEntity) || bodyEntity.GID == _exclude) {
					return -FP.One;
				}
				_hit = true;
				_result = new ProbeResult {
					Point = point,
					Normal = normal,
					Fraction = fraction,
					Shape = shapeGid,
					Body = bodyEntity.GID,
				};
				if (shapeGid.TryUnpack<TWorld>(out var shapeEntity)) {
#pragma warning disable FFSECS0042 // TryGetBodyOfShape found a BodyOwner link, which only shapes carry.
					ref readonly var shape = ref shapeEntity.Read<Shape>();
#pragma warning restore FFSECS0042
					_result.BounceSpeed = shape.CharacterBounceSpeed;
					_result.TangentVelocity = shape.Material.TangentVelocity;
				}
				return fraction;
			}
		}
	}
}
