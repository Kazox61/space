using FFS.Libraries.StaticEcs;
using Fixed64;

namespace Space.GameCore;

/// <summary>Tuning for explosive barrels (<c>Core&lt;TWorld&gt;.ExplosionSystem</c>).</summary>
public class ExplosiveRes : IResource {
	/// <summary>Full effect within this distance of the barrel's center of mass.</summary>
	public FP Radius = 3.ToFP();

	/// <summary>Beyond <see cref="Radius"/> the effect fades linearly to zero over this distance.</summary>
	public FP Falloff = 2.ToFP();

	/// <summary>Push per unit of a shape's area facing the blast; a unit crate gets about 8 m/s.</summary>
	public FP ImpulsePerArea = 8.ToFP();

	/// <summary>Damage at full effect; players have 10 health. Other barrels in range go off too.</summary>
	public int Damage = 6;
}
