using FFS.Libraries.StaticEcs;
using Fixed64;

namespace Space.GameCore;

public struct Player : IEntityType {
	public byte Id() => 1;

	public Guid PlayerGuid;
	public ushort InputChannel;

	public void OnCreate<TWorld>(World<TWorld>.Entity entity) where TWorld : struct, IWorldType {
		// The player is a box3d dynamic character mover: it gets a dynamic body, capsule shapes and
		// mover/pogo joints right here (see Mover, CharacterSpawnHook), and the solver moves it.
		// PlayerIntentSystem turns input into the CharacterMoveIntent the mover executes.
		// Transform.Position is the body origin, Mover.FootOffset above the feet: Y=1.5 stands the
		// player on the ground's top surface (0.5) at the pogo's rest height.
		var transform = new Transform { Position = new FVector3(((int)InputChannel).ToFP() * FP.Three, FP.One + FP.Half, FP.Zero), Rotation = FQuaternion.Identity };

		entity.Set(
			new PlayerInfo { PlayerGuid = PlayerGuid, InputChannel = InputChannel },
			new Health { Value = 10, MaxValue = 10 },
			new ViewId { Value = ViewAsset.Player },
			transform,
			Mover.Standing(filterGroup: Filter.SelfGroup(InputChannel)),
			new CharacterMoveIntent()
		);
		CharacterSpawnHook<TWorld>.Invoke(entity);
	}
}
