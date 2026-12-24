using FFS.Libraries.StaticEcs;

namespace Space.GameCore;

/// <summary>
/// Lets world-generic entity types (<see cref="Player"/>, <see cref="NavCharacter"/>) build their
/// character physics the moment they are created. Their <c>OnCreate</c> only knows
/// <c>World&lt;TWorld&gt;</c>, not the game's <c>Core&lt;TWorld&gt;</c>, so <c>SimulationSetup</c>
/// registers the builder per world.
/// <para>
/// Creating the body, shapes and joints together with the character (rather than on its first
/// simulated tick) keeps those entities out of predicted ticks. StaticEcs snapshots only restore entity
/// versions of storage segments in use when the snapshot was taken, so an entity first created in a
/// fresh segment during a tick that is later rolled back comes back with a different version, and
/// every GID stored to it would differ from an uninterrupted run.
/// </para>
/// </summary>
public static class CharacterSpawnHook<TWorld> where TWorld : struct, IWorldType {
	internal static System.Action<World<TWorld>.Entity>? CreatePhysics;

	internal static void Invoke(World<TWorld>.Entity entity) => CreatePhysics?.Invoke(entity);
}
