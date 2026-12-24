using FFS.Libraries.StaticEcs;
using Fixed32;

namespace Space.GameCore;

/// <summary>
/// Settings shared by every joint (box3d's b3JointDef). <see cref="BodyA"/>/<see cref="BodyB"/> are body
/// entity GIDs; <c>default(EntityGID)</c> anchors that side to the static world frame.
/// </summary>
public struct JointDef {
	public EntityGID BodyA;
	public EntityGID BodyB;

	/// <summary>Joint frame on body A, relative to the body origin.</summary>
	public FTransform LocalFrameA;

	/// <summary>Joint frame on body B, relative to the body origin.</summary>
	public FTransform LocalFrameB;

	public FP ConstraintHertz;
	public FP ConstraintDampingRatio;
	public FP ForceThreshold;
	public FP TorqueThreshold;

	/// <summary>Whether the connected bodies still collide with each other.</summary>
	public bool CollideConnected;

	public static JointDef Default => new() {
		LocalFrameA = Joint.IdentityFrame,
		LocalFrameB = Joint.IdentityFrame,
		ConstraintHertz = 60.ToFP(),
		ConstraintDampingRatio = 2.ToFP(),
		ForceThreshold = FP.MaxValue,
		TorqueThreshold = FP.MaxValue,
	};
}

/// <summary>box3d's b3DistanceJointDef.</summary>
public struct DistanceJointDef {
	public JointDef Base;
	public FP Length;
	public bool EnableSpring;
	public FP LowerSpringForce;
	public FP UpperSpringForce;
	public FP Hertz;
	public FP DampingRatio;
	public bool EnableLimit;
	public FP MinLength;
	public FP MaxLength;
	public bool EnableMotor;
	public FP MaxMotorForce;
	public FP MotorSpeed;

	public static DistanceJointDef Default => new() {
		Base = JointDef.Default,
		Length = FP.One,
		LowerSpringForce = FP.MinValue,
		UpperSpringForce = FP.MaxValue,
		MaxLength = FP.MaxValue,
	};
}

/// <summary>box3d's b3MotorJointDef.</summary>
public struct MotorJointDef {
	public JointDef Base;
	public FVector3 LinearVelocity;
	public FP MaxVelocityForce;
	public FVector3 AngularVelocity;
	public FP MaxVelocityTorque;
	public FP LinearHertz;
	public FP LinearDampingRatio;
	public FP MaxSpringForce;
	public FP AngularHertz;
	public FP AngularDampingRatio;
	public FP MaxSpringTorque;

	public static MotorJointDef Default => new() { Base = JointDef.Default };
}

/// <summary>box3d's b3MoverJointDef.</summary>
public struct MoverJointDef {
	public JointDef Base;
	public FVector3 LinearVelocity;
	public FP MaxForce;

	public static MoverJointDef Default => new() { Base = JointDef.Default };
}

/// <summary>box3d's b3ParallelJointDef.</summary>
public struct ParallelJointDef {
	public JointDef Base;
	public FP Hertz;
	public FP DampingRatio;
	public FP MaxTorque;

	public static ParallelJointDef Default => new() {
		Base = JointDef.Default,
		Hertz = FP.One,
		DampingRatio = FP.One,
		MaxTorque = FP.MaxValue,
	};
}

/// <summary>box3d's b3PogoJointDef.</summary>
public struct PogoJointDef {
	public JointDef Base;
	public FVector3 Normal;
	public FP RestLength;
	public FP Hertz;
	public FP DampingRatio;
	public FP MaxTensionForce;
	public FP MaxCompressionForce;

	/// <summary>Initial impulse, for carrying warm starting over from a replaced pogo joint.</summary>
	public FP Impulse;

	/// <summary>Initial spring velocity, for carrying it over from a replaced pogo joint.</summary>
	public FP Velocity;

	public static PogoJointDef Default => new() {
		Base = JointDef.Default,
		Normal = FVector3.Up,
	};
}

/// <summary>box3d's b3PrismaticJointDef.</summary>
public struct PrismaticJointDef {
	public JointDef Base;
	public bool EnableSpring;
	public FP Hertz;
	public FP DampingRatio;
	public FP TargetTranslation;
	public bool EnableLimit;
	public FP LowerTranslation;
	public FP UpperTranslation;
	public bool EnableMotor;
	public FP MaxMotorForce;
	public FP MotorSpeed;

	public static PrismaticJointDef Default => new() { Base = JointDef.Default };
}

/// <summary>box3d's b3RevoluteJointDef.</summary>
public struct RevoluteJointDef {
	public JointDef Base;
	public FP TargetAngle;
	public bool EnableSpring;
	public FP Hertz;
	public FP DampingRatio;
	public FP MaxSpringTorque;
	public bool EnableLimit;
	public FP LowerAngle;
	public FP UpperAngle;
	public bool EnableMotor;
	public FP MaxMotorTorque;
	public FP MotorSpeed;

	public static RevoluteJointDef Default => new() {
		Base = JointDef.Default,
		MaxSpringTorque = FP.MaxValue,
	};
}

/// <summary>box3d's b3SphericalJointDef.</summary>
public struct SphericalJointDef {
	public JointDef Base;
	public bool EnableSpring;
	public FP Hertz;
	public FP DampingRatio;
	public FQuaternion TargetRotation;
	public bool EnableConeLimit;
	public FP ConeAngle;
	public bool EnableTwistLimit;
	public FP LowerTwistAngle;
	public FP UpperTwistAngle;
	public bool EnableMotor;
	public FP MaxMotorTorque;
	public FVector3 MotorVelocity;

	public static SphericalJointDef Default => new() {
		Base = JointDef.Default,
		TargetRotation = FQuaternion.Identity,
	};
}

/// <summary>box3d's b3WeldJointDef. Zero hertz makes that part rigid.</summary>
public struct WeldJointDef {
	public JointDef Base;
	public FP LinearHertz;
	public FP LinearDampingRatio;
	public FP AngularHertz;
	public FP AngularDampingRatio;

	public static WeldJointDef Default => new() { Base = JointDef.Default };
}
