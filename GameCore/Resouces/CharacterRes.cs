using FFS.Libraries.StaticEcs;
using Fixed64;

namespace Space.GameCore;

public class CharacterRes : IResource {
	public FP JumpForce = 10.ToFP();
	public FP Gravity = 24.ToFP();
	public FP MoveSpeed = 7.ToFP();

	/// <summary>Muzzle velocity for <c>Core&lt;TWorld&gt;.ShootSystem</c>'s spawned projectiles.</summary>
	public FP ProjectileSpeed = 12.ToFP();

	/// <summary>Distance from the player's center at which a projectile is spawned.</summary>
	public FP ProjectileSpawnOffset = FP.FromRatio(3, 4);

	/// <summary>Collision radius of a projectile.</summary>
	public FP ProjectileRadius = FP.FromRatio(1, 4);

	/// <summary>Seconds between attack input and projectile release, synchronized to the firing animation.</summary>
	public FP AttackDelay = FP.FromRatio(14, 30);

	/// <summary>Maximum distance a projectile travels before it despawns.</summary>
	public FP ProjectileMaxRange = 12.ToFP();

	/// <summary>Pogo suspension spring frequency (box3d's dynamic mover: 3).</summary>
	public FP PogoHertz = 3.ToFP();

	/// <summary>Pogo suspension spring damping ratio (box3d's dynamic mover: 0.8).</summary>
	public FP PogoDampingRatio = FP.FromRatio(4, 5);

	/// <summary>Pogo push-up force limit, as a multiple of the character's weight (box3d: 100).</summary>
	public FP PogoCompressionScale = 100.ToFP();

	/// <summary>Pogo pull-down force limit, as a multiple of the character's weight (box3d: 100).</summary>
	public FP PogoTensionScale = 100.ToFP();

	/// <summary>
	/// Cast an octagon skirt of extra pogo rays around the capsule when the central ray misses or hits
	/// too-steep ground, so the character can stand on a ledge or thin rail (box3d: on).
	/// </summary>
	public bool EnableSkirtPogo = true;

	/// <summary>Density of the character capsule. Mass only scales the forces below, so any valid density works.</summary>
	public FP Density = FP.One;

	/// <summary>
	/// Mover joint force budget on the ground, per unit of character mass. box3d's 6000 N for its 79 kg
	/// mover; the per-mass form keeps the feel independent of capsule size and density.
	/// </summary>
	public FP MaxGroundAcceleration = 76.ToFP();

	/// <summary>Mover joint force budget in the air, per unit of mass (box3d: 1500 N / 79 kg). Small, so jumps keep their momentum.</summary>
	public FP MaxAirAcceleration = 19.ToFP();

	/// <summary>
	/// Ground force budget per unit of mass for movers with <c>Mover.InstantVelocity</c> (navigation
	/// characters): large, so they start and stop almost within a tick, but finite, so walls and other
	/// bodies still stop them.
	/// </summary>
	public FP MaxInstantAcceleration = 2000.ToFP();

	// Ground and air movement follow box3d's dynamic mover (samples/dynamic_mover.cpp), which uses
	// the Quake model: https://github.com/id-Software/Quake/blob/master/QW/client/pmove.c#L390.
	// They apply to movers without Mover.InstantVelocity, i.e. the player. Gravity above sets the
	// character body's gravity scale relative to the world's.

	/// <summary>Acceleration toward the desired velocity, in desired-speeds per second (box3d: 20).</summary>
	public FP Accelerate = 20.ToFP();

	/// <summary>Ground friction in units of 1/time (box3d: 8).</summary>
	public FP Friction = 8.ToFP();

	/// <summary>Below this speed friction removes a fixed amount instead of a fraction, so stopping ends crisply (box3d: 3).</summary>
	public FP StopSpeed = 3.ToFP();

	/// <summary>Grounded horizontal speeds below this snap to zero (box3d: 0.1).</summary>
	public FP MinSpeed = FP.FromRatio(1, 10);

	/// <summary>Fraction of the ground acceleration available while airborne (box3d: 0.25).</summary>
	public FP AirSteer = FP.FromRatio(1, 4);

	/// <summary>Seconds of standing on too-steep ground until the mover force is gone (box3d: 0.2).</summary>
	public FP SlideDuration = FP.FromRatio(1, 5);

	/// <summary>
	/// Ticks after a jump before landing can end it (box3d's dynamic mover uses 2), giving the jump
	/// time to leave the ground the probe still sees.
	/// </summary>
	public int MinJumpTicks = 2;

	/// <summary>
	/// Minimum upward component (dot with +Y) of a pogo hit normal for the ground to be walkable
	/// (box3d's dynamic mover m_minGroundNormalY = 0.7, about 45 degrees).
	/// </summary>
	public FP MaxSlopeNormalThreshold = FP.FromRatio(7, 10);
}
