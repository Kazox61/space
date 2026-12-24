using FFS.Libraries.StaticEcs;

namespace Space.GameCore;

/// <summary>Explodes when the entity dies (<see cref="DeadEvent"/>); see <c>Core&lt;TWorld&gt;.ExplosionSystem</c>.</summary>
public struct Explosive : IComponent {
	/// <summary>Stable per-level number keying the explosion effect, assigned in level order by the loader.</summary>
	public ushort Key;

	/// <summary>Set when it explodes, so two deaths reported in one tick explode it once.</summary>
	public bool Detonated;
}
