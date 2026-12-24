using FFS.Libraries.StaticEcs;
using Fixed;
using Fixed64;
using Shenanicode.Rollback;

namespace Space.GameCore;

public abstract partial class Core<TWorld> where TWorld : struct, ISessionType, IWorldType {
	/// <summary>
	/// Plans and follows each <see cref="NavAgent"/>'s path and writes its
	/// <see cref="CharacterMoveIntent"/>; <see cref="CharacterMoverSystem"/> then moves it, so collision,
	/// gravity and grounding are exactly the player's.
	///
	/// Each tick the agent is located on the mesh (the nearest mesh point when it stands off it) and
	/// its progress along the corridor is updated. It re-plans when the destination changed, when a
	/// navigation zone changed (<see cref="NavigationRes.ZoneSignature"/>), when it left its corridor,
	/// when a truncated corridor ran out, and every <see cref="NavAgent.RepathIntervalTicks"/>. Otherwise it steers straight at the next funnel
	/// corner, never faster than would carry it past that corner within one tick.
	/// </summary>
	public struct NavAgentSystem : ISystem {
		/// <summary>How far across a closed edge an agent may have drifted and still be steered back.</summary>
		private static readonly FP EdgeTolerance = FP.FromRatio(1, 64);

		/// <summary>Sideways margin of the passability prediction, above the body's substep rounding.</summary>
		private static readonly FP DriftTolerance = FP.FromRatio(1, 1024);

		public void Update() {
			var navigation = Systems.GetResource<NavigationRes>();
			var tick = S.CurrentTick;
			// More than one slot, so FindCorners can drop corners the agent already stands on and the
			// agent steers at the next one instead of stalling on it.
			Span<FVector3> corners = stackalloc FVector3[3];

			foreach (var entity in W.Query<All<NavAgent, Transform, Mover, CharacterMoveIntent>>().Entities()) {
				ref var agent = ref entity.Ref<NavAgent>();
				ref var intent = ref entity.Ref<CharacterMoveIntent>();
				intent = default;

				if (!navigation.HasMesh || !agent.HasDestination) {
					agent.ClearDestination();
					agent.CurrentTriangle = -1;
					continue;
				}

				var feet = Feet(entity.Read<Transform>(), entity.Read<Mover>());

				var onMesh = Locate(navigation.Query!, feet, agent.AreaMask, agent.StartSnapDistance, out var located);
				agent.CurrentTriangle = located;
				if (located < 0) {
					Fail(ref agent, NavPathStatus.StartOffMesh, tick, navigation.ZoneSignature);
					continue;
				}

				if (NeedsPlan(ref agent, located, tick, navigation.ZoneSignature)) {
					Plan(navigation, ref agent, onMesh, located, tick);
				}
				if (agent.Status != NavAgentStatus.Moving) {
					continue;
				}

				var targetXZ = NavGeometry.ToXZ(agent.PathTarget);
				var inLastTriangle = agent.CorridorIndex == agent.CorridorLength - 1;
				if (inLastTriangle && agent.PathStatus == NavPathStatus.Found
					&& FVector2.DistanceSqr(NavGeometry.ToXZ(feet), targetXZ) <= agent.ArrivalRadius * agent.ArrivalRadius) {
					agent.Status = NavAgentStatus.Arrived;
					continue;
				}

				ReadOnlySpan<int> corridor = agent.Corridor;
				var count = navigation.Funnel!.FindCorners(corridor[agent.CorridorIndex..agent.CorridorLength], onMesh, agent.PathTarget, corners);
				if (count == 0) {
					Fail(ref agent, NavPathStatus.NoRoute, tick, navigation.ZoneSignature);
					continue;
				}

				var toCorner = NavGeometry.ToXZ(corners[0]) - NavGeometry.ToXZ(feet);
				var distance = FVector2.Length(toCorner);
				if (distance <= FP.CalculationsEpsilon) {
					continue;
				}
				var speed = FP.Min(agent.Speed, distance * Const.InvDeltaTime);
				intent.Velocity = toCorner / distance * speed;

				// A boundary-following funnel leg can drift into a closed triangle after narrowing, even
				// when its ideal direction is passable. The character's body integrates in solver
				// substeps, so its rounding can differ from this prediction by a hair; an agent that
				// crossed a closed edge by less than EdgeTolerance still counts as on the passable side.
				var nextXZ = PredictedXZ(feet, intent.Velocity);
				var query = navigation.Query!;
				var onPassable = query.IsPassable(located, agent.AreaMask);
				if (!onPassable) {
					query.ProjectToPassable(NavGeometry.ToXZ(feet), feet.Y, EdgeTolerance, agent.AreaMask, out var nearTriangle);
					onPassable = nearTriangle >= 0;
				}
				if (onPassable && !StaysPassable(query, nextXZ, intent.Velocity, feet.Y, agent.AreaMask)) {
					var safeXZ = query.ProjectToPassable(nextXZ, feet.Y, agent.Speed * Const.DeltaTime, agent.AreaMask, out var safeTriangle);
					if (safeTriangle < 0) {
						intent.Velocity = default;
						continue;
					}
					// A small inset prevents the corrected velocity from rounding across the same edge.
					var inward = navigation.Mesh!.Triangles[safeTriangle].CenterXZ - safeXZ;
					var inwardDistance = FVector2.Length(inward);
					if (inwardDistance > FP.CalculationsEpsilon) {
						safeXZ += inward * FP.Min(FP.One, FP.FromRatio(1, 400) / inwardDistance);
					}
					intent.Velocity = (safeXZ - NavGeometry.ToXZ(feet)) * Const.InvDeltaTime;
					if (FVector2.LengthSqr(intent.Velocity) > agent.Speed * agent.Speed) {
						intent.Velocity = FVector2.NormalizeSafe(intent.Velocity) * agent.Speed;
					}
					if (query.FindPassableTriangleForEndpoint(PredictedXZ(feet, intent.Velocity), feet.Y, agent.AreaMask) < 0) {
						intent.Velocity = default;
					}
				}
			}
		}

		/// <summary>
		/// Whether the predicted position, and the positions <see cref="DriftTolerance"/> to either side
		/// of the step, are passable. The sideways checks cover the body's substep rounding, which can
		/// otherwise carry an edge-following step a hair across a closed edge.
		/// </summary>
		private static bool StaysPassable(NavMeshQuery query, FVector2 nextXZ, FVector2 velocity, FP y, int areaMask) {
			if (query.FindPassableTriangleForEndpoint(nextXZ, y, areaMask) < 0) {
				return false;
			}
			var direction = FVector2.NormalizeSafe(velocity);
			var side = new FVector2(-direction.Y, direction.X) * DriftTolerance;
			return query.FindPassableTriangleForEndpoint(nextXZ + side, y, areaMask) >= 0
				&& query.FindPassableTriangleForEndpoint(nextXZ - side, y, areaMask) >= 0;
		}

		private static FVector2 PredictedXZ(FVector3 feet, FVector2 velocity) => NavGeometry.ToXZ(feet) + new FVector2(
			(velocity.X.To32() * Const.DeltaTime.To32()).To64(),
			(velocity.Y.To32() * Const.DeltaTime.To32()).To64());

		/// <summary>Bottom of the character's capsule, the point the agent is located and steered by.</summary>
		internal static FVector3 Feet(in Transform transform, in Mover mover) {
			return new FVector3(transform.Position.X, transform.Position.Y + mover.FootOffset.To64(), transform.Position.Z);
		}

		/// <summary>
		/// The triangle under <paramref name="feet"/>, or the nearest one when the agent stands off the
		/// mesh; returns the matching point on the surface.
		/// </summary>
		internal static FVector3 Locate(NavMeshQuery query, FVector3 feet, int areaMask, FP maxSnapDistance, out int triangle) {
			var xz = NavGeometry.ToXZ(feet);
			triangle = query.FindTriangleForEndpoint(xz, feet.Y, areaMask);
			if (triangle < 0) {
				xz = query.Project(xz, maxSnapDistance, out triangle);
				if (triangle < 0) {
					return feet;
				}
				triangle = query.FindTriangleForEndpoint(xz, feet.Y, areaMask);
				if (triangle < 0) {
					return feet;
				}
			}
			return new FVector3(xz.X, query.SampleHeight(xz, triangle), xz.Y);
		}

		/// <summary>Updates corridor progress and reports whether the agent must re-plan.</summary>
		private static bool NeedsPlan(ref NavAgent agent, int triangle, int tick, ulong zoneSignature) {
			if (agent.Status == NavAgentStatus.Idle || !agent.Destination.Equals(agent.PlannedDestination) || tick >= agent.NextRepathTick
				|| agent.PlannedZoneSignature != zoneSignature) {
				return true;
			}
			if (agent.Status != NavAgentStatus.Moving) {
				return false;
			}

			ReadOnlySpan<int> corridor = agent.Corridor;
			var index = corridor[..agent.CorridorLength].IndexOf(triangle);
			if (index < 0) {
				return true;
			}
			agent.CorridorIndex = index;
			// A truncated corridor is planned again from its end rather than finished.
			return index == agent.CorridorLength - 1 && agent.PathStatus == NavPathStatus.FoundTruncated;
		}

		private static void Plan(NavigationRes navigation, ref NavAgent agent, FVector3 start, int startTriangle, int tick) {
			var query = navigation.Query!;
			var zoneSignature = navigation.ZoneSignature;
			agent.PlannedDestination = agent.Destination;
			agent.PlannedZoneSignature = zoneSignature;
			agent.NextRepathTick = tick + agent.RepathIntervalTicks;

			var destinationXZ = NavGeometry.ToXZ(agent.Destination);
			var endTriangle = query.FindPassableTriangleForEndpoint(destinationXZ, agent.Destination.Y, agent.AreaMask);
			if (endTriangle < 0) {
				destinationXZ = query.ProjectToPassable(destinationXZ, agent.Destination.Y, agent.DestinationSnapDistance, agent.AreaMask, out endTriangle);
				if (endTriangle < 0) {
					Fail(ref agent, NavPathStatus.EndOffMesh, tick, zoneSignature);
					return;
				}
			}
			var end = new FVector3(destinationXZ.X, query.SampleHeight(destinationXZ, endTriangle), destinationXZ.Y);

			Span<int> corridor = agent.Corridor;
			var status = navigation.Pathfinder!.FindPath(start, startTriangle, end, endTriangle, agent.AreaMask, corridor, out var length);
			agent.PathStatus = status;
			if (!status.IsFound()) {
				Fail(ref agent, status, tick, zoneSignature);
				return;
			}

			agent.CorridorIndex = 0;
			agent.CorridorLength = length;
			if (status == NavPathStatus.FoundTruncated) {
				ref readonly var last = ref navigation.Mesh!.Triangles[corridor[length - 1]];
				agent.PathTarget = new FVector3(last.CenterXZ.X, last.CenterY, last.CenterXZ.Y);
			} else {
				agent.PathTarget = end;
			}
			agent.Status = NavAgentStatus.Moving;
		}

		/// <summary>Stands still until the destination or a zone changes, or the repath interval passes.</summary>
		private static void Fail(ref NavAgent agent, NavPathStatus status, int tick, ulong zoneSignature) {
			agent.Status = NavAgentStatus.Failed;
			agent.PathStatus = status;
			agent.PlannedDestination = agent.Destination;
			agent.PlannedZoneSignature = zoneSignature;
			agent.NextRepathTick = tick + agent.RepathIntervalTicks;
			agent.CorridorIndex = 0;
			agent.CorridorLength = 0;
		}
	}
}
