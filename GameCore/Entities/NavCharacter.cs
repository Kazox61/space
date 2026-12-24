using FFS.Libraries.StaticEcs;

namespace Space.GameCore;

/// <summary>
/// A navigation-controlled character: the player's dynamic mover (<see cref="Mover"/>), steered by a
/// <see cref="NavAgent"/> instead of input. Its <see cref="Transform"/> and <see cref="NavAgent"/> are
/// set by the spawner (see <c>Core&lt;TWorld&gt;.SpawnNavCharacterSystem</c>); its physics is created
/// here and moved to the spawner's <see cref="Transform"/> on its first mover tick.
/// </summary>
public struct NavCharacter : IEntityType {
	public byte Id() => 5;

	public void OnCreate<TWorld>(World<TWorld>.Entity entity) where TWorld : struct, IWorldType {
		entity.Set(
			new ViewId { Value = ViewAsset.NavCharacter },
			// Same standing capsule as the player (see Player.cs), matching NavBakeSettings.Default's agent.
			// The agent steers with exact per-tick velocities; momentum would overshoot them.
			Mover.Standing(instantVelocity: true),
			new CharacterMoveIntent()
		);
		CharacterSpawnHook<TWorld>.Invoke(entity);
	}
}
