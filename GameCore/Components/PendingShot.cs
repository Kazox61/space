using FFS.Libraries.StaticEcs;
using Fixed64;

namespace Space.GameCore;

/// <summary>A queued projectile release with the direction captured at the attack tick.</summary>
public struct PendingShot : IComponent {
	public FVector3 Aim;
	public bool FirstPerson;
	/// <summary>Released FPS shots remain as rollback-owned cooldown records until this tick.</summary>
	public int CooldownUntil;
	public bool Released;
	public FP TimeRemaining;
	/// <summary>Tick the attack input arrived on; the stable key for the shot's <see cref="FxEvent"/>s.</summary>
	public int AttackTick;
}
