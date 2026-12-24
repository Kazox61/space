using FFS.Libraries.StaticEcs;
using Fixed;
using Fixed32;
using Shenanicode.Rollback;

namespace Space.GameCore;

/// <summary>
/// box3d's b3PreSolveFcn: decides whether a touching pair of shapes collides this tick. Called with
/// a world-space contact point and the normal pointing from <paramref name="shapeA"/> to
/// <paramref name="shapeB"/>. Return false to disable the contact for this tick (no impulse, and
/// the pair reports as not touching), e.g. for one-way platforms.
/// </summary>
public delegate bool PreSolveCallback(EntityGID shapeA, EntityGID shapeB, FPos point, FVector3 normal);

public abstract partial class Core<TWorld> where TWorld : struct, ISessionType, IWorldType {
	/// <summary>
	/// Game hooks into the physics step (box3d's world callbacks). These are code, not state: set
	/// them once during setup. They run during rollback resimulation too, so they must be pure
	/// functions of world state and must not modify the world.
	/// </summary>
	public static class PhysicsCallbacks {
		/// <summary>
		/// Runs for contacts where either shape sets <see cref="Shape.EnablePreSolveEvents"/>: after
		/// the narrowphase updates a non-sensor manifold, and for continuous-collision hits.
		/// </summary>
		public static PreSolveCallback? PreSolve;

		internal static bool AllowContact(in Shape shapeA, in Shape shapeB, EntityGID shapeAGid, EntityGID shapeBGid, FPos point, FVector3 normal) =>
			PreSolve is not { } preSolve
			|| !(shapeA.EnablePreSolveEvents || shapeB.EnablePreSolveEvents)
			|| preSolve(shapeAGid, shapeBGid, point, normal);
	}
}
