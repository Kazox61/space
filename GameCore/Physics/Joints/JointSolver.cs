using System;
using FFS.Libraries.StaticEcs;
using Fixed;
using Fixed32;
using Shenanicode.Rollback;
using FP64 = Fixed64.FP;

namespace Space.GameCore;

public abstract partial class Core<TWorld> where TWorld : struct, ISessionType, IWorldType {
	/// <summary>
	/// Joint prepare/warm-start/solve, ported from box3d's joint.c and the per-type *_joint.c files.
	/// Runs inside <see cref="ContactSolverSystem"/>'s sub-stepped loop on the same packed
	/// <see cref="ContactSolverSystem.SolverBodyState"/> buffers as the contacts. Every joint has a
	/// valid state index: static bodies and the world anchor get state entries with zero inverse mass,
	/// so box3d's "dummy state for static bodies" and "only write dynamic bodies" both fall out of the
	/// math (a zero inverse mass leaves the velocity unchanged exactly).
	/// </summary>
	internal static class JointSolver {
		/// <summary>The body data prepare needs, gathered once per joint per step.</summary>
		internal struct BodyFrame {
			public FQuaternion Rotation;
			public FVector3 LocalCenter;
			public FPos Center;
			public FP InvMass;
			public FMatrix3 InvInertiaWorld;

			public static BodyFrame World => new() { Rotation = FQuaternion.Identity };

			public static BodyFrame From(in Body body) => new() {
				Rotation = body.Transform.Rotation,
				LocalCenter = body.LocalCenter,
				Center = body.Center,
				InvMass = body.InvMass,
				InvInertiaWorld = body.InvInertiaWorld,
			};
		}

		internal readonly struct StepContext {
			public readonly FP H;
			public readonly FP InvH;
			public readonly bool EnableWarmStarting;

			public StepContext(FP h, FP invH, bool enableWarmStarting) {
				H = h;
				InvH = invH;
				EnableWarmStarting = enableWarmStarting;
			}
		}

		// ---------------------------------------------------------------- dispatch

		public static void Prepare(ref JointSim joint, in BodyFrame a, in BodyFrame b, in StepContext context) {
			// Clamp joint hertz based on the time step to reduce jitter.
			var hertz = FP.Min(joint.Joint.ConstraintHertz, FP.Quarter * context.InvH);
			joint.ConstraintSoftness = Softness.Make(hertz, joint.Joint.ConstraintDampingRatio, context.H);
			joint.InvMassA = a.InvMass;
			joint.InvMassB = b.InvMass;
			joint.InvIA = a.InvInertiaWorld;
			joint.InvIB = b.InvInertiaWorld;
			joint.FixedRotation = JointMath.IsFixedRotation(a.InvInertiaWorld + b.InvInertiaWorld);

			switch (joint.Joint.Type) {
				case JointType.Distance:
					PrepareDistance(ref joint, a, b, context);
					break;
				case JointType.Motor:
					PrepareMotor(ref joint, a, b, context);
					break;
				case JointType.Mover:
					PrepareMover(ref joint, b, context);
					break;
				case JointType.Parallel:
					PrepareParallel(ref joint, a, b, context);
					break;
				case JointType.Pogo:
					PreparePogo(ref joint, a, b, context);
					break;
				case JointType.Prismatic:
					PreparePrismatic(ref joint, a, b, context);
					break;
				case JointType.Revolute:
					PrepareRevolute(ref joint, a, b, context);
					break;
				case JointType.Spherical:
					PrepareSpherical(ref joint, a, b, context);
					break;
				case JointType.Weld:
					PrepareWeld(ref joint, a, b, context);
					break;
				default:
					throw new ArgumentOutOfRangeException(nameof(joint), joint.Joint.Type, "Unknown joint type.");
			}
		}

		public static void WarmStart(ref JointSim joint, Span<ContactSolverSystem.SolverBodyState> states) {
			ref var stateA = ref states[joint.IndexA];
			ref var stateB = ref states[joint.IndexB];
			switch (joint.Joint.Type) {
				case JointType.Distance:
					WarmStartDistance(ref joint, ref stateA, ref stateB);
					break;
				case JointType.Motor:
					WarmStartMotor(ref joint, ref stateA, ref stateB);
					break;
				case JointType.Mover:
					WarmStartMover(ref joint, ref stateA, ref stateB);
					break;
				case JointType.Parallel:
					WarmStartParallel(ref joint, ref stateA, ref stateB);
					break;
				case JointType.Pogo:
					WarmStartPogo(ref joint, ref stateA, ref stateB);
					break;
				case JointType.Prismatic:
					WarmStartPrismatic(ref joint, ref stateA, ref stateB);
					break;
				case JointType.Revolute:
					WarmStartRevolute(ref joint, ref stateA, ref stateB);
					break;
				case JointType.Spherical:
					WarmStartSpherical(ref joint, ref stateA, ref stateB);
					break;
				case JointType.Weld:
					WarmStartWeld(ref joint, ref stateA, ref stateB);
					break;
			}
		}

		public static void Solve(ref JointSim joint, Span<ContactSolverSystem.SolverBodyState> states, in StepContext context, bool useBias) {
			ref var stateA = ref states[joint.IndexA];
			ref var stateB = ref states[joint.IndexB];
			switch (joint.Joint.Type) {
				case JointType.Distance:
					SolveDistance(ref joint, ref stateA, ref stateB, context, useBias);
					break;
				case JointType.Motor:
					SolveMotor(ref joint, ref stateA, ref stateB, context);
					break;
				case JointType.Mover:
					SolveMover(ref joint, ref stateA, ref stateB, context);
					break;
				case JointType.Parallel:
					SolveParallel(ref joint, ref stateA, ref stateB, context);
					break;
				case JointType.Pogo:
					SolvePogo(ref joint, ref stateA, ref stateB, context, useBias);
					break;
				case JointType.Prismatic:
					SolvePrismatic(ref joint, ref stateA, ref stateB, context, useBias);
					break;
				case JointType.Revolute:
					SolveRevolute(ref joint, ref stateA, ref stateB, context, useBias);
					break;
				case JointType.Spherical:
					SolveSpherical(ref joint, ref stateA, ref stateB, context, useBias);
					break;
				case JointType.Weld:
					SolveWeld(ref joint, ref stateA, ref stateB, context, useBias);
					break;
			}
		}

		/// <summary>Constraint force on body B, in world space (box3d's b3Joint_GetConstraintForce).</summary>
		public static FVector3 GetConstraintForce(in JointSim joint, FP invH, in BodyFrame a, in BodyFrame b) {
			switch (joint.Joint.Type) {
				case JointType.Distance: {
					ref readonly var d = ref joint.Joint.Data.Distance;
					ref readonly var ds = ref joint.Sim.Distance;
					var pA = a.Center + a.Rotation * (joint.Joint.LocalFrameA.Position - a.LocalCenter);
					var pB = b.Center + b.Rotation * (joint.Joint.LocalFrameB.Position - b.LocalCenter);
					var axis = FVector3.NormalizeSafe(pB - pA);
					return Scale(d.Impulse + d.LowerImpulse - d.UpperImpulse + d.MotorImpulse, invH) * axis;
				}
				case JointType.Motor:
					return ScaleVector(joint.Joint.Data.Motor.LinearVelocityImpulse + joint.Joint.Data.Motor.LinearSpringImpulse, invH);
				case JointType.Mover: {
					ref readonly var m = ref joint.Joint.Data.Mover;
					ref readonly var ms = ref joint.Sim.Mover;
					return ScaleVector(m.ImpulseX * ms.AxisX + m.ImpulseZ * ms.AxisZ, invH);
				}
				case JointType.Pogo:
					return Scale(joint.Joint.Data.Pogo.Impulse, invH) * joint.Joint.Data.Pogo.Normal;
				case JointType.Prismatic: {
					ref readonly var p = ref joint.Joint.Data.Prismatic;
					ref readonly var ps = ref joint.Sim.Prismatic;
					var impulse = new FVector3(p.MotorImpulse + p.LowerImpulse - p.UpperImpulse + p.SpringImpulse, p.PerpImpulseY, p.PerpImpulseZ);
					var frame = a.Rotation * joint.Joint.LocalFrameA.Rotation;
					return frame * ScaleVector(impulse, invH);
				}
				case JointType.Revolute:
					return ScaleVector(joint.Joint.Data.Revolute.LinearImpulse, invH);
				case JointType.Spherical:
					return ScaleVector(joint.Joint.Data.Spherical.LinearImpulse, invH);
				case JointType.Weld:
					return ScaleVector(joint.Joint.Data.Weld.LinearImpulse, invH);
				default:
					return FVector3.Zero;
			}
		}

		/// <summary>Constraint torque on body B, in world space (box3d's b3Joint_GetConstraintTorque).</summary>
		public static FVector3 GetConstraintTorque(in JointSim joint, FP invH) {
			switch (joint.Joint.Type) {
				case JointType.Motor:
					return ScaleVector(joint.Joint.Data.Motor.AngularVelocityImpulse + joint.Joint.Data.Motor.AngularSpringImpulse, invH);
				case JointType.Parallel: {
					ref readonly var p = ref joint.Joint.Data.Parallel;
					ref readonly var ps = ref joint.Sim.Parallel;
					return ScaleVector(p.PerpImpulseX * ps.PerpAxisX + p.PerpImpulseY * ps.PerpAxisY, invH);
				}
				case JointType.Prismatic:
					return ScaleVector(joint.Joint.Data.Prismatic.AngularImpulse, invH);
				case JointType.Revolute: {
					ref readonly var r = ref joint.Joint.Data.Revolute;
					ref readonly var rs = ref joint.Sim.Revolute;
					var axial = r.SpringImpulse + r.MotorImpulse + r.LowerImpulse - r.UpperImpulse;
					return ScaleVector(r.PerpImpulseX * rs.PerpAxisX + r.PerpImpulseY * rs.PerpAxisY + axial * rs.RotationAxisZ, invH);
				}
				case JointType.Spherical: {
					ref readonly var s = ref joint.Joint.Data.Spherical;
					ref readonly var ss = ref joint.Sim.Spherical;
					var impulse = s.SpringImpulse + s.MotorImpulse - s.SwingImpulse * ss.SwingAxis
						+ (s.LowerTwistImpulse - s.UpperTwistImpulse) * ss.TwistJacobian;
					return ScaleVector(impulse, invH);
				}
				case JointType.Weld:
					return ScaleVector(joint.Joint.Data.Weld.AngularImpulse, invH);
				default:
					return FVector3.Zero;
			}
		}

		/// <summary>
		/// Magnitudes of the linear and angular reaction, used for <see cref="Joint.ForceThreshold"/>
		/// and <see cref="Joint.TorqueThreshold"/> (box3d's b3GetJointReaction).
		/// </summary>
		public static void GetReaction(in JointSim joint, FP invH, out FP force, out FP torque) {
			FP linearImpulse;
			switch (joint.Joint.Type) {
				case JointType.Distance: {
					ref readonly var d = ref joint.Joint.Data.Distance;
					ref readonly var ds = ref joint.Sim.Distance;
					linearImpulse = FP.Abs(d.Impulse + d.LowerImpulse - d.UpperImpulse + d.MotorImpulse);
					break;
				}
				case JointType.Motor:
					linearImpulse = JointMath.Length64(joint.Joint.Data.Motor.LinearVelocityImpulse + joint.Joint.Data.Motor.LinearSpringImpulse);
					break;
				case JointType.Prismatic: {
					ref readonly var p = ref joint.Joint.Data.Prismatic;
					ref readonly var ps = ref joint.Sim.Prismatic;
					linearImpulse = JointMath.Length64(new FVector3(p.MotorImpulse + p.LowerImpulse - p.UpperImpulse, p.PerpImpulseY, p.PerpImpulseZ));
					break;
				}
				case JointType.Revolute:
					linearImpulse = JointMath.Length64(joint.Joint.Data.Revolute.LinearImpulse);
					break;
				case JointType.Spherical:
					linearImpulse = JointMath.Length64(joint.Joint.Data.Spherical.LinearImpulse);
					break;
				case JointType.Weld:
					linearImpulse = JointMath.Length64(joint.Joint.Data.Weld.LinearImpulse);
					break;
				case JointType.Mover:
					linearImpulse = JointMath.Length64(new FVector3(joint.Joint.Data.Mover.ImpulseX, joint.Joint.Data.Mover.ImpulseZ, FP.Zero));
					break;
				case JointType.Pogo:
					linearImpulse = FP.Abs(joint.Joint.Data.Pogo.Impulse);
					break;
				default:
					linearImpulse = FP.Zero;
					break;
			}

			force = Scale(linearImpulse, invH);
			torque = JointMath.Length64(GetConstraintTorque(joint, invH));
		}

		// ---------------------------------------------------------------- shared helpers

		/// <summary>Saturating scalar product, for impulse-to-force conversions.</summary>
		private static FP Scale(FP value, FP factor) => JointMath.Saturate(value.To64() * factor.To64());

		private static FVector3 ScaleVector(FVector3 value, FP factor) => JointMath.Saturate(value.To64() * factor.To64());

		/// <summary>
		/// One scalar constraint row: -massScale · mass · (cdot + bias) - impulseScale · accumulated,
		/// evaluated in Fixed64. Limit rows feed speculative biases of up to C / h, which can leave the
		/// Q16.16 range for far-away limits (box3d's distance joint defaults its max length to B3_HUGE).
		/// </summary>
		private static FP RowImpulse(FP massScale, FP mass, FP cdot, FP64 bias, FP impulseScale, FP accumulated) {
			var impulse = -(massScale.To64() * mass.To64()) * (cdot.To64() + bias) - impulseScale.To64() * accumulated.To64();
			return JointMath.Saturate(impulse);
		}

		/// <summary>Bias and softness for a one-sided limit row: speculative when separated, soft when violated.</summary>
		private static void LimitBias(FP c, in JointSim joint, in StepContext context, bool useBias, out FP64 bias, out FP massScale, out FP impulseScale) {
			bias = FP64.Zero;
			massScale = FP.One;
			impulseScale = FP.Zero;
			if (c > FP.Zero) {
				// speculation
				bias = c.To64() * context.InvH.To64();
			} else if (useBias) {
				bias = (joint.ConstraintSoftness.BiasRate * c).To64();
				massScale = joint.ConstraintSoftness.MassScale;
				impulseScale = joint.ConstraintSoftness.ImpulseScale;
			}
		}

		private static void ComputeFrames(in JointSim joint, in BodyFrame a, in BodyFrame b, out FTransform frameA, out FTransform frameB, out FVector3 deltaCenter) {
			// pf = rot(xf.q, f.p - lc): avoids round-off from going through the world position.
			frameA = new FTransform(a.Rotation * (joint.Joint.LocalFrameA.Position - a.LocalCenter), a.Rotation * joint.Joint.LocalFrameA.Rotation);
			frameB = new FTransform(b.Rotation * (joint.Joint.LocalFrameB.Position - b.LocalCenter), b.Rotation * joint.Joint.LocalFrameB.Rotation);
			deltaCenter = b.Center - a.Center;
		}

		private static FQuaternion RelativeRotation(FQuaternion quatA, FQuaternion quatB) {
			if (FQuaternion.Dot(quatA, quatB) < FP.Zero) {
				// this keeps the rotation angle in the range [-pi, pi]
				quatB = -quatB;
			}
			return JointMath.InvMulQuat(quatA, quatB);
		}

		private static void ApplyLinear(ref ContactSolverSystem.SolverBodyState a, ref ContactSolverSystem.SolverBodyState b, in JointSim joint, FVector3 rA, FVector3 rB, FVector3 impulse) {
			a.LinearVelocity -= joint.InvMassA * impulse;
			a.AngularVelocity -= joint.InvIA * FVector3.Cross(rA, impulse);
			b.LinearVelocity += joint.InvMassB * impulse;
			b.AngularVelocity += joint.InvIB * FVector3.Cross(rB, impulse);
		}

		// ---------------------------------------------------------------- distance

		private static void PrepareDistance(ref JointSim joint, in BodyFrame a, in BodyFrame b, in StepContext context) {
			ref var d = ref joint.Joint.Data.Distance;
			ref var ds = ref joint.Sim.Distance;
			ComputeFrames(joint, a, b, out var frameA, out var frameB, out ds.DeltaCenter);
			ds.AnchorA = frameA.Position;
			ds.AnchorB = frameB.Position;

			var rA = ds.AnchorA;
			var rB = ds.AnchorB;
			var axis = FVector3.NormalizeSafe(rB - rA + ds.DeltaCenter);
			var crA = FVector3.Cross(rA, axis);
			var crB = FVector3.Cross(rB, axis);
			var k = joint.InvMassA.To64() + joint.InvMassB.To64() + JointMath.QuadraticForm(joint.InvIA, crA) + JointMath.QuadraticForm(joint.InvIB, crB);
			ds.AxialMass = JointMath.InvertPositive(k);
			ds.DistanceSoftness = Softness.Make(d.Hertz, d.DampingRatio, context.H);

			if (!context.EnableWarmStarting) {
				d.Impulse = FP.Zero;
				d.LowerImpulse = FP.Zero;
				d.UpperImpulse = FP.Zero;
				d.MotorImpulse = FP.Zero;
				return;
			}

			// Clear impulses when features are disabled.
			var soft = d.EnableSpring && (d.MinLength < d.MaxLength || !d.EnableLimit);
			if (soft && d.Hertz <= FP.Zero) {
				d.Impulse = FP.Zero;
			}
			if (!soft || !d.EnableLimit) {
				d.LowerImpulse = FP.Zero;
				d.UpperImpulse = FP.Zero;
			}
			if (!soft || !d.EnableMotor) {
				d.MotorImpulse = FP.Zero;
			}
		}

		private static void WarmStartDistance(ref JointSim joint, ref ContactSolverSystem.SolverBodyState stateA, ref ContactSolverSystem.SolverBodyState stateB) {
			ref var d = ref joint.Joint.Data.Distance;
			ref var ds = ref joint.Sim.Distance;
			var rA = stateA.DeltaRotation * ds.AnchorA;
			var rB = stateB.DeltaRotation * ds.AnchorB;
			var separation = ds.DeltaCenter + (stateB.DeltaPosition - stateA.DeltaPosition) + (rB - rA);
			var axis = FVector3.NormalizeSafe(separation);
			var axialImpulse = d.Impulse + d.LowerImpulse - d.UpperImpulse + d.MotorImpulse;
			ApplyLinear(ref stateA, ref stateB, joint, rA, rB, axialImpulse * axis);
		}

		private static void SolveDistance(ref JointSim joint, ref ContactSolverSystem.SolverBodyState stateA, ref ContactSolverSystem.SolverBodyState stateB, in StepContext context, bool useBias) {
			ref var d = ref joint.Joint.Data.Distance;
			ref var ds = ref joint.Sim.Distance;

			// current anchors and separation
			var rA = stateA.DeltaRotation * ds.AnchorA;
			var rB = stateB.DeltaRotation * ds.AnchorB;
			var separation = ds.DeltaCenter + (stateB.DeltaPosition - stateA.DeltaPosition) + (rB - rA);
			var axis = FVector3.GetLengthAndNormalize(separation, out var length);

			// joint is soft if the spring is enabled and the limit is disabled or the limits differ
			if (d.EnableSpring && (d.MinLength < d.MaxLength || !d.EnableLimit)) {
				if (d.Hertz > FP.Zero) {
					var cdot = AxialVelocity(stateA, stateB, rA, rB, axis);
					var c = length - d.Length;
					var bias = (ds.DistanceSoftness.BiasRate * c).To64();
					var oldImpulse = d.Impulse;
					var impulse = RowImpulse(ds.DistanceSoftness.MassScale, ds.AxialMass, cdot, bias, ds.DistanceSoftness.ImpulseScale, oldImpulse);
					d.Impulse = FP.Clamp(oldImpulse + impulse, JointMath.MaxImpulse(context.H, d.LowerSpringForce), JointMath.MaxImpulse(context.H, d.UpperSpringForce));
					ApplyLinear(ref stateA, ref stateB, joint, rA, rB, (d.Impulse - oldImpulse) * axis);
				}

				if (d.EnableLimit) {
					// lower limit
					{
						var cdot = AxialVelocity(stateA, stateB, rA, rB, axis);
						LimitBias(length - d.MinLength, joint, context, useBias, out var bias, out var massScale, out var impulseScale);
						var impulse = RowImpulse(massScale, ds.AxialMass, cdot, bias, impulseScale, d.LowerImpulse);
						var newImpulse = FP.Max(FP.Zero, d.LowerImpulse + impulse);
						impulse = newImpulse - d.LowerImpulse;
						d.LowerImpulse = newImpulse;
						ApplyLinear(ref stateA, ref stateB, joint, rA, rB, impulse * axis);
					}

					// upper limit
					{
						var cdot = -AxialVelocity(stateA, stateB, rA, rB, axis);
						LimitBias(d.MaxLength - length, joint, context, useBias, out var bias, out var massScale, out var impulseScale);
						var impulse = RowImpulse(massScale, ds.AxialMass, cdot, bias, impulseScale, d.UpperImpulse);
						var newImpulse = FP.Max(FP.Zero, d.UpperImpulse + impulse);
						impulse = newImpulse - d.UpperImpulse;
						d.UpperImpulse = newImpulse;
						ApplyLinear(ref stateA, ref stateB, joint, rA, rB, -impulse * axis);
					}
				}

				if (d.EnableMotor) {
					var cdot = AxialVelocity(stateA, stateB, rA, rB, axis);
					var impulse = ds.AxialMass * (d.MotorSpeed - cdot);
					var oldImpulse = d.MotorImpulse;
					var maxImpulse = JointMath.MaxImpulse(context.H, d.MaxMotorForce);
					d.MotorImpulse = FP.Clamp(d.MotorImpulse + impulse, -maxImpulse, maxImpulse);
					ApplyLinear(ref stateA, ref stateB, joint, rA, rB, (d.MotorImpulse - oldImpulse) * axis);
				}
			} else {
				// rigid constraint
				var cdot = AxialVelocity(stateA, stateB, rA, rB, axis);
				var c = length - d.Length;
				var bias = FP64.Zero;
				var massScale = FP.One;
				var impulseScale = FP.Zero;
				if (useBias) {
					bias = (joint.ConstraintSoftness.BiasRate * c).To64();
					massScale = joint.ConstraintSoftness.MassScale;
					impulseScale = joint.ConstraintSoftness.ImpulseScale;
				}
				var impulse = RowImpulse(massScale, ds.AxialMass, cdot, bias, impulseScale, d.Impulse);
				d.Impulse += impulse;
				ApplyLinear(ref stateA, ref stateB, joint, rA, rB, impulse * axis);
			}
		}

		private static FP AxialVelocity(in ContactSolverSystem.SolverBodyState a, in ContactSolverSystem.SolverBodyState b, FVector3 rA, FVector3 rB, FVector3 axis) {
			var vr = b.LinearVelocity - a.LinearVelocity + FVector3.Cross(b.AngularVelocity, rB) - FVector3.Cross(a.AngularVelocity, rA);
			return FVector3.Dot(axis, vr);
		}

		// ---------------------------------------------------------------- motor

		private static void PrepareMotor(ref JointSim joint, in BodyFrame a, in BodyFrame b, in StepContext context) {
			ref var m = ref joint.Joint.Data.Motor;
			ref var ms = ref joint.Sim.Motor;
			ComputeFrames(joint, a, b, out ms.FrameA, out ms.FrameB, out ms.DeltaCenter);
			ms.LinearSpring = Softness.Make(m.LinearHertz, m.LinearDampingRatio, context.H);
			ms.AngularSpring = Softness.Make(m.AngularHertz, m.AngularDampingRatio, context.H);
			ms.AngularMass = JointMath.Invert(joint.InvIA + joint.InvIB);

			if (!context.EnableWarmStarting) {
				m.LinearVelocityImpulse = FVector3.Zero;
				m.AngularVelocityImpulse = FVector3.Zero;
				m.LinearSpringImpulse = FVector3.Zero;
				m.AngularSpringImpulse = FVector3.Zero;
				return;
			}

			// Clear impulses when features are disabled.
			if (!(m.MaxSpringForce > FP.Zero && m.LinearHertz > FP.Zero)) {
				m.LinearSpringImpulse = FVector3.Zero;
			}
			if (!(m.MaxVelocityForce > FP.Zero)) {
				m.LinearVelocityImpulse = FVector3.Zero;
			}
			if (joint.FixedRotation || !(m.MaxSpringTorque > FP.Zero && m.AngularHertz > FP.Zero)) {
				m.AngularSpringImpulse = FVector3.Zero;
			}
			if (joint.FixedRotation || !(m.MaxVelocityTorque > FP.Zero)) {
				m.AngularVelocityImpulse = FVector3.Zero;
			}
		}

		private static void WarmStartMotor(ref JointSim joint, ref ContactSolverSystem.SolverBodyState stateA, ref ContactSolverSystem.SolverBodyState stateB) {
			ref var m = ref joint.Joint.Data.Motor;
			ref var ms = ref joint.Sim.Motor;
			var rA = stateA.DeltaRotation * ms.FrameA.Position;
			var rB = stateB.DeltaRotation * ms.FrameB.Position;
			var linearImpulse = m.LinearVelocityImpulse + m.LinearSpringImpulse;
			var angularImpulse = m.AngularVelocityImpulse + m.AngularSpringImpulse;

			stateA.LinearVelocity -= joint.InvMassA * linearImpulse;
			stateA.AngularVelocity -= joint.InvIA * (FVector3.Cross(rA, linearImpulse) + angularImpulse);
			stateB.LinearVelocity += joint.InvMassB * linearImpulse;
			stateB.AngularVelocity += joint.InvIB * (FVector3.Cross(rB, linearImpulse) + angularImpulse);
		}

		private static void SolveMotor(ref JointSim joint, ref ContactSolverSystem.SolverBodyState stateA, ref ContactSolverSystem.SolverBodyState stateB, in StepContext context) {
			ref var m = ref joint.Joint.Data.Motor;
			ref var ms = ref joint.Sim.Motor;
			var vA = stateA.LinearVelocity;
			var wA = stateA.AngularVelocity;
			var vB = stateB.LinearVelocity;
			var wB = stateB.AngularVelocity;

			var quatA = stateA.DeltaRotation * ms.FrameA.Rotation;
			var quatB = stateB.DeltaRotation * ms.FrameB.Rotation;
			var relQ = RelativeRotation(quatA, quatB);

			// angular spring
			if (m.MaxSpringTorque > FP.Zero && m.AngularHertz > FP.Zero) {
				var deltaRotation = JointMath.DeltaQuatToRotation(relQ, FQuaternion.Identity);
				var c = -(quatA * deltaRotation);
				var bias = ms.AngularSpring.BiasRate * c;
				var cdot = wB - wA;
				var maxImpulse = JointMath.MaxImpulse(context.H, m.MaxSpringTorque);
				var oldImpulse = m.AngularSpringImpulse;
				var impulse = -ms.AngularSpring.MassScale * (ms.AngularMass * (cdot + bias)) - ms.AngularSpring.ImpulseScale * oldImpulse;
				m.AngularSpringImpulse = JointMath.ClampLength(oldImpulse + impulse, maxImpulse);
				impulse = m.AngularSpringImpulse - oldImpulse;
				wA -= joint.InvIA * impulse;
				wB += joint.InvIB * impulse;
			}

			// angular velocity
			if (m.MaxVelocityTorque > FP.Zero) {
				var cdot = wB - wA - m.AngularVelocity;
				var impulse = -(ms.AngularMass * cdot);
				var maxImpulse = JointMath.MaxImpulse(context.H, m.MaxVelocityTorque);
				var oldImpulse = m.AngularVelocityImpulse;
				m.AngularVelocityImpulse = JointMath.ClampLength(oldImpulse + impulse, maxImpulse);
				impulse = m.AngularVelocityImpulse - oldImpulse;
				wA -= joint.InvIA * impulse;
				wB += joint.InvIB * impulse;
			}

			var rA = stateA.DeltaRotation * ms.FrameA.Position;
			var rB = stateB.DeltaRotation * ms.FrameB.Position;

			// linear spring
			if (m.MaxSpringForce > FP.Zero && m.LinearHertz > FP.Zero) {
				var c = stateB.DeltaPosition - stateA.DeltaPosition + (rB - rA) + ms.DeltaCenter;
				var bias = ms.LinearSpring.BiasRate * c;
				var cdot = vB + FVector3.Cross(wB, rB) - (vA + FVector3.Cross(wA, rA));
				var solution = JointMath.SolvePointConstraint(joint.InvMassA, joint.InvMassB, joint.InvIA, joint.InvIB, rA, rB, cdot + bias);
				var oldImpulse = m.LinearSpringImpulse;
				var impulse = -ms.LinearSpring.MassScale * solution - ms.LinearSpring.ImpulseScale * oldImpulse;
				m.LinearSpringImpulse = JointMath.ClampLength(oldImpulse + impulse, JointMath.MaxImpulse(context.H, m.MaxSpringForce));
				impulse = m.LinearSpringImpulse - oldImpulse;

				vA -= joint.InvMassA * impulse;
				wA -= joint.InvIA * FVector3.Cross(rA, impulse);
				vB += joint.InvMassB * impulse;
				wB += joint.InvIB * FVector3.Cross(rB, impulse);
			}

			// linear velocity
			if (m.MaxVelocityForce > FP.Zero) {
				var cdot = vB + FVector3.Cross(wB, rB) - (vA + FVector3.Cross(wA, rA)) - m.LinearVelocity;
				var impulse = -JointMath.SolvePointConstraint(joint.InvMassA, joint.InvMassB, joint.InvIA, joint.InvIB, rA, rB, cdot);
				var oldImpulse = m.LinearVelocityImpulse;
				m.LinearVelocityImpulse = JointMath.ClampLength(oldImpulse + impulse, JointMath.MaxImpulse(context.H, m.MaxVelocityForce));
				impulse = m.LinearVelocityImpulse - oldImpulse;

				vA -= joint.InvMassA * impulse;
				wA -= joint.InvIA * FVector3.Cross(rA, impulse);
				vB += joint.InvMassB * impulse;
				wB += joint.InvIB * FVector3.Cross(rB, impulse);
			}

			stateA.LinearVelocity = vA;
			stateA.AngularVelocity = wA;
			stateB.LinearVelocity = vB;
			stateB.AngularVelocity = wB;
		}

		// ---------------------------------------------------------------- mover

		private static void PrepareMover(ref JointSim joint, in BodyFrame b, in StepContext context) {
			ref var m = ref joint.Joint.Data.Mover;
			ref var ms = ref joint.Sim.Mover;
			// The mover only drives linear velocity: box3d zeroes the inertia so rotation never enters.
			joint.InvIA = FMatrix3.Zero;
			joint.InvIB = FMatrix3.Zero;

			var matrixB = FMatrix3.FromQuaternion(b.Rotation * joint.Joint.LocalFrameB.Rotation);
			ms.AxisX = matrixB.Cx;
			ms.AxisZ = matrixB.Cz;
			ms.LinearMass = JointMath.InvertPositive(joint.InvMassA.To64() + joint.InvMassB.To64());

			if (!context.EnableWarmStarting) {
				m.ImpulseX = FP.Zero;
				m.ImpulseZ = FP.Zero;
			}
		}

		private static void WarmStartMover(ref JointSim joint, ref ContactSolverSystem.SolverBodyState stateA, ref ContactSolverSystem.SolverBodyState stateB) {
			ref var m = ref joint.Joint.Data.Mover;
			ref var ms = ref joint.Sim.Mover;
			var impulse = m.ImpulseX * ms.AxisX + m.ImpulseZ * ms.AxisZ;
			stateA.LinearVelocity -= joint.InvMassA * impulse;
			stateB.LinearVelocity += joint.InvMassB * impulse;
		}

		private static void SolveMover(ref JointSim joint, ref ContactSolverSystem.SolverBodyState stateA, ref ContactSolverSystem.SolverBodyState stateB, in StepContext context) {
			ref var m = ref joint.Joint.Data.Mover;
			ref var ms = ref joint.Sim.Mover;
			var vA = stateA.LinearVelocity;
			var vB = stateB.LinearVelocity;

			var vr = vB - vA - m.LinearVelocity;
			var deltaX = -ms.LinearMass * FVector3.Dot(vr, ms.AxisX);
			var deltaZ = -ms.LinearMass * FVector3.Dot(vr, ms.AxisZ);
			var newX = m.ImpulseX + deltaX;
			var newZ = m.ImpulseZ + deltaZ;
			JointMath.ClampLength(ref newX, ref newZ, JointMath.MaxImpulse(context.H, m.MaxForce));

			deltaX = newX - m.ImpulseX;
			deltaZ = newZ - m.ImpulseZ;
			m.ImpulseX = newX;
			m.ImpulseZ = newZ;

			var impulse = deltaX * ms.AxisX + deltaZ * ms.AxisZ;
			stateA.LinearVelocity = vA - joint.InvMassA * impulse;
			stateB.LinearVelocity = vB + joint.InvMassB * impulse;
		}

		// ---------------------------------------------------------------- parallel

		private static void PrepareParallel(ref JointSim joint, in BodyFrame a, in BodyFrame b, in StepContext context) {
			ref var p = ref joint.Joint.Data.Parallel;
			ref var ps = ref joint.Sim.Parallel;
			ps.QuatA = a.Rotation * joint.Joint.LocalFrameA.Rotation;
			ps.QuatB = b.Rotation * joint.Joint.LocalFrameB.Rotation;

			// These are needed for warm starting.
			var relQ = RelativeRotation(ps.QuatA, ps.QuatB);
			ps.PerpAxisX = JointMath.PerpAxis(ps.QuatA, relQ, FVector3.Right);
			ps.PerpAxisY = JointMath.PerpAxis(ps.QuatA, relQ, FVector3.Up);
			ps.Softness = Softness.Make(p.Hertz, p.DampingRatio, context.H);

			if (!context.EnableWarmStarting || joint.FixedRotation || !(p.MaxTorque > FP.Zero)) {
				p.PerpImpulseX = FP.Zero;
				p.PerpImpulseY = FP.Zero;
			}
		}

		private static void WarmStartParallel(ref JointSim joint, ref ContactSolverSystem.SolverBodyState stateA, ref ContactSolverSystem.SolverBodyState stateB) {
			ref var p = ref joint.Joint.Data.Parallel;
			ref var ps = ref joint.Sim.Parallel;
			var angularImpulse = p.PerpImpulseX * ps.PerpAxisX + p.PerpImpulseY * ps.PerpAxisY;
			stateA.AngularVelocity -= joint.InvIA * angularImpulse;
			stateB.AngularVelocity += joint.InvIB * angularImpulse;
		}

		private static void SolveParallel(ref JointSim joint, ref ContactSolverSystem.SolverBodyState stateA, ref ContactSolverSystem.SolverBodyState stateB, in StepContext context) {
			ref var p = ref joint.Joint.Data.Parallel;
			ref var ps = ref joint.Sim.Parallel;
			if (joint.FixedRotation || !(p.MaxTorque > FP.Zero)) {
				return;
			}

			var wA = stateA.AngularVelocity;
			var wB = stateB.AngularVelocity;
			var quatA = stateA.DeltaRotation * ps.QuatA;
			var quatB = stateB.DeltaRotation * ps.QuatB;
			var relQ = RelativeRotation(quatA, quatB);

			var biasX = ps.Softness.BiasRate * relQ.X;
			var biasY = ps.Softness.BiasRate * relQ.Y;

			// Collinearity constraint as 2-by-2
			var perpAxisX = JointMath.PerpAxis(quatA, relQ, FVector3.Right);
			var perpAxisY = JointMath.PerpAxis(quatA, relQ, FVector3.Up);
			ps.PerpAxisX = perpAxisX;
			ps.PerpAxisY = perpAxisY;

			var invInertiaSum = joint.InvIA + joint.InvIB;
			var kxx = JointMath.QuadraticForm(invInertiaSum, perpAxisX);
			var kyy = JointMath.QuadraticForm(invInertiaSum, perpAxisY);
			var kxy = JointMath.BilinearForm(invInertiaSum, perpAxisX, perpAxisY);

			var wRel = wB - wA;
			var cdotX = FVector3.Dot(wRel, perpAxisX);
			var cdotY = FVector3.Dot(wRel, perpAxisY);

			var oldX = p.PerpImpulseX;
			var oldY = p.PerpImpulseY;
			JointMath.Solve2(kxx, kxy, kyy, cdotX + biasX, cdotY + biasY, out var solX, out var solY);
			var newX = oldX - ps.Softness.MassScale * solX - ps.Softness.ImpulseScale * oldX;
			var newY = oldY - ps.Softness.MassScale * solY - ps.Softness.ImpulseScale * oldY;
			JointMath.ClampLength(ref newX, ref newY, JointMath.MaxImpulse(context.H, p.MaxTorque));
			p.PerpImpulseX = newX;
			p.PerpImpulseY = newY;

			var angularImpulse = (newX - oldX) * perpAxisX + (newY - oldY) * perpAxisY;
			stateA.AngularVelocity = wA - joint.InvIA * angularImpulse;
			stateB.AngularVelocity = wB + joint.InvIB * angularImpulse;
		}

		// ---------------------------------------------------------------- pogo

		private static void PreparePogo(ref JointSim joint, in BodyFrame a, in BodyFrame b, in StepContext context) {
			ref var p = ref joint.Joint.Data.Pogo;
			ref var ps = ref joint.Sim.Pogo;
			ComputeFrames(joint, a, b, out ps.FrameA, out ps.FrameB, out ps.DeltaCenter);

			var rnA = FVector3.Cross(ps.FrameA.Position, p.Normal);
			var rnB = FVector3.Cross(ps.FrameB.Position, p.Normal);
			var k = joint.InvMassA.To64() + joint.InvMassB.To64() + JointMath.QuadraticForm(joint.InvIA, rnA) + JointMath.QuadraticForm(joint.InvIB, rnB);
			ps.LinearMass = JointMath.InvertPositive(k);

			if (!context.EnableWarmStarting) {
				p.Velocity = FP.Zero;
				p.Impulse = FP.Zero;
			}
		}

		private static void WarmStartPogo(ref JointSim joint, ref ContactSolverSystem.SolverBodyState stateA, ref ContactSolverSystem.SolverBodyState stateB) {
			ref var p = ref joint.Joint.Data.Pogo;
			ref var ps = ref joint.Sim.Pogo;
			if (p.Hertz == FP.Zero) {
				p.Impulse = FP.Zero;
				return;
			}
			var rA = stateA.DeltaRotation * ps.FrameA.Position;
			var rB = stateB.DeltaRotation * ps.FrameB.Position;
			ApplyLinear(ref stateA, ref stateB, joint, rA, rB, p.Impulse * p.Normal);
		}

		private static void SolvePogo(ref JointSim joint, ref ContactSolverSystem.SolverBodyState stateA, ref ContactSolverSystem.SolverBodyState stateB, in StepContext context, bool useBias) {
			ref var p = ref joint.Joint.Data.Pogo;
			ref var ps = ref joint.Sim.Pogo;
			if (p.Hertz == FP.Zero) {
				p.Impulse = FP.Zero;
				p.Velocity = FP.Zero;
				return;
			}

			var rA = stateA.DeltaRotation * ps.FrameA.Position;
			var rB = stateB.DeltaRotation * ps.FrameB.Position;

			var bias = FP.Zero;
			if (useBias) {
				// A custom position correction designed to avoid feeding velocity into the mover body.
				// Otherwise the mover can make huge jumps going up stairs. This still works with
				// continuous collision.
				var d = stateB.DeltaPosition - stateA.DeltaPosition + (rB - rA) + ps.DeltaCenter;

				// The pogo axis is usually fixed as the world y-axis. Different than the ground normal.
				var pogoAxis = ps.FrameB.Rotation * FVector3.Up;
				var c = FVector3.Dot(pogoAxis, d) - p.RestLength;

				// This could be divided by dot(normal, pogoAxis) to account for the constraint
				// direction, but box3d prefers diminishing the recovery rate to risking a huge one.
				p.Velocity = JointMath.SpringDamper(p.Hertz, p.DampingRatio, c, p.Velocity, context.H);
				bias = -p.Velocity;
			}

			var vr = stateB.LinearVelocity + FVector3.Cross(stateB.AngularVelocity, rB) - (stateA.LinearVelocity + FVector3.Cross(stateA.AngularVelocity, rA));
			var cdot = FVector3.Dot(p.Normal, vr);

			var maxTensionImpulse = JointMath.MaxImpulse(context.H, p.MaxTensionForce);
			var maxCompressionImpulse = JointMath.MaxImpulse(context.H, p.MaxCompressionForce);
			var oldImpulse = p.Impulse;
			var impulse = RowImpulse(FP.One, ps.LinearMass, cdot, bias.To64(), FP.Zero, FP.Zero);
			p.Impulse = FP.Clamp(p.Impulse + impulse, -maxTensionImpulse, maxCompressionImpulse);
			ApplyLinear(ref stateA, ref stateB, joint, rA, rB, (p.Impulse - oldImpulse) * p.Normal);
		}

		// ---------------------------------------------------------------- prismatic

		private static void PreparePrismatic(ref JointSim joint, in BodyFrame a, in BodyFrame b, in StepContext context) {
			ref var p = ref joint.Joint.Data.Prismatic;
			ref var ps = ref joint.Sim.Prismatic;
			ComputeFrames(joint, a, b, out ps.FrameA, out ps.FrameB, out ps.DeltaCenter);
			ps.RotationMass = JointMath.Invert(joint.InvIA + joint.InvIB);

			// Initial joint axes in world space
			var matrixA = FMatrix3.FromQuaternion(ps.FrameA.Rotation);
			ps.JointAxis = matrixA.Cx;
			ps.PerpAxisY = matrixA.Cy;
			ps.PerpAxisZ = matrixA.Cz;
			ps.SpringSoftness = Softness.Make(p.Hertz, p.DampingRatio, context.H);

			if (!context.EnableWarmStarting) {
				p.PerpImpulseY = FP.Zero;
				p.PerpImpulseZ = FP.Zero;
				p.AngularImpulse = FVector3.Zero;
				p.MotorImpulse = FP.Zero;
				p.SpringImpulse = FP.Zero;
				p.LowerImpulse = FP.Zero;
				p.UpperImpulse = FP.Zero;
			} else if (joint.FixedRotation) {
				p.AngularImpulse = FVector3.Zero;
			}
		}

		private static void WarmStartPrismatic(ref JointSim joint, ref ContactSolverSystem.SolverBodyState stateA, ref ContactSolverSystem.SolverBodyState stateB) {
			ref var p = ref joint.Joint.Data.Prismatic;
			ref var ps = ref joint.Sim.Prismatic;
			var rA = stateA.DeltaRotation * ps.FrameA.Position;
			var rB = stateB.DeltaRotation * ps.FrameB.Position;
			var d = stateB.DeltaPosition - stateA.DeltaPosition + ps.DeltaCenter + (rB - rA);
			var jointAxis = stateA.DeltaRotation * ps.JointAxis;
			var perpY = stateA.DeltaRotation * ps.PerpAxisY;
			var perpZ = stateA.DeltaRotation * ps.PerpAxisZ;
			var rAd = rA + d;

			var axialImpulse = p.SpringImpulse + p.MotorImpulse + p.LowerImpulse - p.UpperImpulse;
			var impulse = axialImpulse * jointAxis + p.PerpImpulseY * perpY + p.PerpImpulseZ * perpZ;
			var lA = FVector3.Cross(rAd, impulse) + p.AngularImpulse;
			var lB = FVector3.Cross(rB, impulse) + p.AngularImpulse;

			stateA.LinearVelocity -= joint.InvMassA * impulse;
			stateA.AngularVelocity -= joint.InvIA * lA;
			stateB.LinearVelocity += joint.InvMassB * impulse;
			stateB.AngularVelocity += joint.InvIB * lB;
		}

		private static void SolvePrismatic(ref JointSim joint, ref ContactSolverSystem.SolverBodyState stateA, ref ContactSolverSystem.SolverBodyState stateB, in StepContext context, bool useBias) {
			ref var p = ref joint.Joint.Data.Prismatic;
			ref var ps = ref joint.Sim.Prismatic;
			var mA = joint.InvMassA;
			var mB = joint.InvMassB;
			var iA = joint.InvIA;
			var iB = joint.InvIB;

			var vA = stateA.LinearVelocity;
			var wA = stateA.AngularVelocity;
			var vB = stateB.LinearVelocity;
			var wB = stateB.AngularVelocity;

			var rA = stateA.DeltaRotation * ps.FrameA.Position;
			var rB = stateB.DeltaRotation * ps.FrameB.Position;
			var d = stateB.DeltaPosition - stateA.DeltaPosition + ps.DeltaCenter + (rB - rA);
			var rAd = rA + d;

			var jointAxis = stateA.DeltaRotation * ps.JointAxis;
			var sAx = FVector3.Cross(rAd, jointAxis);
			var sBx = FVector3.Cross(rB, jointAxis);
			var jointTranslation = FVector3.Dot(d, jointAxis);

			// The axial effective mass must be fresh to avoid divergence when the joint is stressed
			var ka = mA.To64() + mB.To64() + JointMath.QuadraticForm(iA, sAx) + JointMath.QuadraticForm(iB, sBx);
			var axialMass = JointMath.InvertPositive(ka);

			if (p.EnableSpring) {
				var c = jointTranslation - p.TargetTranslation;
				var bias = (ps.SpringSoftness.BiasRate * c).To64();
				var cdot = FVector3.Dot(vB + FVector3.Cross(wB, rB) - vA - FVector3.Cross(wA, rAd), jointAxis);
				var deltaImpulse = RowImpulse(ps.SpringSoftness.MassScale, axialMass, cdot, bias, ps.SpringSoftness.ImpulseScale, p.SpringImpulse);
				p.SpringImpulse += deltaImpulse;
				ApplyAxial(deltaImpulse);
			}

			if (p.EnableMotor) {
				var cdot = FVector3.Dot(vB + FVector3.Cross(wB, rB) - vA - FVector3.Cross(wA, rAd), jointAxis) - p.MotorSpeed;
				var maxImpulse = JointMath.MaxImpulse(context.H, p.MaxMotorForce);
				var newImpulse = FP.Clamp(p.MotorImpulse - axialMass * cdot, -maxImpulse, maxImpulse);
				var deltaImpulse = newImpulse - p.MotorImpulse;
				p.MotorImpulse = newImpulse;
				ApplyAxial(deltaImpulse);
			}

			if (p.EnableLimit) {
				var speculativeDistance = FP.Quarter * (p.UpperTranslation - p.LowerTranslation);

				// Lower limit
				{
					var c = jointTranslation - p.LowerTranslation;
					if (c < speculativeDistance) {
						LimitBias(c, joint, context, useBias, out var bias, out var massScale, out var impulseScale);
						var cdot = FVector3.Dot(vB + FVector3.Cross(wB, rB) - vA - FVector3.Cross(wA, rAd), jointAxis);
						var oldImpulse = p.LowerImpulse;
						var deltaImpulse = RowImpulse(massScale, axialMass, cdot, bias, impulseScale, oldImpulse);
						p.LowerImpulse = FP.Max(oldImpulse + deltaImpulse, FP.Zero);
						ApplyAxial(p.LowerImpulse - oldImpulse);
					} else {
						p.LowerImpulse = FP.Zero;
					}
				}

				// Upper limit
				{
					var c = p.UpperTranslation - jointTranslation;
					if (c < speculativeDistance) {
						LimitBias(c, joint, context, useBias, out var bias, out var massScale, out var impulseScale);
						// sign flipped on Cdot
						var cdot = -FVector3.Dot(vB + FVector3.Cross(wB, rB) - vA - FVector3.Cross(wA, rAd), jointAxis);
						var oldImpulse = p.UpperImpulse;
						var deltaImpulse = RowImpulse(massScale, axialMass, cdot, bias, impulseScale, oldImpulse);
						p.UpperImpulse = FP.Max(oldImpulse + deltaImpulse, FP.Zero);
						// sign flipped on applied impulse
						ApplyAxial(oldImpulse - p.UpperImpulse);
					} else {
						p.UpperImpulse = FP.Zero;
					}
				}
			}

			// Rotation constraint
			if (!joint.FixedRotation) {
				var bias = FVector3.Zero;
				var massScale = FP.One;
				var impulseScale = FP.Zero;
				if (useBias) {
					var quatA = stateA.DeltaRotation * ps.FrameA.Rotation;
					var quatB = stateB.DeltaRotation * ps.FrameB.Rotation;
					var relQ = JointMath.InvMulQuat(quatA, quatB);
					var deltaRotation = JointMath.DeltaQuatToRotation(relQ, FQuaternion.Identity);
					var c = -(quatA * deltaRotation);
					bias = joint.ConstraintSoftness.BiasRate * c;
					massScale = joint.ConstraintSoftness.MassScale;
					impulseScale = joint.ConstraintSoftness.ImpulseScale;
				}

				var cdot = wB - wA;
				var impulse = -massScale * (ps.RotationMass * (cdot + bias)) - impulseScale * p.AngularImpulse;
				p.AngularImpulse += impulse;
				wA -= iA * impulse;
				wB += iB * impulse;
			}

			// Solve point-to-line constraint
			{
				var perpY = stateA.DeltaRotation * ps.PerpAxisY;
				var perpZ = stateA.DeltaRotation * ps.PerpAxisZ;

				var biasY = FP.Zero;
				var biasZ = FP.Zero;
				var massScale = FP.One;
				var impulseScale = FP.Zero;
				if (useBias) {
					biasY = joint.ConstraintSoftness.BiasRate * FVector3.Dot(perpY, d);
					biasZ = joint.ConstraintSoftness.BiasRate * FVector3.Dot(perpZ, d);
					massScale = joint.ConstraintSoftness.MassScale;
					impulseScale = joint.ConstraintSoftness.ImpulseScale;
				}

				var vRel = vB + FVector3.Cross(wB, rB) - vA - FVector3.Cross(wA, rAd);
				var cdotY = FVector3.Dot(perpY, vRel);
				var cdotZ = FVector3.Dot(perpZ, vRel);

				var sAy = FVector3.Cross(rAd, perpY);
				var sBy = FVector3.Cross(rB, perpY);
				var sAz = FVector3.Cross(rAd, perpZ);
				var sBz = FVector3.Cross(rB, perpZ);

				var m = mA.To64() + mB.To64();
				var kyy = m + JointMath.QuadraticForm(iA, sAy) + JointMath.QuadraticForm(iB, sBy);
				var kyz = JointMath.BilinearForm(iA, sAy, sAz) + JointMath.BilinearForm(iB, sBy, sBz);
				var kzz = m + JointMath.QuadraticForm(iA, sAz) + JointMath.QuadraticForm(iB, sBz);

				JointMath.Solve2(kyy, kyz, kzz, cdotY + biasY, cdotZ + biasZ, out var solY, out var solZ);
				var deltaY = -massScale * solY - impulseScale * p.PerpImpulseY;
				var deltaZ = -massScale * solZ - impulseScale * p.PerpImpulseZ;
				p.PerpImpulseY += deltaY;
				p.PerpImpulseZ += deltaZ;

				var impulse = deltaY * perpY + deltaZ * perpZ;
				vA -= mA * impulse;
				wA -= iA * (deltaY * sAy + deltaZ * sAz);
				vB += mB * impulse;
				wB += iB * (deltaY * sBy + deltaZ * sBz);
			}

			stateA.LinearVelocity = vA;
			stateA.AngularVelocity = wA;
			stateB.LinearVelocity = vB;
			stateB.AngularVelocity = wB;

			void ApplyAxial(FP deltaImpulse) {
				var impulse = deltaImpulse * jointAxis;
				vA -= mA * impulse;
				wA -= iA * (deltaImpulse * sAx);
				vB += mB * impulse;
				wB += iB * (deltaImpulse * sBx);
			}
		}

		// ---------------------------------------------------------------- revolute

		private static void PrepareRevolute(ref JointSim joint, in BodyFrame a, in BodyFrame b, in StepContext context) {
			ref var r = ref joint.Joint.Data.Revolute;
			ref var rs = ref joint.Sim.Revolute;
			ComputeFrames(joint, a, b, out rs.FrameA, out rs.FrameB, out rs.DeltaCenter);

			// Rotation axis is the z-axis of body A.
			var invInertiaSum = joint.InvIA + joint.InvIB;
			rs.RotationAxisZ = rs.FrameA.Rotation * FVector3.Forward;
			rs.AxialMass = JointMath.InvertPositive(JointMath.QuadraticForm(invInertiaSum, rs.RotationAxisZ));

			// These are needed for warm starting.
			var relQ = RelativeRotation(rs.FrameA.Rotation, rs.FrameB.Rotation);
			rs.PerpAxisX = JointMath.PerpAxis(rs.FrameA.Rotation, relQ, FVector3.Right);
			rs.PerpAxisY = JointMath.PerpAxis(rs.FrameA.Rotation, relQ, FVector3.Up);
			rs.SpringSoftness = Softness.Make(r.Hertz, r.DampingRatio, context.H);

			if (!context.EnableWarmStarting) {
				r.LinearImpulse = FVector3.Zero;
			}
			if (!context.EnableWarmStarting || joint.FixedRotation) {
				r.PerpImpulseX = FP.Zero;
				r.PerpImpulseY = FP.Zero;
				r.MotorImpulse = FP.Zero;
				r.SpringImpulse = FP.Zero;
				r.LowerImpulse = FP.Zero;
				r.UpperImpulse = FP.Zero;
			}
		}

		private static void WarmStartRevolute(ref JointSim joint, ref ContactSolverSystem.SolverBodyState stateA, ref ContactSolverSystem.SolverBodyState stateB) {
			ref var r = ref joint.Joint.Data.Revolute;
			ref var rs = ref joint.Sim.Revolute;
			var rA = stateA.DeltaRotation * rs.FrameA.Position;
			var rB = stateB.DeltaRotation * rs.FrameB.Position;

			var axialImpulse = r.SpringImpulse + r.MotorImpulse + r.LowerImpulse - r.UpperImpulse;
			var angularImpulse = r.PerpImpulseX * rs.PerpAxisX + r.PerpImpulseY * rs.PerpAxisY + axialImpulse * rs.RotationAxisZ;

			stateA.LinearVelocity -= joint.InvMassA * r.LinearImpulse;
			stateA.AngularVelocity -= joint.InvIA * (FVector3.Cross(rA, r.LinearImpulse) + angularImpulse);
			stateB.LinearVelocity += joint.InvMassB * r.LinearImpulse;
			stateB.AngularVelocity += joint.InvIB * (FVector3.Cross(rB, r.LinearImpulse) + angularImpulse);
		}

		private static void SolveRevolute(ref JointSim joint, ref ContactSolverSystem.SolverBodyState stateA, ref ContactSolverSystem.SolverBodyState stateB, in StepContext context, bool useBias) {
			ref var r = ref joint.Joint.Data.Revolute;
			ref var rs = ref joint.Sim.Revolute;
			var iA = joint.InvIA;
			var iB = joint.InvIB;

			var vA = stateA.LinearVelocity;
			var wA = stateA.AngularVelocity;
			var vB = stateB.LinearVelocity;
			var wB = stateB.AngularVelocity;

			var quatA = stateA.DeltaRotation * rs.FrameA.Rotation;
			var quatB = stateB.DeltaRotation * rs.FrameB.Rotation;
			var relQ = RelativeRotation(quatA, quatB);

			if (!joint.FixedRotation && (r.EnableSpring || r.EnableMotor || r.EnableLimit)) {
				var axis = rs.RotationAxisZ;
				var gA = iA * axis;
				var gB = iB * axis;
				var k = FVector3.Dot(axis, gA + gB);
				var axialCdot = FVector3.Dot(wB - wA, axis);
				var axialImpulse = FP.Zero;

				if (r.EnableSpring) {
					var c = JointMath.UnwindAngle(JointMath.GetTwistAngle(relQ) - r.TargetAngle);
					var bias = (rs.SpringSoftness.BiasRate * c).To64();
					var maxImpulse = JointMath.MaxImpulse(context.H, r.MaxSpringTorque);
					var oldImpulse = r.SpringImpulse;
					var deltaImpulse = RowImpulse(rs.SpringSoftness.MassScale, rs.AxialMass, axialCdot, bias, rs.SpringSoftness.ImpulseScale, oldImpulse);
					var newImpulse = FP.Clamp(oldImpulse + deltaImpulse, -maxImpulse, maxImpulse);
					deltaImpulse = newImpulse - oldImpulse;
					r.SpringImpulse = newImpulse;
					axialCdot += k * deltaImpulse;
					axialImpulse += deltaImpulse;
				}

				if (r.EnableMotor) {
					var cdot = axialCdot - r.MotorSpeed;
					var oldImpulse = r.MotorImpulse;
					var maxImpulse = JointMath.MaxImpulse(context.H, r.MaxMotorTorque);
					var deltaImpulse = FP.Clamp(-rs.AxialMass * cdot, -maxImpulse - oldImpulse, maxImpulse - oldImpulse);
					r.MotorImpulse = oldImpulse + deltaImpulse;
					axialCdot += k * deltaImpulse;
					axialImpulse += deltaImpulse;
				}

				if (r.EnableLimit) {
					var angle = JointMath.GetTwistAngle(relQ);

					// Lower limit
					{
						LimitBias(angle - r.LowerAngle, joint, context, useBias, out var bias, out var massScale, out var impulseScale);
						var oldImpulse = r.LowerImpulse;
						var deltaImpulse = FP.Max(RowImpulse(massScale, rs.AxialMass, axialCdot, bias, impulseScale, oldImpulse), -oldImpulse);
						r.LowerImpulse = oldImpulse + deltaImpulse;
						axialCdot += k * deltaImpulse;
						axialImpulse += deltaImpulse;
					}

					// Upper limit
					{
						LimitBias(r.UpperAngle - angle, joint, context, useBias, out var bias, out var massScale, out var impulseScale);
						// sign flipped on Cdot
						var oldImpulse = r.UpperImpulse;
						var deltaImpulse = FP.Max(RowImpulse(massScale, rs.AxialMass, -axialCdot, bias, impulseScale, oldImpulse), -oldImpulse);
						r.UpperImpulse = oldImpulse + deltaImpulse;
						// sign flipped on applied impulse
						axialImpulse -= deltaImpulse;
					}
				}

				wA -= axialImpulse * gA;
				wB += axialImpulse * gB;
			}

			// Collinearity constraint
			if (!joint.FixedRotation) {
				var biasX = FP.Zero;
				var biasY = FP.Zero;
				var massScale = FP.One;
				var impulseScale = FP.Zero;
				if (useBias) {
					biasX = joint.ConstraintSoftness.BiasRate * relQ.X;
					biasY = joint.ConstraintSoftness.BiasRate * relQ.Y;
					massScale = joint.ConstraintSoftness.MassScale;
					impulseScale = joint.ConstraintSoftness.ImpulseScale;
				}

				var perpAxisX = JointMath.PerpAxis(quatA, relQ, FVector3.Right);
				var perpAxisY = JointMath.PerpAxis(quatA, relQ, FVector3.Up);
				rs.PerpAxisX = perpAxisX;
				rs.PerpAxisY = perpAxisY;

				var invInertiaSum = iA + iB;
				var kxx = JointMath.QuadraticForm(invInertiaSum, perpAxisX);
				var kyy = JointMath.QuadraticForm(invInertiaSum, perpAxisY);
				var kxy = JointMath.BilinearForm(invInertiaSum, perpAxisX, perpAxisY);

				var wRel = wB - wA;
				var cdotX = FVector3.Dot(wRel, perpAxisX);
				var cdotY = FVector3.Dot(wRel, perpAxisY);
				JointMath.Solve2(kxx, kxy, kyy, cdotX + biasX, cdotY + biasY, out var solX, out var solY);
				var deltaX = -massScale * solX - impulseScale * r.PerpImpulseX;
				var deltaY = -massScale * solY - impulseScale * r.PerpImpulseY;
				r.PerpImpulseX += deltaX;
				r.PerpImpulseY += deltaY;

				var angularImpulse = deltaX * perpAxisX + deltaY * perpAxisY;
				wA -= iA * angularImpulse;
				wB += iB * angularImpulse;
			}

			// Solve point-to-point constraint
			SolvePointToPoint(joint, ref r.LinearImpulse, stateA, stateB, rs.FrameA.Position, rs.FrameB.Position, rs.DeltaCenter, useBias, ref vA, ref wA, ref vB, ref wB);

			stateA.LinearVelocity = vA;
			stateA.AngularVelocity = wA;
			stateB.LinearVelocity = vB;
			stateB.AngularVelocity = wB;
		}

		/// <summary>The rigid point-to-point block shared by the revolute and spherical joints.</summary>
		private static void SolvePointToPoint(in JointSim joint, ref FVector3 linearImpulse, in ContactSolverSystem.SolverBodyState stateA, in ContactSolverSystem.SolverBodyState stateB,
			FVector3 frameAPosition, FVector3 frameBPosition, FVector3 deltaCenter, bool useBias,
			ref FVector3 vA, ref FVector3 wA, ref FVector3 vB, ref FVector3 wB) {
			var rA = stateA.DeltaRotation * frameAPosition;
			var rB = stateB.DeltaRotation * frameBPosition;
			var cdot = vB + FVector3.Cross(wB, rB) - vA - FVector3.Cross(wA, rA);

			var bias = FVector3.Zero;
			var massScale = FP.One;
			var impulseScale = FP.Zero;
			if (useBias) {
				var separation = stateB.DeltaPosition - stateA.DeltaPosition + (rB - rA) + deltaCenter;
				bias = joint.ConstraintSoftness.BiasRate * separation;
				massScale = joint.ConstraintSoftness.MassScale;
				impulseScale = joint.ConstraintSoftness.ImpulseScale;
			}

			var solution = JointMath.SolvePointConstraint(joint.InvMassA, joint.InvMassB, joint.InvIA, joint.InvIB, rA, rB, cdot + bias);
			var impulse = -massScale * solution - impulseScale * linearImpulse;
			linearImpulse += impulse;

			vA -= joint.InvMassA * impulse;
			wA -= joint.InvIA * FVector3.Cross(rA, impulse);
			vB += joint.InvMassB * impulse;
			wB += joint.InvIB * FVector3.Cross(rB, impulse);
		}

		// ---------------------------------------------------------------- spherical

		private static void PrepareSpherical(ref JointSim joint, in BodyFrame a, in BodyFrame b, in StepContext context) {
			ref var s = ref joint.Joint.Data.Spherical;
			ref var ss = ref joint.Sim.Spherical;
			ComputeFrames(joint, a, b, out ss.FrameA, out ss.FrameB, out ss.DeltaCenter);
			var invInertiaSum = joint.InvIA + joint.InvIB;

			// Cone axis is the z-axis of body A, twist axis the z-axis of body B.
			var coneAxis = ss.FrameA.Rotation * FVector3.Forward;
			var twistAxis = ss.FrameB.Rotation * FVector3.Forward;

			if (s.EnableConeLimit) {
				// Swing axis may be zero
				var swingAxis = FVector3.NormalizeSafe(FVector3.Cross(coneAxis, twistAxis));
				ss.SwingMass = JointMath.InvertPositive(JointMath.QuadraticForm(invInertiaSum, swingAxis));
				ss.SwingAxis = swingAxis;
			}

			if (s.EnableTwistLimit) {
				var relQ = JointMath.InvMulQuat(ss.FrameA.Rotation, ss.FrameB.Rotation);
				var denominator = relQ.Z * relQ.Z + relQ.W * relQ.W;
				var tanThetaOver2 = denominator > FP.Zero ? FP.Sqrt((relQ.X * relQ.X + relQ.Y * relQ.Y) / denominator) : FP.Zero;
				var swingAxis = FVector3.NormalizeSafe(FVector3.Cross(coneAxis, twistAxis));
				var perpAxis = FVector3.Cross(swingAxis, coneAxis);
				var twistJacobian = coneAxis + tanThetaOver2 * perpAxis;
				ss.TwistMass = JointMath.InvertPositive(JointMath.QuadraticForm(invInertiaSum, twistJacobian));
				ss.TwistJacobian = twistJacobian;
			}

			ss.RotationMass = joint.FixedRotation ? FMatrix3.Zero : JointMath.Invert(invInertiaSum);
			ss.SpringSoftness = Softness.Make(s.Hertz, s.DampingRatio, context.H);

			if (!context.EnableWarmStarting) {
				s.LinearImpulse = FVector3.Zero;
			}
			if (!context.EnableWarmStarting || joint.FixedRotation) {
				s.MotorImpulse = FVector3.Zero;
				s.SpringImpulse = FVector3.Zero;
				s.SwingImpulse = FP.Zero;
				s.LowerTwistImpulse = FP.Zero;
				s.UpperTwistImpulse = FP.Zero;
			}
		}

		private static void WarmStartSpherical(ref JointSim joint, ref ContactSolverSystem.SolverBodyState stateA, ref ContactSolverSystem.SolverBodyState stateB) {
			ref var s = ref joint.Joint.Data.Spherical;
			ref var ss = ref joint.Sim.Spherical;
			var rA = stateA.DeltaRotation * ss.FrameA.Position;
			var rB = stateB.DeltaRotation * ss.FrameB.Position;
			var angularImpulse = s.SpringImpulse + s.MotorImpulse - s.SwingImpulse * ss.SwingAxis
				+ (s.LowerTwistImpulse - s.UpperTwistImpulse) * ss.TwistJacobian;

			stateA.LinearVelocity -= joint.InvMassA * s.LinearImpulse;
			stateA.AngularVelocity -= joint.InvIA * (FVector3.Cross(rA, s.LinearImpulse) + angularImpulse);
			stateB.LinearVelocity += joint.InvMassB * s.LinearImpulse;
			stateB.AngularVelocity += joint.InvIB * (FVector3.Cross(rB, s.LinearImpulse) + angularImpulse);
		}

		private static void SolveSpherical(ref JointSim joint, ref ContactSolverSystem.SolverBodyState stateA, ref ContactSolverSystem.SolverBodyState stateB, in StepContext context, bool useBias) {
			ref var s = ref joint.Joint.Data.Spherical;
			ref var ss = ref joint.Sim.Spherical;
			var iA = joint.InvIA;
			var iB = joint.InvIB;

			var vA = stateA.LinearVelocity;
			var wA = stateA.AngularVelocity;
			var vB = stateB.LinearVelocity;
			var wB = stateB.AngularVelocity;

			var quatA = stateA.DeltaRotation * ss.FrameA.Rotation;
			var quatB = stateB.DeltaRotation * ss.FrameB.Rotation;
			var relQ = JointMath.InvMulQuat(quatA, quatB);

			if (!joint.FixedRotation && (s.EnableSpring || s.EnableMotor || s.EnableTwistLimit || s.EnableConeLimit)) {
				var invInertiaSum = iA + iB;
				var cdot = wB - wA;
				var angularImpulse = FVector3.Zero;

				if (s.EnableSpring) {
					// Rotation constraint error
					var deltaRotation = JointMath.DeltaQuatToRotation(relQ, s.TargetRotation);
					var c = -(quatA * deltaRotation);
					var bias = ss.SpringSoftness.BiasRate * c;
					var impulse = -ss.SpringSoftness.MassScale * (ss.RotationMass * (cdot + bias)) - ss.SpringSoftness.ImpulseScale * s.SpringImpulse;
					s.SpringImpulse += impulse;
					cdot += invInertiaSum * impulse;
					angularImpulse += impulse;
				}

				if (s.EnableMotor) {
					// Motor velocity in joint frame A.
					var motorVelocity = quatA * s.MotorVelocity;
					var lambda = -(ss.RotationMass * (cdot - motorVelocity));
					var newImpulse = JointMath.ClampLength(s.MotorImpulse + lambda, JointMath.MaxImpulse(context.H, s.MaxMotorTorque));
					lambda = newImpulse - s.MotorImpulse;
					s.MotorImpulse = newImpulse;
					cdot += invInertiaSum * lambda;
					angularImpulse += lambda;
				}

				if (s.EnableTwistLimit) {
					var twistAngle = JointMath.GetTwistAngle(relQ);
					var twistJacobian = ss.TwistJacobian;
					var twistResponse = invInertiaSum * twistJacobian;

					// Lower limit
					{
						LimitBias(twistAngle - s.LowerTwistAngle, joint, context, useBias, out var bias, out var massScale, out var impulseScale);
						var oldImpulse = s.LowerTwistImpulse;
						var deltaImpulse = FP.Max(RowImpulse(massScale, ss.TwistMass, FVector3.Dot(cdot, twistJacobian), bias, impulseScale, oldImpulse), -oldImpulse);
						s.LowerTwistImpulse = oldImpulse + deltaImpulse;
						cdot += deltaImpulse * twistResponse;
						angularImpulse += deltaImpulse * twistJacobian;
					}

					// Upper limit
					{
						LimitBias(s.UpperTwistAngle - twistAngle, joint, context, useBias, out var bias, out var massScale, out var impulseScale);
						// sign flipped on Cdot
						var oldImpulse = s.UpperTwistImpulse;
						var deltaImpulse = FP.Max(RowImpulse(massScale, ss.TwistMass, -FVector3.Dot(cdot, twistJacobian), bias, impulseScale, oldImpulse), -oldImpulse);
						s.UpperTwistImpulse = oldImpulse + deltaImpulse;
						// sign flipped on applied impulse
						cdot -= deltaImpulse * twistResponse;
						angularImpulse -= deltaImpulse * twistJacobian;
					}
				}

				if (s.EnableConeLimit) {
					var swingAngle = JointMath.GetSwingAngle(relQ);
					var swingAxis = ss.SwingAxis;
					LimitBias(s.ConeAngle - swingAngle, joint, context, useBias, out var bias, out var massScale, out var impulseScale);
					// sign flipped on Cdot
					var oldImpulse = s.SwingImpulse;
					var deltaImpulse = FP.Max(RowImpulse(massScale, ss.SwingMass, -FVector3.Dot(cdot, swingAxis), bias, impulseScale, oldImpulse), -oldImpulse);
					s.SwingImpulse = oldImpulse + deltaImpulse;
					// sign flipped on applied impulse
					angularImpulse -= deltaImpulse * swingAxis;
				}

				wA -= iA * angularImpulse;
				wB += iB * angularImpulse;
			}

			SolvePointToPoint(joint, ref s.LinearImpulse, stateA, stateB, ss.FrameA.Position, ss.FrameB.Position, ss.DeltaCenter, useBias, ref vA, ref wA, ref vB, ref wB);

			stateA.LinearVelocity = vA;
			stateA.AngularVelocity = wA;
			stateB.LinearVelocity = vB;
			stateB.AngularVelocity = wB;
		}

		// ---------------------------------------------------------------- weld

		private static void PrepareWeld(ref JointSim joint, in BodyFrame a, in BodyFrame b, in StepContext context) {
			ref var w = ref joint.Joint.Data.Weld;
			ref var ws = ref joint.Sim.Weld;
			ComputeFrames(joint, a, b, out ws.FrameA, out ws.FrameB, out ws.DeltaCenter);
			ws.AngularMass = JointMath.Invert(joint.InvIA + joint.InvIB);
			ws.LinearSpring = w.LinearHertz == FP.Zero ? joint.ConstraintSoftness : Softness.Make(w.LinearHertz, w.LinearDampingRatio, context.H);
			ws.AngularSpring = w.AngularHertz == FP.Zero ? joint.ConstraintSoftness : Softness.Make(w.AngularHertz, w.AngularDampingRatio, context.H);

			if (!context.EnableWarmStarting) {
				w.LinearImpulse = FVector3.Zero;
				w.AngularImpulse = FVector3.Zero;
			} else if (joint.FixedRotation) {
				w.AngularImpulse = FVector3.Zero;
			}
		}

		private static void WarmStartWeld(ref JointSim joint, ref ContactSolverSystem.SolverBodyState stateA, ref ContactSolverSystem.SolverBodyState stateB) {
			ref var w = ref joint.Joint.Data.Weld;
			ref var ws = ref joint.Sim.Weld;
			var rA = stateA.DeltaRotation * ws.FrameA.Position;
			var rB = stateB.DeltaRotation * ws.FrameB.Position;

			stateA.LinearVelocity -= joint.InvMassA * w.LinearImpulse;
			stateA.AngularVelocity -= joint.InvIA * (FVector3.Cross(rA, w.LinearImpulse) + w.AngularImpulse);
			stateB.LinearVelocity += joint.InvMassB * w.LinearImpulse;
			stateB.AngularVelocity += joint.InvIB * (FVector3.Cross(rB, w.LinearImpulse) + w.AngularImpulse);
		}

		private static void SolveWeld(ref JointSim joint, ref ContactSolverSystem.SolverBodyState stateA, ref ContactSolverSystem.SolverBodyState stateB, in StepContext context, bool useBias) {
			ref var w = ref joint.Joint.Data.Weld;
			ref var ws = ref joint.Sim.Weld;
			var mA = joint.InvMassA;
			var mB = joint.InvMassB;
			var iA = joint.InvIA;
			var iB = joint.InvIB;

			var vA = stateA.LinearVelocity;
			var wA = stateA.AngularVelocity;
			var vB = stateB.LinearVelocity;
			var wB = stateB.AngularVelocity;

			var quatA = stateA.DeltaRotation * ws.FrameA.Rotation;
			var quatB = stateB.DeltaRotation * ws.FrameB.Rotation;
			var relQ = RelativeRotation(quatA, quatB);

			// angular constraint
			if (!joint.FixedRotation) {
				var bias = FVector3.Zero;
				var massScale = FP.One;
				var impulseScale = FP.Zero;
				if (useBias || w.AngularHertz > FP.Zero) {
					var deltaRotation = JointMath.DeltaQuatToRotation(relQ, FQuaternion.Identity);
					var c = -(quatA * deltaRotation);
					bias = ws.AngularSpring.BiasRate * c;
					massScale = ws.AngularSpring.MassScale;
					impulseScale = ws.AngularSpring.ImpulseScale;
				}

				var cdot = wB - wA;
				var impulse = -massScale * (ws.AngularMass * (cdot + bias)) - impulseScale * w.AngularImpulse;
				w.AngularImpulse += impulse;
				wA -= iA * impulse;
				wB += iB * impulse;
			}

			// linear constraint
			{
				var rA = stateA.DeltaRotation * ws.FrameA.Position;
				var rB = stateB.DeltaRotation * ws.FrameB.Position;
				var cdot = vB + FVector3.Cross(wB, rB) - (vA + FVector3.Cross(wA, rA));

				var bias = FVector3.Zero;
				var massScale = FP.One;
				var impulseScale = FP.Zero;
				if (useBias || w.LinearHertz > FP.Zero) {
					var separation = stateB.DeltaPosition - stateA.DeltaPosition + (rB - rA) + ws.DeltaCenter;
					bias = ws.LinearSpring.BiasRate * separation;
					massScale = ws.LinearSpring.MassScale;
					impulseScale = ws.LinearSpring.ImpulseScale;
				}

				var solution = JointMath.SolvePointConstraint(mA, mB, iA, iB, rA, rB, cdot + bias);
				var impulse = -massScale * solution - impulseScale * w.LinearImpulse;
				w.LinearImpulse += impulse;

				vA -= mA * impulse;
				wA -= iA * FVector3.Cross(rA, impulse);
				vB += mB * impulse;
				wB += iB * FVector3.Cross(rB, impulse);
			}

			stateA.LinearVelocity = vA;
			stateA.AngularVelocity = wA;
			stateB.LinearVelocity = vB;
			stateB.AngularVelocity = wB;
		}
	}
}
