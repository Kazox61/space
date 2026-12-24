using FFS.Libraries.StaticEcs;
using Fixed;
using Fixed32;
using Shenanicode.Rollback;

namespace Space.GameCore;

public abstract partial class Core<TWorld> where TWorld : struct, ISessionType, IWorldType {
	/// <summary>
	/// Box3d's dynamic character mover (samples/dynamic_mover.cpp, DynamicMover::Update), vendored as a
	/// system. Each tick, for every character with a <see cref="Mover"/>:
	/// <list type="number">
	/// <item>A jump intent applies an upward impulse if the character stands on walkable ground.</item>
	/// <item>A pogo ray (plus an octagon skirt of rays when the center misses or hits steep ground)
	/// probes for ground below <see cref="Mover.CapsuleCenter1"/>, reaching further while grounded so the
	/// pogo can step down.</item>
	/// <item>Quake-style ground friction and acceleration turn <see cref="CharacterMoveIntent"/> into a
	/// target velocity relative to the supporting body, which the <see cref="MoverJoint"/> drives within a
	/// force budget (large on the ground, small in the air, fading while sliding down steep ground).</item>
	/// <item>A <see cref="PogoJoint"/> to the ground body holds the capsule at its rest height.</item>
	/// </list>
	/// Runs before the physics pipeline; the solver moves the body and <see cref="BodyTransformSyncSystem"/>
	/// writes <see cref="Transform"/>. The mover joint attaches to a kinematic body the character stands on,
	/// so moving platforms carry it like friction would.
	/// </summary>
	public struct CharacterMoverSystem : ISystem {
		public void Update() {
			var characterRes = Systems.GetResource<CharacterRes>();
			var world = W.GetResource<PhysicsWorld>();
			var broadPhase = W.GetResource<BroadPhase>();
			var probe = CharacterMoverOperations.GetProbe();
			var dt = Const.DeltaTime.To32();
			var gravity = FVector3.Length(world.Gravity);

			foreach (var entity in W.Query<All<Mover, CharacterMoveIntent, Transform>>().Entities()) {
				if (!entity.Has<Body>()) {
					CharacterMoverOperations.CreateCharacterBody(entity, characterRes);
				}
				// BodyTransformSyncSystem leaves Transform equal to the body each tick, so a difference
				// means gameplay placed the character (a spawner, a respawn, a test): move it there.
				var placed = entity.Read<Transform>().ToWorldTransform().Position;
#pragma warning disable FFSECS0042 // The loop creates the body above when it is missing.
				if (placed != entity.Read<Body>().Transform.Position) {
#pragma warning restore FFSECS0042
					CharacterMoverOperations.Teleport(entity, placed);
				}
				if (!BodyOperations.IsEnabled(entity.Read<Body>())) {
					// Past the physics escape line the body is disabled; the character stops simulating in place.
					continue;
				}

				var jump = entity.Read<CharacterMoveIntent>().Jump;
				if (jump) {
					Jump(entity, characterRes);
				}
				UpdateMover(entity, characterRes, broadPhase, probe, gravity, dt);
			}
		}

		/// <summary>Jump if on walkable ground (box3d's DynamicMover::Jump).</summary>
		private static void Jump(W.Entity entity, CharacterRes characterRes) {
#pragma warning disable FFSECS0042 // Update calls this only for entities from Query<All<Mover, ...>>.
			ref var mover = ref entity.Ref<Mover>();
#pragma warning restore FFSECS0042
			if (!mover.OnGround || !mover.Walkable) {
				return;
			}

			var surfaceVelocity = FP.Zero;
			if (JointOperations.TryGetBody(mover.GroundBody, out var groundEntity)) {
#pragma warning disable FFSECS0042 // TryGetBody checks Has<Body>.
				surfaceVelocity = PointVelocity(groundEntity.Read<Body>(), mover.GroundPoint).Y;
#pragma warning restore FFSECS0042
			}

			// Remove the pogo constraint velocity but add the surface velocity. box3d applies this as an
			// impulse of mass * dv; changing the velocity directly is the same without the rounding.
#pragma warning disable FFSECS0042 // Update ensures the character has a Body first.
			var velocity = entity.Read<Body>().LinearVelocity;
#pragma warning restore FFSECS0042
			velocity.Y += FP.Max(FP.Zero, characterRes.JumpForce.To32() - velocity.Y) + surfaceVelocity;
			BodyOperations.SetLinearVelocity(entity, velocity);
			CharacterMoverOperations.Launch(ref mover);
		}

		private static void UpdateMover(W.Entity entity, CharacterRes characterRes, BroadPhase broadPhase, CharacterMoverOperations.Probe probe, FP gravity, FP dt) {
#pragma warning disable FFSECS0042 // Update calls this only for entities from Query<All<Mover, CharacterMoveIntent, ...>> that have a Body.
			ref var mover = ref entity.Ref<Mover>();
			ref readonly var body = ref entity.Read<Body>();
			ref readonly var intent = ref entity.Read<CharacterMoveIntent>();
#pragma warning restore FFSECS0042
			var minGroundNormalY = characterRes.MaxSlopeNormalThreshold.To32();
			var restLength = mover.PogoRestLength;

			// Reach further while grounded so the spring can find the ground over a step.
			var rayLength = mover.OnGround ? restLength + restLength : restLength;
			var translation = new FVector3(FP.Zero, -rayLength, FP.Zero);
			var origin = FWorldTransform.TransformPoint(body.Transform, mover.CapsuleCenter1);
			var filter = CharacterMoverOperations.QueryFilter(mover);

			var hit = probe.Cast(broadPhase, entity.GID, origin, translation, filter, out var result);
			var pogoOffset = FVector3.Zero;

			var centerWalkable = hit && result.Normal.Y >= minGroundNormalY;
			if (!centerWalkable && characterRes.EnableSkirtPogo) {
				// The skirt turns with the direction of travel so ties go to the leading probe.
				var heading = new FVector3(body.LinearVelocity.X, FP.Zero, body.LinearVelocity.Z);
				heading = FVector3.LengthSqr(heading) < FP.CalculationsEpsilonSqr ? FVector3.Right : FVector3.Normalize(heading);
				var side = new FVector3(-heading.Z, FP.Zero, heading.X);

				var bestDisplacement = FP.MaxValue;
				for (var i = 0; i < CharacterMoverOperations.SkirtCount; i++) {
					var angle = 2 * FP.Pi * i / CharacterMoverOperations.SkirtCount;
					var offset = mover.CapsuleRadius * (FP.Cos(angle) * heading + FP.Sin(angle) * side);
					if (!probe.Cast(broadPhase, entity.GID, origin + offset, translation, filter, out var skirt)
						|| skirt.Normal.Y < minGroundNormalY) {
						continue;
					}

					// Use the walkable result that causes the least movement. With none the mover keeps
					// the central hit and slides off the steep surface.
					var displacement = FP.Abs(skirt.Fraction * rayLength - restLength);
					if (displacement < bestDisplacement) {
						bestDisplacement = displacement;
						hit = true;
						result = skirt;
						pogoOffset = offset;
					}
				}
			}

			// Should jumping end? Jump ticks give the jump time to leave the ground; after that it ends
			// as soon as the character approaches the ground below.
			if (mover.Jumping) {
				mover.JumpTicks++;
				if (mover.JumpTicks > characterRes.MinJumpTicks && hit && FVector3.Dot(mover.Velocity, result.Normal) <= FP.Zero) {
					mover.Jumping = false;
				}
			}

			var slideDuration = characterRes.SlideDuration.To32();
			if (hit) {
				// Is the ground too steep to walk? The cast can still hit while jumping.
				mover.Walkable = result.Normal.Y >= minGroundNormalY;
				mover.OnGround = !mover.Jumping;
				if (mover.OnGround) {
					mover.TimeSliding = mover.Walkable
						? FP.Max(mover.TimeSliding - dt, FP.Zero)
						: FP.Min(mover.TimeSliding + dt, slideDuration);
				}
			} else {
				mover.OnGround = false;
				mover.Walkable = false;
				mover.TimeSliding = FP.Max(mover.TimeSliding - dt, FP.Zero);
			}

			mover.GroundHit = hit;
			mover.GroundPoint = hit ? result.Point : default;
			mover.GroundNormal = hit ? result.Normal : FVector3.Zero;
			mover.GroundShape = hit ? result.Shape : default;
			mover.GroundBody = hit ? result.Body : default;

			var groundEntity = default(W.Entity);
			var hasGroundBody = hit && JointOperations.TryGetBody(result.Body, out groundEntity);
			// A conveyor's surface moves even though its body does not. The floating capsule never
			// touches it, so friction can't carry the character; the mover joint does instead.
#pragma warning disable FFSECS0042 // hasGroundBody comes from TryGetBody, which checks Has<Body>.
			var surfaceVelocity = hasGroundBody ? groundEntity.Read<Body>().Transform.Rotation * result.TangentVelocity : FVector3.Zero;
			mover.SupportVelocity = mover.OnGround && hasGroundBody ? PointVelocity(groundEntity.Read<Body>(), result.Point) + surfaceVelocity : FVector3.Zero;
#pragma warning restore FFSECS0042

			// Bounce pads launch the character: its pogo keeps the capsule off the ground, so restitution can't.
			if (mover.OnGround && result.BounceSpeed > FP.Zero && body.LinearVelocity.Y <= mover.SupportVelocity.Y) {
				var bounced = body.LinearVelocity;
				bounced.Y = result.BounceSpeed + mover.SupportVelocity.Y;
				BodyOperations.SetLinearVelocity(entity, bounced);
				CharacterMoverOperations.Launch(ref mover);
			}

			// Connect the mover joint to a kinematic platform. Acts like friction.
			var baseBody = default(EntityGID);
#pragma warning disable FFSECS0042 // hasGroundBody comes from TryGetBody, which checks Has<Body>.
			if (hasGroundBody && groundEntity.Read<Body>().Type == BodyType.Kinematic) {
#pragma warning restore FFSECS0042
				baseBody = result.Body;
			}
			var moverJoint = CharacterMoverOperations.EnsureMoverJoint(entity, ref mover, baseBody);

#pragma warning disable FFSECS0042 // TryGetBody checks Has<Body>.
			var baseVelocity = JointOperations.TryGetBody(baseBody, out var baseEntity) ? baseEntity.Read<Body>().LinearVelocity : FVector3.Zero;
#pragma warning restore FFSECS0042
			var conveyor = mover.OnGround ? new FVector3(surfaceVelocity.X, FP.Zero, surfaceVelocity.Z) : FVector3.Zero;
			var velocity = body.LinearVelocity - baseVelocity - conveyor;

			var desired = new FVector3(intent.Velocity.X.To32(), FP.Zero, intent.Velocity.Y.To32());
			if (mover.InstantVelocity) {
				velocity.X = desired.X;
				velocity.Z = desired.Z;
			} else {
				// Friction acts in the horizontal plane. The pogo owns the vertical motion.
				if (mover.OnGround) {
					var horizontal = Friction(new FVector3(velocity.X, FP.Zero, velocity.Z), characterRes, dt);
					velocity.X = horizontal.X;
					velocity.Z = horizontal.Z;
				}
				var steer = mover.Walkable ? FP.One : characterRes.AirSteer.To32();
				var accelerated = Accelerate(new FVector3(velocity.X, FP.Zero, velocity.Z), desired, steer, characterRes, dt);
				velocity.X = accelerated.X;
				velocity.Z = accelerated.Z;
			}
			// Too-steep ground must not be climbed: drop the drive into the slope. box3d leaves this to the
			// fading force alone, which still lets the character creep up a slope it cannot stand on.
			if (mover.OnGround && !mover.Walkable) {
				var downhill = new FVector3(result.Normal.X, FP.Zero, result.Normal.Z);
				if (FVector3.LengthSqr(downhill) > FP.CalculationsEpsilonSqr) {
					downhill = FVector3.Normalize(downhill);
					var into = velocity.X * downhill.X + velocity.Z * downhill.Z;
					if (into < FP.Zero) {
						velocity.X -= into * downhill.X;
						velocity.Z -= into * downhill.Z;
					}
				}
			}
			mover.Velocity = velocity;
			mover.Grounded = mover.OnGround && mover.Walkable;

			// Mover force
			var mass = body.Mass;
			var groundForce = characterRes.MaxGroundAcceleration.To32() * mass;
			FP maxForce;
			if (mover.InstantVelocity && !(mover.OnGround && !mover.Walkable)) {
				// Near-exact velocities need a strong drive, in the air too (a spawn drop must not shift the
				// path), or momentum would carry the character past the navmesh edges its agent stops at.
				// An unlimited drive would push through walls.
				maxForce = characterRes.MaxInstantAcceleration.To32() * mass;
			} else if (mover.OnGround) {
				maxForce = slideDuration > FP.Zero
					? FP.Clamp(FP.One - mover.TimeSliding / slideDuration, FP.Zero, FP.One) * groundForce
					: mover.Walkable ? groundForce : FP.Zero;
			} else {
				maxForce = characterRes.MaxAirAcceleration.To32() * mass;
			}

#pragma warning disable FFSECS0042 // EnsureMoverJoint returns an entity with a Joint.
			ref var moverData = ref moverJoint.Ref<Joint>().Data.Mover;
#pragma warning restore FFSECS0042
			moverData.MaxForce = maxForce;
			moverData.LinearVelocity = velocity + conveyor;

			UpdatePogo(entity, ref mover, characterRes, hit, result, pogoOffset, rayLength, mass * body.GravityScale * gravity);
		}

		/// <summary>
		/// Points the pogo joint at this tick's ground hit, or makes it inert in the air (box3d creates,
		/// retargets or destroys the joint; here it persists, see <see cref="CharacterMoverOperations"/>).
		/// </summary>
		private static void UpdatePogo(W.Entity entity, ref Mover mover, CharacterRes characterRes, bool hit, in CharacterMoverOperations.ProbeResult result, FVector3 pogoOffset, FP rayLength, FP weight) {
			var pogoEntity = CharacterMoverOperations.EnsurePogoJoint(entity, ref mover);
			if (!hit || !FVector3.IsNormalized(result.Normal)) {
				CharacterMoverOperations.MakePogoInert(pogoEntity);
				mover.SurfaceBody = default;
				mover.PogoLength = FP.Zero;
				return;
			}

			mover.PogoLength = result.Fraction * rayLength;
#pragma warning disable FFSECS0042 // EnsurePogoJoint returns an entity with a Joint.
			if (mover.SurfaceBody != result.Body || pogoEntity.Read<Joint>().BodyA != result.Body) {
#pragma warning restore FFSECS0042
				// A new surface: warm start from the old one, like box3d's recreated joint. Coming from
				// the air the impulse and spring velocity are already zero.
				JointOperations.SetBodyA(pogoEntity, result.Body, clearImpulses: false);
				mover.SurfaceBody = result.Body;
			}

			var surfaceFrame = JointOperations.GetFrame(result.Body);
			var surfaceTransform = new FWorldTransform(surfaceFrame.Center + -(surfaceFrame.Rotation * surfaceFrame.LocalCenter), surfaceFrame.Rotation);
#pragma warning disable FFSECS0042 // EnsurePogoJoint returns an entity with a Joint.
			ref var joint = ref pogoEntity.Ref<Joint>();
#pragma warning restore FFSECS0042
			joint.LocalFrameA = new FTransform(FWorldTransform.InvTransformPoint(surfaceTransform, result.Point), FQuaternion.Identity);
			joint.LocalFrameB = new FTransform(mover.CapsuleCenter1 + pogoOffset, FQuaternion.Identity);

			ref var pogo = ref joint.Data.Pogo;
			pogo.Normal = result.Normal;
			pogo.RestLength = mover.PogoRestLength;
			pogo.Hertz = characterRes.PogoHertz.To32();
			pogo.DampingRatio = characterRes.PogoDampingRatio.To32();
			pogo.MaxCompressionForce = JointMath.Saturate(characterRes.PogoCompressionScale.To32().To64() * weight.To64());
			// Don't let the pogo pull down while jumping; otherwise it pulls at a multiple of the weight.
			pogo.MaxTensionForce = mover.Jumping ? FP.Zero : JointMath.Saturate(characterRes.PogoTensionScale.To32().To64() * weight.To64());
		}

		/// <summary>Linear damping above StopSpeed, a fixed reduction below it; speeds under MinSpeed stop (Quake's friction).</summary>
		internal static FVector3 Friction(FVector3 velocity, CharacterRes characterRes, FP dt) {
			var speed = FVector3.Length(velocity);
			if (speed < characterRes.MinSpeed.To32()) {
				return FVector3.Zero;
			}
			var stopSpeed = characterRes.StopSpeed.To32();
			// friction has units of 1/time
			var drop = (speed < stopSpeed ? stopSpeed : speed) * characterRes.Friction.To32() * dt;
			return velocity * (FP.Max(FP.Zero, speed - drop) / speed);
		}

		/// <summary>
		/// Quake acceleration toward <paramref name="desired"/> (box3d's dynamic mover): only adds speed
		/// along the desired direction, at <paramref name="steer"/> times the ground rate, so momentum
		/// is kept in the air.
		/// </summary>
		internal static FVector3 Accelerate(FVector3 velocity, FVector3 desired, FP steer, CharacterRes characterRes, FP dt) {
			var direction = FVector3.GetLengthAndNormalize(desired, out var desiredSpeed);
			var maxSpeed = characterRes.MoveSpeed.To32();
			var addSpeed = desiredSpeed - FVector3.Dot(velocity, direction);
			if (desiredSpeed > FP.Zero && addSpeed > FP.Zero) {
				var accelSpeed = FP.Min(steer * characterRes.Accelerate.To32() * maxSpeed * dt, addSpeed);
				velocity += accelSpeed * direction;
			}
			return velocity;
		}

		private static FVector3 PointVelocity(in Body body, FPos point) =>
			body.LinearVelocity + FVector3.Cross(body.AngularVelocity, point - body.Center);
	}
}
