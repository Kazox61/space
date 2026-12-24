using System.Runtime.InteropServices;
using FFS.Libraries.StaticEcs;
using Fixed32;

namespace Space.GameCore;

/// <summary>Joint kinds ported from box3d (joint.h). Wheel, tire and motion-lock joints are not ported yet.</summary>
public enum JointType : byte {
	Distance,
	Motor,
	Mover,
	Parallel,
	Pogo,
	Prismatic,
	Revolute,
	Spherical,
	Weld,
}

/// <summary>
/// A constraint between two bodies, ported from box3d's b3Joint/b3JointSim. Each joint lives on its own
/// entity (like <see cref="Contact"/>), so rollback and full synchronization restore it, warm-start
/// impulses included, with the rest of the component data. Create joints through
/// <c>Core&lt;TWorld&gt;.JointOperations</c>; it keeps contacts, sleep and validation consistent.
/// <para>
/// A body GID whose <see cref="EntityGID.Raw"/> is zero stands for the static world frame (an implicit
/// static body at the origin), so a joint can anchor a body to the world without a dedicated ground body.
/// Any other body GID that no longer resolves makes the joint inert; <c>PhysicsBodyLifecycle</c>
/// destroys a body's joints with it.
/// </para>
/// <para>
/// Type-specific parameters and impulses live in <see cref="Data"/>, an explicit-layout union matching
/// box3d's b3JointSim union. Only the member named by <see cref="Type"/> is meaningful.
/// </para>
/// </summary>
public struct Joint : IComponent, IComponentConfig<Joint> {
	public JointType Type { get; internal set; }

	public EntityGID BodyA { get; internal set; }
	public EntityGID BodyB { get; internal set; }

	/// <summary>Joint frame on body A, relative to the body origin.</summary>
	public FTransform LocalFrameA;

	/// <summary>Joint frame on body B, relative to the body origin.</summary>
	public FTransform LocalFrameB;

	/// <summary>Stiffness of the rigid parts of the joint, in hertz (box3d default 60). Clamped to a quarter of the substep rate.</summary>
	public FP ConstraintHertz;

	/// <summary>Damping ratio of the rigid parts of the joint (box3d default 2).</summary>
	public FP ConstraintDampingRatio;

	/// <summary>A <see cref="JointEvent"/> is sent when the constraint force reaches this. <see cref="FP.MaxValue"/> disables it.</summary>
	public FP ForceThreshold;

	/// <summary>A <see cref="JointEvent"/> is sent when the constraint torque reaches this. <see cref="FP.MaxValue"/> disables it.</summary>
	public FP TorqueThreshold;

	/// <summary>Whether the two connected bodies still collide with each other.</summary>
	public bool CollideConnected { get; internal set; }

	public JointData Data;

	public static FTransform IdentityFrame => new(FVector3.Zero, FQuaternion.Identity);

	public ComponentTypeConfig<Joint> Config() => new(
		defaultValue: new Joint {
			LocalFrameA = IdentityFrame,
			LocalFrameB = IdentityFrame,
			ConstraintHertz = 60.ToFP(),
			ConstraintDampingRatio = 2.ToFP(),
			ForceThreshold = FP.MaxValue,
			TorqueThreshold = FP.MaxValue,
		}
	);
}

/// <summary>Per-type joint state. Explicit layout: every member starts at offset zero, like box3d's union.</summary>
[StructLayout(LayoutKind.Explicit)]
public struct JointData {
	[FieldOffset(0)] public DistanceJoint Distance;
	[FieldOffset(0)] public MotorJoint Motor;
	[FieldOffset(0)] public MoverJoint Mover;
	[FieldOffset(0)] public ParallelJoint Parallel;
	[FieldOffset(0)] public PogoJoint Pogo;
	[FieldOffset(0)] public PrismaticJoint Prismatic;
	[FieldOffset(0)] public RevoluteJoint Revolute;
	[FieldOffset(0)] public SphericalJoint Spherical;
	[FieldOffset(0)] public WeldJoint Weld;
}

/// <summary>Sent once per tick for a joint whose force or torque reached its threshold (box3d's b3JointEvent).</summary>
public struct JointEvent : IEvent {
	public EntityGID Joint;
}

/// <summary>Keeps the distance between two anchor points, optionally as a spring with limits and a motor (box3d's b3DistanceJoint).</summary>
public struct DistanceJoint {
	public FP Length;
	public FP Hertz;
	public FP DampingRatio;
	public FP LowerSpringForce;
	public FP UpperSpringForce;
	public FP MinLength;
	public FP MaxLength;
	public FP MaxMotorForce;
	public FP MotorSpeed;
	public bool EnableSpring;
	public bool EnableLimit;
	public bool EnableMotor;

	public FP Impulse;
	public FP LowerImpulse;
	public FP UpperImpulse;
	public FP MotorImpulse;
}

/// <summary>Drives the relative velocity and/or relative pose of two bodies with force limits (box3d's b3MotorJoint).</summary>
public struct MotorJoint {
	public FVector3 LinearVelocity;
	public FVector3 AngularVelocity;
	public FP MaxVelocityForce;
	public FP MaxVelocityTorque;
	public FP LinearHertz;
	public FP LinearDampingRatio;
	public FP MaxSpringForce;
	public FP AngularHertz;
	public FP AngularDampingRatio;
	public FP MaxSpringTorque;

	public FVector3 LinearVelocityImpulse;
	public FVector3 AngularVelocityImpulse;
	public FVector3 LinearSpringImpulse;
	public FVector3 AngularSpringImpulse;
}

/// <summary>
/// Drives body B's velocity relative to body A in the x/z plane of B's joint frame, with a force budget
/// (box3d's b3MoverJoint). The dynamic character mover's horizontal drive.
/// </summary>
public struct MoverJoint {
	public FVector3 LinearVelocity;
	public FP MaxForce;

	public FP ImpulseX;
	public FP ImpulseZ;
}

/// <summary>Keeps the z-axes of the two joint frames parallel with a spring (box3d's b3ParallelJoint).</summary>
public struct ParallelJoint {
	public FP Hertz;
	public FP DampingRatio;
	public FP MaxTorque;

	public FP PerpImpulseX;
	public FP PerpImpulseY;
}

/// <summary>
/// A one-sided spring along <see cref="Normal"/> that holds body B's anchor at <see cref="RestLength"/>
/// above body A's anchor along B's joint-frame y-axis (box3d's b3PogoJoint). The dynamic character
/// mover's suspension.
/// </summary>
public struct PogoJoint {
	public FVector3 Normal;
	public FP RestLength;
	public FP Hertz;
	public FP DampingRatio;
	public FP MaxTensionForce;
	public FP MaxCompressionForce;

	public FP Impulse;

	/// <summary>Spring-damper velocity state, carried across steps.</summary>
	public FP Velocity;
}

/// <summary>Allows translation along the x-axis of frame A only, with spring, motor and limits (box3d's b3PrismaticJoint).</summary>
public struct PrismaticJoint {
	public FP Hertz;
	public FP DampingRatio;
	public FP MaxMotorForce;
	public FP MotorSpeed;
	public FP TargetTranslation;
	public FP LowerTranslation;
	public FP UpperTranslation;
	public bool EnableSpring;
	public bool EnableLimit;
	public bool EnableMotor;

	public FP PerpImpulseY;
	public FP PerpImpulseZ;
	public FVector3 AngularImpulse;
	public FP SpringImpulse;
	public FP MotorImpulse;
	public FP LowerImpulse;
	public FP UpperImpulse;
}

/// <summary>A hinge about the z-axis of frame A, with spring, motor and limits (box3d's b3RevoluteJoint).</summary>
public struct RevoluteJoint {
	public FP Hertz;
	public FP DampingRatio;
	public FP MaxSpringTorque;
	public FP MaxMotorTorque;
	public FP MotorSpeed;
	public FP TargetAngle;
	public FP LowerAngle;
	public FP UpperAngle;
	public bool EnableSpring;
	public bool EnableMotor;
	public bool EnableLimit;

	public FVector3 LinearImpulse;
	public FP PerpImpulseX;
	public FP PerpImpulseY;
	public FP SpringImpulse;
	public FP MotorImpulse;
	public FP LowerImpulse;
	public FP UpperImpulse;
}

/// <summary>A ball-and-socket joint with cone and twist limits, a rotation spring and a motor (box3d's b3SphericalJoint).</summary>
public struct SphericalJoint {
	public FP Hertz;
	public FP DampingRatio;
	public FP MaxMotorTorque;
	public FVector3 MotorVelocity;
	public FP LowerTwistAngle;
	public FP UpperTwistAngle;
	public FP ConeAngle;
	public FQuaternion TargetRotation;
	public bool EnableSpring;
	public bool EnableMotor;
	public bool EnableConeLimit;
	public bool EnableTwistLimit;

	public FVector3 LinearImpulse;
	public FVector3 SpringImpulse;
	public FVector3 MotorImpulse;
	public FP LowerTwistImpulse;
	public FP UpperTwistImpulse;
	public FP SwingImpulse;
}

/// <summary>Glues two bodies together, optionally softened by linear and angular springs (box3d's b3WeldJoint).</summary>
public struct WeldJoint {
	public FP LinearHertz;
	public FP LinearDampingRatio;
	public FP AngularHertz;
	public FP AngularDampingRatio;

	public FVector3 LinearImpulse;
	public FVector3 AngularImpulse;
}

/// <summary>
/// Tick-local solver state for one joint (box3d's b3JointSim minus what persists): body indices,
/// masses, world frames, effective masses and softness. Recomputed by prepare every step, so it is
/// never serialized; only <see cref="Joint"/> (settings and warm-start impulses) is.
/// </summary>
internal struct JointSim {
	public Joint Joint;
	public int IndexA;
	public int IndexB;
	public FP InvMassA;
	public FP InvMassB;
	public FMatrix3 InvIA;
	public FMatrix3 InvIB;
	public Softness ConstraintSoftness;
	public bool FixedRotation;
	public JointSimData Sim;
}

[StructLayout(LayoutKind.Explicit)]
internal struct JointSimData {
	[FieldOffset(0)] public DistanceJointSim Distance;
	[FieldOffset(0)] public MotorJointSim Motor;
	[FieldOffset(0)] public MoverJointSim Mover;
	[FieldOffset(0)] public ParallelJointSim Parallel;
	[FieldOffset(0)] public PogoJointSim Pogo;
	[FieldOffset(0)] public PrismaticJointSim Prismatic;
	[FieldOffset(0)] public RevoluteJointSim Revolute;
	[FieldOffset(0)] public SphericalJointSim Spherical;
	[FieldOffset(0)] public WeldJointSim Weld;
}

internal struct DistanceJointSim {
	public FVector3 AnchorA;
	public FVector3 AnchorB;
	public FVector3 DeltaCenter;
	public Softness DistanceSoftness;
	public FP AxialMass;
}

internal struct MotorJointSim {
	public Softness LinearSpring;
	public Softness AngularSpring;
	public FTransform FrameA;
	public FTransform FrameB;
	public FVector3 DeltaCenter;
	public FMatrix3 AngularMass;
}

internal struct MoverJointSim {
	public FVector3 AxisX;
	public FVector3 AxisZ;
	public FP LinearMass;
}

internal struct ParallelJointSim {
	public FVector3 PerpAxisX;
	public FVector3 PerpAxisY;
	public FQuaternion QuatA;
	public FQuaternion QuatB;
	public Softness Softness;
}

internal struct PogoJointSim {
	public FTransform FrameA;
	public FTransform FrameB;
	public FVector3 DeltaCenter;
	public FP LinearMass;
}

internal struct PrismaticJointSim {
	public FTransform FrameA;
	public FTransform FrameB;
	public FVector3 JointAxis;
	public FVector3 PerpAxisY;
	public FVector3 PerpAxisZ;
	public FVector3 DeltaCenter;
	public FMatrix3 RotationMass;
	public Softness SpringSoftness;
}

internal struct RevoluteJointSim {
	public FTransform FrameA;
	public FTransform FrameB;
	public FVector3 RotationAxisZ;
	public FVector3 PerpAxisX;
	public FVector3 PerpAxisY;
	public FVector3 DeltaCenter;
	public FP AxialMass;
	public Softness SpringSoftness;
}

internal struct SphericalJointSim {
	public FTransform FrameA;
	public FTransform FrameB;
	public FVector3 DeltaCenter;
	public FVector3 SwingAxis;
	public FVector3 TwistJacobian;
	public FMatrix3 RotationMass;
	public FP SwingMass;
	public FP TwistMass;
	public Softness SpringSoftness;
}

internal struct WeldJointSim {
	public Softness LinearSpring;
	public Softness AngularSpring;
	public FTransform FrameA;
	public FTransform FrameB;
	public FVector3 DeltaCenter;
	public FMatrix3 AngularMass;
}
