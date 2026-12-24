using FFS.Libraries.StaticEcs;
using Fixed;
using Fixed32;

namespace Space.GameCore;

/// <summary>
/// A box3d dynamic character mover (samples/dynamic_mover.cpp), vendored for this game. The character
/// is a dynamic <see cref="Body"/> with locked rotation and a capsule <see cref="Shape"/>, so it collides
/// with and pushes everything like any other body. A <see cref="MoverJoint"/> drives its horizontal
/// velocity within a force budget, and a <see cref="PogoJoint"/> holds the capsule
/// <see cref="PogoRestLength"/> above the ground so it can climb steps without touching them.
/// <c>CharacterMoverSystem</c> creates the body, shapes and joints on the first tick and updates the
/// joint targets every tick; the solver then moves the body and <c>BodyTransformSyncSystem</c> writes
/// <see cref="Transform"/>, whose position is the body origin (the capsule's reference point).
/// <para>
/// Movement follows box3d's Quake ground and air model: <see cref="OnGround"/> controls friction, the
/// mover force and the pogo step-down reach; <see cref="Walkable"/> controls air steer; <see cref="Jumping"/>
/// keeps the pogo from pulling the character back down.
/// </para>
/// </summary>
public struct Mover : IComponent, IComponentConfig<Mover> {
	// Raw layout changed with the dynamic mover; old snapshots must not be read as this layout.
	public ComponentTypeConfig<Mover> Config() => new(version: 1);

	/// <summary>Local center of the capsule's lower hemisphere, relative to the body origin. The pogo hangs from here.</summary>
	public FVector3 CapsuleCenter1;

	/// <summary>Local center of the capsule's upper hemisphere, relative to the body origin.</summary>
	public FVector3 CapsuleCenter2;

	public FP CapsuleRadius;

	/// <summary>
	/// Length of the pogo below <see cref="CapsuleCenter1"/> at rest. The capsule floats
	/// <c>PogoRestLength - CapsuleRadius</c> above the ground, which is also the step height it climbs.
	/// </summary>
	public FP PogoRestLength;

	/// <summary>
	/// <see cref="Filter.GroupIndex"/> for the mover's shapes and queries. A player uses
	/// <see cref="Filter.SelfGroup"/> so it never collides with its own projectiles; 0 has no effect.
	/// </summary>
	public int FilterGroup;

	/// <summary>
	/// Follow <see cref="CharacterMoveIntent.Velocity"/> exactly instead of accelerating toward it
	/// with friction and air steer. Navigation characters use this: their agent computes exact
	/// per-tick velocities (e.g. stopping right at a navmesh edge) that momentum would overshoot.
	/// </summary>
	public bool InstantVelocity;

	/// <summary>
	/// Target velocity relative to the supporting body (box3d's m_velocity): the body's velocity at the
	/// start of the tick after ground friction and input acceleration. The mover joint drives the
	/// horizontal part; the vertical part is the body's own and only reported.
	/// </summary>
	public FVector3 Velocity;

	/// <summary>Standing on walkable ground and not jumping. Drives jump eligibility and animation.</summary>
	public bool Grounded;

	/// <summary>The pogo found ground within reach and the mover is not jumping (box3d's m_onGround).</summary>
	public bool OnGround;

	/// <summary>The ground below is flat enough to walk on (box3d's m_walkable).</summary>
	public bool Walkable;

	/// <summary>
	/// Set by a jump or launch, cleared on landing (box3d's m_jumping). While set the mover is never on
	/// the ground and the pogo can't pull it down.
	/// </summary>
	public bool Jumping;

	/// <summary>Ticks since <see cref="Jumping"/> was set; landing can end the jump only after <c>CharacterRes.MinJumpTicks</c>.</summary>
	public int JumpTicks;

	/// <summary>
	/// Seconds spent on too-steep ground, up to <c>CharacterRes.SlideDuration</c>; the mover force fades
	/// out as it grows and returns as it decays on walkable ground or in the air.
	/// </summary>
	public FP TimeSliding;

	/// <summary>Length of the pogo this tick: distance from <see cref="CapsuleCenter1"/> down to the ground hit.</summary>
	public FP PogoLength;

	/// <summary>Ground hit of this tick's pogo probe.</summary>
	public bool GroundHit;
	public FPos GroundPoint;
	public FVector3 GroundNormal;
	public EntityGID GroundShape;
	public EntityGID GroundBody;

	/// <summary>Body the pogo joint is attached to (box3d's m_surfaceBodyId); default when airborne.</summary>
	public EntityGID SurfaceBody;

	/// <summary>The mover's joints: the horizontal drive and the suspension (default when absent).</summary>
	public EntityGID MoverJoint;
	public EntityGID PogoJoint;

	/// <summary>
	/// Velocity of the ground under the character: the supporting body's point velocity plus its surface
	/// material's tangent velocity (conveyors). Zero in the air.
	/// </summary>
	public FVector3 SupportVelocity;

	/// <summary>Height of the feet (the pogo's rest point) below the body origin.</summary>
	public readonly FP FootOffset => CapsuleCenter1.Y - PogoRestLength;

	/// <summary>
	/// The standing character capsule shared by players and navigation characters. The body origin is
	/// exactly 1.0 above the feet (binary fractions, so the offset has no Q16.16 rounding), so placing
	/// it there stands the character on the ground. The capsule spans 0.375 to 2.0 above the feet,
	/// leaving 0.375 for climbing steps, and its 0.5 radius matches the navigation bake's agent radius.
	/// </summary>
	public static Mover Standing(int filterGroup = 0, bool instantVelocity = false) => new() {
		CapsuleCenter1 = new FVector3(FP.Zero, -FP.FromRatio(1, 8), FP.Zero),
		CapsuleCenter2 = new FVector3(FP.Zero, FP.Half, FP.Zero),
		CapsuleRadius = FP.Half,
		PogoRestLength = FP.FromRatio(7, 8),
		FilterGroup = filterGroup,
		InstantVelocity = instantVelocity,
	};
}
