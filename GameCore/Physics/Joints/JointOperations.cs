using System;
using System.Collections.Generic;
using FFS.Libraries.StaticEcs;
using Fixed;
using Fixed32;
using Shenanicode.Rollback;

namespace Space.GameCore;

public abstract partial class Core<TWorld> where TWorld : struct, ISessionType, IWorldType {
	/// <summary>
	/// Creation, destruction and queries for <see cref="Joint"/> entities, ported from box3d's joint.c.
	/// Joints are solved by <see cref="ContactSolverSystem"/> together with contacts and join islands
	/// for sleep (<see cref="PhysicsSleep"/>).
	/// </summary>
	public static class JointOperations {
		public static W.Entity CreateDistanceJoint(in DistanceJointDef def) {
			if (def.Length <= FP.Zero || def.LowerSpringForce > def.UpperSpringForce) {
				throw new ArgumentException("Distance joint needs a positive length and lowerSpringForce <= upperSpringForce.", nameof(def));
			}
			var data = new JointData();
			ref var d = ref data.Distance;
			d.Length = FP.Max(def.Length, B3Config.LinearSlop);
			d.Hertz = def.Hertz;
			d.DampingRatio = def.DampingRatio;
			d.LowerSpringForce = def.LowerSpringForce;
			d.UpperSpringForce = def.UpperSpringForce;
			d.MinLength = FP.Max(def.MinLength, B3Config.LinearSlop);
			d.MaxLength = FP.Max(def.MinLength, def.MaxLength);
			d.MaxMotorForce = def.MaxMotorForce;
			d.MotorSpeed = def.MotorSpeed;
			d.EnableSpring = def.EnableSpring;
			d.EnableLimit = def.EnableLimit;
			d.EnableMotor = def.EnableMotor;
			return CreateJoint(def.Base, JointType.Distance, data);
		}

		public static W.Entity CreateMotorJoint(in MotorJointDef def) {
			var data = new JointData();
			ref var m = ref data.Motor;
			m.LinearVelocity = def.LinearVelocity;
			m.MaxVelocityForce = def.MaxVelocityForce;
			m.AngularVelocity = def.AngularVelocity;
			m.MaxVelocityTorque = def.MaxVelocityTorque;
			m.LinearHertz = def.LinearHertz;
			m.LinearDampingRatio = def.LinearDampingRatio;
			m.MaxSpringForce = def.MaxSpringForce;
			m.AngularHertz = def.AngularHertz;
			m.AngularDampingRatio = def.AngularDampingRatio;
			m.MaxSpringTorque = def.MaxSpringTorque;
			return CreateJoint(def.Base, JointType.Motor, data);
		}

		public static W.Entity CreateMoverJoint(in MoverJointDef def) {
			if (def.MaxForce < FP.Zero) {
				throw new ArgumentOutOfRangeException(nameof(def), "Mover joint max force must be non-negative.");
			}
			var data = new JointData();
			data.Mover.LinearVelocity = def.LinearVelocity;
			data.Mover.MaxForce = def.MaxForce;
			return CreateJoint(def.Base, JointType.Mover, data);
		}

		public static W.Entity CreateParallelJoint(in ParallelJointDef def) {
			if (def.Hertz < FP.Zero || def.DampingRatio < FP.Zero || def.MaxTorque < FP.Zero) {
				throw new ArgumentOutOfRangeException(nameof(def), "Parallel joint settings must be non-negative.");
			}
			var data = new JointData();
			data.Parallel.Hertz = def.Hertz;
			data.Parallel.DampingRatio = def.DampingRatio;
			data.Parallel.MaxTorque = def.MaxTorque;
			return CreateJoint(def.Base, JointType.Parallel, data);
		}

		public static W.Entity CreatePogoJoint(in PogoJointDef def) {
			if (!FVector3.IsNormalized(def.Normal) || def.RestLength < FP.Zero || def.Hertz < FP.Zero || def.DampingRatio < FP.Zero
				|| def.MaxTensionForce < FP.Zero || def.MaxCompressionForce < FP.Zero) {
				throw new ArgumentException("Pogo joint needs a unit normal and non-negative settings.", nameof(def));
			}
			var data = new JointData();
			ref var p = ref data.Pogo;
			p.Normal = def.Normal;
			p.RestLength = def.RestLength;
			p.Hertz = def.Hertz;
			p.DampingRatio = def.DampingRatio;
			p.MaxTensionForce = def.MaxTensionForce;
			p.MaxCompressionForce = def.MaxCompressionForce;
			p.Impulse = def.Impulse;
			p.Velocity = def.Velocity;
			return CreateJoint(def.Base, JointType.Pogo, data);
		}

		public static W.Entity CreatePrismaticJoint(in PrismaticJointDef def) {
			if (def.LowerTranslation > def.UpperTranslation) {
				throw new ArgumentException("Prismatic joint needs lowerTranslation <= upperTranslation.", nameof(def));
			}
			var data = new JointData();
			ref var p = ref data.Prismatic;
			p.Hertz = def.Hertz;
			p.DampingRatio = def.DampingRatio;
			p.TargetTranslation = def.TargetTranslation;
			p.LowerTranslation = def.LowerTranslation;
			p.UpperTranslation = def.UpperTranslation;
			p.MaxMotorForce = def.MaxMotorForce;
			p.MotorSpeed = def.MotorSpeed;
			p.EnableSpring = def.EnableSpring;
			p.EnableLimit = def.EnableLimit;
			p.EnableMotor = def.EnableMotor;
			return CreateJoint(def.Base, JointType.Prismatic, data);
		}

		public static W.Entity CreateRevoluteJoint(in RevoluteJointDef def) {
			var data = new JointData();
			ref var r = ref data.Revolute;
			r.Hertz = def.Hertz;
			r.DampingRatio = def.DampingRatio;
			r.MaxSpringTorque = FP.Max(FP.Zero, def.MaxSpringTorque);
			r.TargetAngle = FP.Clamp(def.TargetAngle, -FP.Pi, FP.Pi);
			var limit = FP.FromRatio(99, 100) * FP.Pi;
			r.LowerAngle = FP.Clamp(FP.Min(def.LowerAngle, def.UpperAngle), -limit, limit);
			r.UpperAngle = FP.Clamp(FP.Max(def.LowerAngle, def.UpperAngle), -limit, limit);
			r.MaxMotorTorque = def.MaxMotorTorque;
			r.MotorSpeed = def.MotorSpeed;
			r.EnableSpring = def.EnableSpring;
			r.EnableLimit = def.EnableLimit;
			r.EnableMotor = def.EnableMotor;
			return CreateJoint(def.Base, JointType.Revolute, data);
		}

		public static W.Entity CreateSphericalJoint(in SphericalJointDef def) {
			var limit = FP.FromRatio(99, 100) * FP.Pi;
			if (def.ConeAngle < FP.Zero || def.ConeAngle > limit || !FQuaternion.IsNormalized(def.TargetRotation)) {
				throw new ArgumentException("Spherical joint needs a cone angle in [0, 0.99 pi] and a unit target rotation.", nameof(def));
			}
			var data = new JointData();
			ref var s = ref data.Spherical;
			s.Hertz = def.Hertz;
			s.DampingRatio = def.DampingRatio;
			s.TargetRotation = def.TargetRotation;
			s.ConeAngle = FP.Clamp(def.ConeAngle, FP.Zero, FP.Half * FP.Pi);
			s.LowerTwistAngle = FP.Clamp(FP.Min(def.LowerTwistAngle, def.UpperTwistAngle), -limit, limit);
			s.UpperTwistAngle = FP.Clamp(FP.Max(def.LowerTwistAngle, def.UpperTwistAngle), -limit, limit);
			s.MaxMotorTorque = def.MaxMotorTorque;
			s.MotorVelocity = def.MotorVelocity;
			s.EnableSpring = def.EnableSpring;
			s.EnableConeLimit = def.EnableConeLimit;
			s.EnableTwistLimit = def.EnableTwistLimit;
			s.EnableMotor = def.EnableMotor;
			return CreateJoint(def.Base, JointType.Spherical, data);
		}

		public static W.Entity CreateWeldJoint(in WeldJointDef def) {
			if (def.LinearHertz < FP.Zero || def.LinearDampingRatio < FP.Zero || def.AngularHertz < FP.Zero || def.AngularDampingRatio < FP.Zero) {
				throw new ArgumentOutOfRangeException(nameof(def), "Weld joint settings must be non-negative.");
			}
			var data = new JointData();
			ref var w = ref data.Weld;
			w.LinearHertz = def.LinearHertz;
			w.LinearDampingRatio = def.LinearDampingRatio;
			w.AngularHertz = def.AngularHertz;
			w.AngularDampingRatio = def.AngularDampingRatio;
			return CreateJoint(def.Base, JointType.Weld, data);
		}

		/// <summary>Destroys a joint (box3d's b3DestroyJoint). Waking lets the bodies react to the lost constraint.</summary>
		public static void DestroyJoint(W.Entity jointEntity, bool wakeAttached) {
			ref readonly var joint = ref RequireJoint(jointEntity);
			if (wakeAttached) {
				WakeIfBody(joint.BodyA);
				WakeIfBody(joint.BodyB);
			}
			jointEntity.Destroy();
		}

		/// <summary>Destroys every joint attached to <paramref name="bodyEntity"/>, waking the other bodies.</summary>
		public static void DestroyJointsForBody(W.Entity bodyEntity) {
			var runtime = PhysicsRuntime.Get();
			var joints = runtime.RentEntityList();
			var bodyGid = bodyEntity.GID;
			foreach (var jointEntity in W.Query<All<Joint>>().Entities()) {
				ref readonly var joint = ref jointEntity.Read<Joint>();
				if (joint.BodyA == bodyGid || joint.BodyB == bodyGid) {
					joints.Add(jointEntity);
				}
			}
			foreach (var jointEntity in joints) {
				DestroyJoint(jointEntity, wakeAttached: true);
			}
			runtime.Return(joints);
		}

		/// <summary>Whether any joint between the two bodies forbids collision between them.</summary>
		public static bool ShouldBodiesCollide(EntityGID bodyA, EntityGID bodyB) {
			foreach (var jointEntity in W.Query<All<Joint>>().Entities()) {
				ref readonly var joint = ref jointEntity.Read<Joint>();
				if (joint.CollideConnected) {
					continue;
				}
				if ((joint.BodyA == bodyA && joint.BodyB == bodyB) || (joint.BodyA == bodyB && joint.BodyB == bodyA)) {
					return false;
				}
			}
			return true;
		}

		/// <summary>
		/// Allows or forbids collision between the connected bodies (box3d's b3Joint_SetCollideConnected).
		/// Forbidding destroys their contacts; allowing refreshes body A's proxies so new pairs form.
		/// </summary>
		public static void SetCollideConnected(W.Entity jointEntity, bool collideConnected) {
			ref var joint = ref RequireJoint(jointEntity);
			if (joint.CollideConnected == collideConnected) {
				return;
			}
			joint.CollideConnected = collideConnected;
			var bodyA = joint.BodyA;
			var bodyB = joint.BodyB;
			if (!collideConnected) {
				DestroyContactsBetweenBodies(bodyA, bodyB);
				return;
			}
			if (TryGetBody(bodyA, out var bodyEntity) || TryGetBody(bodyB, out bodyEntity)) {
#pragma warning disable FFSECS0042 // TryGetBody checks Has<Body>.
				ref readonly var body = ref bodyEntity.Read<Body>();
#pragma warning restore FFSECS0042
				if (!BodyOperations.IsEnabled(body)) {
					return;
				}
				var broadPhase = W.GetResource<BroadPhase>();
				var bodyType = body.Type;
				var transform = body.Transform;
				BodyOperations.ForEachOwnedShape(bodyEntity, shapeEntity => {
					ref var shape = ref shapeEntity.Ref<Shape>();
					ShapeBroadPhaseOps.ResetProxy(ref shape, shapeEntity, broadPhase, bodyType, transform);
				});
			}
		}

		/// <summary>Moves the joint's anchor frame on body A (box3d's b3Joint_SetLocalFrameA).</summary>
		public static void SetLocalFrameA(W.Entity jointEntity, FTransform localFrame) {
			ValidateFrame(localFrame, nameof(localFrame));
			RequireJoint(jointEntity).LocalFrameA = localFrame;
		}

		/// <summary>Moves the joint's anchor frame on body B (box3d's b3Joint_SetLocalFrameB).</summary>
		public static void SetLocalFrameB(W.Entity jointEntity, FTransform localFrame) {
			ValidateFrame(localFrame, nameof(localFrame));
			RequireJoint(jointEntity).LocalFrameB = localFrame;
		}

		/// <summary>Wakes both connected bodies (box3d's b3Joint_WakeBodies).</summary>
		public static void WakeBodies(W.Entity jointEntity) {
			ref readonly var joint = ref RequireJoint(jointEntity);
			WakeIfBody(joint.BodyA);
			WakeIfBody(joint.BodyB);
		}

		/// <summary>Constraint force applied to body B in the last step, in world space.</summary>
		public static FVector3 GetConstraintForce(W.Entity jointEntity) {
			var sim = Describe(jointEntity, out var frameA, out var frameB, out var invH);
			return JointSolver.GetConstraintForce(sim, invH, frameA, frameB);
		}

		/// <summary>Constraint torque applied to body B in the last step, in world space.</summary>
		public static FVector3 GetConstraintTorque(W.Entity jointEntity) {
			var sim = Describe(jointEntity, out _, out _, out var invH);
			return JointSolver.GetConstraintTorque(sim, invH);
		}

		/// <summary>
		/// The joint's last impulses with its axes re-derived from the bodies' current poses (box3d reads
		/// the axes its last substep left in the joint sim; this port keeps those tick-local).
		/// </summary>
		private static JointSim Describe(W.Entity jointEntity, out JointSolver.BodyFrame frameA, out JointSolver.BodyFrame frameB, out FP invH) {
			ref readonly var joint = ref RequireJoint(jointEntity);
			frameA = GetFrame(joint.BodyA);
			frameB = GetFrame(joint.BodyB);
			invH = SubstepInverse();
			var sim = new JointSim { Joint = joint };
			var h = invH > FP.Zero ? FP.One / invH : FP.Zero;
			JointSolver.Prepare(ref sim, frameA, frameB, new JointSolver.StepContext(h, invH, enableWarmStarting: true));
			// Prepare may drop impulses of disabled features; report what the last step stored.
			sim.Joint = joint;
			return sim;
		}

		/// <summary>
		/// Reattaches side A of a joint to another body (or the world, with <c>default</c>), keeping its
		/// settings. Box3d recreates the joint instead, so by default this also clears the warm-start
		/// impulses; pass <paramref name="clearImpulses"/> false to carry them over, as box3d's dynamic
		/// mover does for its pogo when the ground changes.
		/// </summary>
		public static void SetBodyA(W.Entity jointEntity, EntityGID bodyA, bool clearImpulses = true) {
			ref var joint = ref RequireJoint(jointEntity);
			if (joint.BodyA == bodyA) {
				return;
			}
			ValidateBodies(bodyA, joint.BodyB);
			if (clearImpulses) {
				var type = joint.Type;
				var data = joint.Data;
				ClearImpulses(type, ref data);
				joint.Data = data;
			}
			joint.BodyA = bodyA;
			if (!joint.CollideConnected) {
				DestroyContactsBetweenBodies(bodyA, joint.BodyB);
			}
		}

		internal static bool IsWorld(EntityGID body) => body.Raw == 0;

		internal static bool TryGetBody(EntityGID body, out W.Entity bodyEntity) {
			bodyEntity = default;
			return !IsWorld(body) && body.TryUnpack<TWorld>(out bodyEntity) && bodyEntity.Has<Body>();
		}

		internal static JointSolver.BodyFrame GetFrame(EntityGID body) =>
#pragma warning disable FFSECS0042 // TryGetBody checks Has<Body>.
			TryGetBody(body, out var entity) ? JointSolver.BodyFrame.From(entity.Read<Body>()) : JointSolver.BodyFrame.World;
#pragma warning restore FFSECS0042

		private static FP SubstepInverse() {
			var world = W.GetResource<PhysicsWorld>();
			return Const.InvDeltaTime.To32() * world.SubStepCount;
		}

		private static W.Entity CreateJoint(in JointDef def, JointType type, JointData data) {
			ValidateBodies(def.BodyA, def.BodyB);
			ValidateFrame(def.LocalFrameA, nameof(def));
			ValidateFrame(def.LocalFrameB, nameof(def));
			if (def.ConstraintHertz < FP.Zero || def.ConstraintDampingRatio < FP.Zero || def.ForceThreshold < FP.Zero || def.TorqueThreshold < FP.Zero) {
				throw new ArgumentOutOfRangeException(nameof(def), "Joint hertz, damping and thresholds must be non-negative.");
			}

			// If the joint prevents collisions, destroy all contacts between the attached bodies.
			if (!def.CollideConnected) {
				DestroyContactsBetweenBodies(def.BodyA, def.BodyB);
			}

			var joint = new Joint {
				Type = type,
				BodyA = def.BodyA,
				BodyB = def.BodyB,
				LocalFrameA = def.LocalFrameA,
				LocalFrameB = def.LocalFrameB,
				ConstraintHertz = def.ConstraintHertz,
				ConstraintDampingRatio = def.ConstraintDampingRatio,
				ForceThreshold = def.ForceThreshold,
				TorqueThreshold = def.TorqueThreshold,
				CollideConnected = def.CollideConnected,
				Data = data,
			};
			// Sleeping bodies joined to an awake body wake through PhysicsSleep.PropagateWake before the
			// next solve, matching box3d waking the sleeping set when a joint touches the awake set.
			return W.NewEntity<Default>().Set(joint);
		}

		private static void ValidateBodies(EntityGID bodyA, EntityGID bodyB) {
			if (IsWorld(bodyA) && IsWorld(bodyB)) {
				throw new ArgumentException("A joint needs at least one body; both sides are the world.");
			}
			if (bodyA == bodyB) {
				throw new ArgumentException("A joint cannot connect a body to itself.");
			}
			if (!IsWorld(bodyA) && !TryGetBody(bodyA, out _)) {
				throw new ArgumentException("Joint body A does not resolve to a body entity.");
			}
			if (!IsWorld(bodyB) && !TryGetBody(bodyB, out _)) {
				throw new ArgumentException("Joint body B does not resolve to a body entity.");
			}
		}

		private static void ValidateFrame(FTransform frame, string parameterName) {
			if (!FQuaternion.IsNormalized(frame.Rotation)) {
				throw new ArgumentException("Joint frame rotations must be unit quaternions.", parameterName);
			}
			var limit = PhysicsValidation.MaximumCoordinate;
			if (FP.Abs(frame.Position.X) > limit || FP.Abs(frame.Position.Y) > limit || FP.Abs(frame.Position.Z) > limit) {
				throw new ArgumentOutOfRangeException(parameterName, "Joint frame position is outside the physics envelope.");
			}
		}

		private static ref Joint RequireJoint(W.Entity jointEntity) {
			if (!jointEntity.Has<Joint>()) {
				throw new InvalidOperationException("Entity is not a joint.");
			}
			return ref jointEntity.Ref<Joint>();
		}

		private static void WakeIfBody(EntityGID body) {
			if (TryGetBody(body, out var entity)) {
				PhysicsSleep.WakeBody(entity);
			}
		}

		private static void DestroyContactsBetweenBodies(EntityGID bodyA, EntityGID bodyB) {
			if (IsWorld(bodyA) || IsWorld(bodyB)) {
				return;
			}
			var runtime = PhysicsRuntime.Get();
			var contacts = runtime.RentEntityList();
			foreach (var contactEntity in W.Query<All<Contact>>().Entities()) {
				ref readonly var contact = ref contactEntity.Read<Contact>();
				if ((contact.BodyA == bodyA && contact.BodyB == bodyB) || (contact.BodyA == bodyB && contact.BodyB == bodyA)) {
					contacts.Add(contactEntity);
				}
			}
			var broadPhase = W.GetResource<BroadPhase>();
			foreach (var contactEntity in contacts) {
				// No need to wake bodies when a joint removes collision between them (box3d).
				ContactLifecycle.DestroyContact(contactEntity, broadPhase, wakeBodies: false);
			}
			runtime.Return(contacts);
		}

		private static void ClearImpulses(JointType type, ref JointData data) {
			switch (type) {
				case JointType.Distance:
					data.Distance.Impulse = data.Distance.LowerImpulse = data.Distance.UpperImpulse = data.Distance.MotorImpulse = FP.Zero;
					break;
				case JointType.Motor:
					data.Motor.LinearVelocityImpulse = data.Motor.AngularVelocityImpulse = FVector3.Zero;
					data.Motor.LinearSpringImpulse = data.Motor.AngularSpringImpulse = FVector3.Zero;
					break;
				case JointType.Mover:
					data.Mover.ImpulseX = data.Mover.ImpulseZ = FP.Zero;
					break;
				case JointType.Parallel:
					data.Parallel.PerpImpulseX = data.Parallel.PerpImpulseY = FP.Zero;
					break;
				case JointType.Pogo:
					data.Pogo.Impulse = data.Pogo.Velocity = FP.Zero;
					break;
				case JointType.Prismatic:
					data.Prismatic.PerpImpulseY = data.Prismatic.PerpImpulseZ = FP.Zero;
					data.Prismatic.AngularImpulse = FVector3.Zero;
					data.Prismatic.SpringImpulse = data.Prismatic.MotorImpulse = data.Prismatic.LowerImpulse = data.Prismatic.UpperImpulse = FP.Zero;
					break;
				case JointType.Revolute:
					data.Revolute.LinearImpulse = FVector3.Zero;
					data.Revolute.PerpImpulseX = data.Revolute.PerpImpulseY = FP.Zero;
					data.Revolute.SpringImpulse = data.Revolute.MotorImpulse = data.Revolute.LowerImpulse = data.Revolute.UpperImpulse = FP.Zero;
					break;
				case JointType.Spherical:
					data.Spherical.LinearImpulse = data.Spherical.SpringImpulse = data.Spherical.MotorImpulse = FVector3.Zero;
					data.Spherical.LowerTwistImpulse = data.Spherical.UpperTwistImpulse = data.Spherical.SwingImpulse = FP.Zero;
					break;
				case JointType.Weld:
					data.Weld.LinearImpulse = data.Weld.AngularImpulse = FVector3.Zero;
					break;
			}
		}
	}
}
