using System;
using System.Collections.Generic;
using FFS.Libraries.StaticEcs;
using Shenanicode.Rollback;
using Space.GameCore;
using static Space.GameCore.Core<PhysicsSmokeTest.TestWorld>;

namespace PhysicsSmokeTest;

/// <summary>How much work <c>Session.FastForwardToTick</c> re-simulates on a client (AutomaticRollbacks).</summary>
public static partial class Program {
	private sealed class TickCounter : IRollbackObserver {
		public readonly List<int> Ticks = new();
		public void OnTickSimulated(int tick) => Ticks.Add(tick);
		public void OnFullSync() { }
	}

	/// <summary>
	/// A client advancing one tick per frame with every prediction right must simulate exactly one
	/// tick per frame. It used to reload the last saved frame and re-simulate up to
	/// saveEachNthTick - 1 ticks every frame, whenever the head tick was not a multiple of it.
	/// </summary>
	private static void CorrectPredictionDoesNotResimulateTest() {
		Console.WriteLine("--- CorrectPredictionDoesNotResimulateTest ---");
		StartFxSession(SimulationType.AutomaticRollbacks);
		var counter = new TickCounter();
		RollbackObserver = counter;

		for (var i = 0; i < 23; i++) {
			Advance(1);
		}
		Check($"23 one-tick advances without a correction simulate 23 ticks (simulated {counter.Ticks.Count})", counter.Ticks.Count == 23);

		// A correction at tick 21 still rolls back to the frame saved at tick 20 and re-simulates to the head.
		counter.Ticks.Clear();
		S.SetApprovedInputAt(21, RemoteChannel, new PlayerInput { MoveX = Fixed64.FP.One });
		Advance(1);
		Check($"a correction at tick 21 re-simulates ticks 20-23 (simulated {string.Join(",", counter.Ticks)})",
			counter.Ticks.Count == 4 && counter.Ticks[0] == 20 && counter.Ticks[^1] == 23);
	}

	/// <summary>
	/// Skipping the no-op reload must not change results: a client advancing one tick at a time,
	/// with a late correction, ends in the same world state as a forward-only run of the same inputs.
	/// </summary>
	private static void IncrementalAdvanceMatchesForwardOnlyTest() {
		Console.WriteLine("--- IncrementalAdvanceMatchesForwardOnlyTest ---");
		var move = new PlayerInput { MoveX = Fixed64.FP.One };

		StartFxSession(SimulationType.AutomaticRollbacks);
		S.SetPredictionInput(LocalChannel, AttackRight);
		for (var i = 0; i < 37; i++) {
			Advance(1);
		}
		S.SetApprovedInputAt(31, RemoteChannel, move);
		for (var i = 0; i < 23; i++) {
			Advance(1);
		}
		var client = GameplayState();
		CleanupResidualState();

		StartFxSession(SimulationType.ForwardOnly);
		S.SetPredictionInput(LocalChannel, AttackRight);
		Advance(31);
		S.SetApprovedInputAt(31, RemoteChannel, move);
		Advance(29);
		var reference = GameplayState();

		Console.WriteLine($"  client:    {client}");
		Console.WriteLine($"  reference: {reference}");
		Check("client world after rollback matches the forward-only world", client == reference);
	}

	/// <summary>
	/// The same equivalence on a navigation level, with agents re-planning every tick: navigation
	/// state that survives a tick must survive a snapshot round trip too.
	/// </summary>
	private static void IncrementalAdvanceMatchesForwardOnlyWithNavigationTest() {
		Console.WriteLine("--- IncrementalAdvanceMatchesForwardOnlyWithNavigationTest ---");
		var level = FindSampleLevel();

		StartNavigationSession(SimulationType.AutomaticRollbacks, level);
		for (var i = 0; i < 97; i++) {
			StepNavigationInputs(remoteOnTime: i < 60);
			Advance(1);
		}
		for (var t = 60; t < 97; t++) {
			S.SetApprovedInputAt(t, RemoteChannel, LateRemoteInput(t));
		}
		for (var i = 0; i < 23; i++) {
			StepNavigationInputs(remoteOnTime: true);
			Advance(1);
		}
		var client = GameplayState() + " " + NavigationState();
		CleanupResidualState();

		StartNavigationSession(SimulationType.ForwardOnly, level);
		for (var i = 0; i < 120; i++) {
			StepNavigationInputs(remoteOnTime: i < 60 || i >= 97);
			if (i >= 60 && i < 97) {
				S.SetApprovedInput(RemoteChannel, LateRemoteInput(S.CurrentTick));
			}
			Advance(1);
		}
		var reference = GameplayState() + " " + NavigationState();

		Console.WriteLine($"  client:    {client}");
		Console.WriteLine($"  reference: {reference}");
		Check("client navigation world after rollback matches the forward-only world", client == reference);
	}

	private static PlayerInput LateRemoteInput(int tick) => new() { MoveX = tick % 40 < 20 ? Fixed64.FP.One : -Fixed64.FP.One };

	private static void StartNavigationSession(SimulationType simulationType, Space.GameCore.LevelData level) {
		S.Create(simulationType, GameSessionSetup.SessionConfig);
		S.Types().Signal<PlayerConnectedSignal>().Signal<PlayerDisconnectedSignal>();
		GameSessionSetup.Register();
		S.Initialize();
		GameWorldSetup.CreateAndInitialize(level);
		_systemsCreated = true;
		W.NewEntity(new Player { PlayerGuid = Guid.NewGuid(), InputChannel = LocalChannel });
		W.NewEntity(new Player { PlayerGuid = Guid.NewGuid(), InputChannel = RemoteChannel });
		SpawnBenchCharacters();
		S.SaveFrame();
	}

	private static void StepNavigationInputs(bool remoteOnTime) {
		var tick = S.CurrentTick;
		S.SetApprovedInput(LocalChannel, new PlayerInput { MoveX = tick / 90 % 2 == 0 ? Fixed64.FP.One : -Fixed64.FP.One });
		if (remoteOnTime) {
			S.SetApprovedInput(RemoteChannel, new PlayerInput { MoveY = tick / 70 % 2 == 0 ? Fixed64.FP.One : -Fixed64.FP.One });
		}
	}

	private static string NavigationState() {
		var agents = new List<string>();
		foreach (var entity in W.Query<All<NavAgent, Transform>>().Entities()) {
			ref readonly var agent = ref entity.Read<NavAgent>();
			var p = entity.Read<Transform>().Position;
			agents.Add($"{p.X.RawValue},{p.Y.RawValue},{p.Z.RawValue}:{agent.Status}:{agent.CurrentTriangle}:{agent.CorridorIndex}/{agent.CorridorLength}:{agent.NextRepathTick}");
		}
		agents.Sort(StringComparer.Ordinal);
		return $"agents={agents.Count} [{string.Join(" ", agents)}]";
	}

	/// <summary>
	/// Deterministic gameplay state, independent of entity ids and of the random player GUIDs that
	/// make raw snapshot bytes differ between sessions: players by input channel, then projectiles
	/// and bodies in sorted order.
	/// </summary>
	private static string GameplayState() {
		var players = new SortedDictionary<ushort, string>();
		foreach (var entity in W.Query<All<PlayerInfo, Mover, Transform>>().Entities()) {
			ref readonly var transform = ref entity.Read<Transform>();
			ref readonly var mover = ref entity.Read<Mover>();
			players[entity.Read<PlayerInfo>().InputChannel] =
				$"{transform.Position.X.RawValue},{transform.Position.Y.RawValue},{transform.Position.Z.RawValue}"
				+ $"/{mover.Velocity.X.RawValue},{mover.Velocity.Y.RawValue},{mover.Velocity.Z.RawValue}";
		}
		var bodies = new List<string>();
		foreach (var entity in W.Query<All<Body>>().Entities()) {
			ref readonly var body = ref entity.Read<Body>();
			var p = body.Transform.Position;
			var v = body.LinearVelocity;
			bodies.Add($"{body.Type}:{p.X.RawValue},{p.Y.RawValue},{p.Z.RawValue}/{v.X.RawValue},{v.Y.RawValue},{v.Z.RawValue}");
		}
		bodies.Sort(StringComparer.Ordinal);
		var shots = W.Query<All<PendingShot>>().EntitiesCount();
		return $"players[{string.Join(" ", players)}] shots={shots} bodies={bodies.Count} hash={StringComparer.Ordinal.GetHashCode(string.Join("|", bodies)):X8}";
	}
}
