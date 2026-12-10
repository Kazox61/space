using Fixed64;
using Shenanicode.Rollback;

namespace Space.GameCore;

public struct PlayerInput : IInput {
	public FP MoveX;
	public FP MoveY;
	public FP AttackX;
	public FP AttackY;
	public bool Jump;
	public bool FirstPerson;
	/// <summary>Absolute look angles in radians; aged inputs preserve orientation without replaying mouse deltas.</summary>
	public FP LookYaw;
	public FP LookPitch;
	public bool Fire;
	/// <summary>A short pending click keeps its original aim without freezing movement's look yaw.</summary>
	public FP ShotYaw;
	public FP ShotPitch;
}
