using FFS.Libraries.StaticEcs;

namespace Space.GameCore;

/// <summary>
/// A dynamic barrel that explodes at zero health (<see cref="Explosive"/>). Its body and shape come
/// from the level placement, like a <see cref="Crate"/>.
/// </summary>
public struct ExplosiveBarrel : IEntityType {
	public int InitialHealth;
	public ViewAsset View;
	public ushort Key;

	public byte Id() => 8;

	public void OnCreate<TWorld>(World<TWorld>.Entity entity) where TWorld : struct, IWorldType {
		entity.Set(
			new Health { Value = InitialHealth, MaxValue = InitialHealth },
			new Explosive { Key = Key },
			new ViewId { Value = View }
		);
	}
}
