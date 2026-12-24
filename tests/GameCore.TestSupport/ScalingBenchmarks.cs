using System;
using System.Diagnostics;
using FFS.Libraries.StaticEcs;
using Fixed;
using Fixed32;
using Space.GameCore;
using static Space.GameCore.Core<PhysicsSmokeTest.TestWorld>;

namespace PhysicsSmokeTest;

public static partial class Program {
	private const int ScalingSettleTicks = 120;
	private const int ScalingWarmupTicks = 600;
	private const int ScalingSteadyTicks = 300;
	private const int ScalingBurstTicks = 30;

	/// <summary>
	/// Diagnostic (no budgets): how physics cost grows with contact count and with static
	/// geometry count. The budget load scene has about 90 contacts, which hides super-linear
	/// costs. See docs/physics-performance-plan.md, phase 0.
	/// </summary>
	internal static void BenchPhysicsScaling() {
		Console.WriteLine("--- BenchPhysicsScaling ---");
		Console.WriteLine($"  windows: settle = ticks 0-{ScalingSettleTicks - 1} (all awake), steady = {ScalingSteadyTicks} ticks after {ScalingWarmupTicks} (piles asleep), burst = snapshot load + {ScalingBurstTicks} ticks");
		Console.WriteLine("  scene                   bodies contacts awake | settle ms/tick | steady ms/tick: total  proxy  pairs narrow  prep  solve   ccd  final  other | burst ms | snapshot KB save ms load ms");

		// Contact scaling: piles of four boxes; half the piles start asleep-ready, half are kept awake by patrollers.
		foreach (var boxes in new[] { 64, 256, 1024 }) {
			RunScalingScene($"boxes={boxes}", boxes, staticObstacles: 10, patrollers: 8);
		}

		// Static scaling: few dynamics, many statics, patrollers moving among them.
		foreach (var statics in new[] { 0, 256, 1024 }) {
			RunScalingScene($"statics={statics}", boxes: 64, staticObstacles: statics, patrollers: 16);
		}
	}

	private static void RunScalingScene(string label, int boxes, int staticObstacles, int patrollers) {
		Bootstrap();
		BuildScalingScene(boxes, staticObstacles, patrollers);
		var broadPhase = W.GetResource<BroadPhase>();
		var movers = CreateLoadMovers();

		var tick = 0;
		Span<double> settlePhases = stackalloc double[(int)PhysicsPhase.Count];
		settlePhases.Clear();
		var settle = Stopwatch.StartNew();
		for (; tick < ScalingSettleTicks; tick++) {
			StepLoadMovers(broadPhase, movers, tick);
			Step(1);
			var stats = PhysicsDiagnostics.LastStep;
			for (var phase = 0; phase < settlePhases.Length; phase++) {
				settlePhases[phase] += stats.Milliseconds((PhysicsPhase)phase) / ScalingSettleTicks;
			}
		}
		var settleMs = settle.Elapsed.TotalMilliseconds / ScalingSettleTicks;
		if (Environment.GetEnvironmentVariable("SCALING_SETTLE_PHASES") == "1") {
			var parts = new System.Text.StringBuilder();
			for (var phase = 0; phase < settlePhases.Length; phase++) {
				parts.Append($" {(PhysicsPhase)phase}={settlePhases[phase]:F3}");
			}
			Console.WriteLine($"  {label} settle phases (ms/tick):{parts}");
		}

		for (; tick < ScalingWarmupTicks; tick++) {
			StepLoadMovers(broadPhase, movers, tick);
			Step(1);
		}

		Span<double> phases = stackalloc double[(int)PhysicsPhase.Count];
		phases.Clear();
		long awake = 0;
		long touching = 0;
		var steady = Stopwatch.StartNew();
		for (var i = 0; i < ScalingSteadyTicks; i++, tick++) {
			StepLoadMovers(broadPhase, movers, tick);
			Step(1);
			var stats = PhysicsDiagnostics.LastStep;
			for (var phase = 0; phase < phases.Length; phase++) {
				phases[phase] += stats.Milliseconds((PhysicsPhase)phase);
			}
			awake += stats.AwakeBodies;
			touching += stats.TouchingContacts;
		}
		var steadyMs = steady.Elapsed.TotalMilliseconds / ScalingSteadyTicks;
		var physicsMs = 0.0;
		for (var phase = 0; phase < phases.Length; phase++) {
			phases[phase] /= ScalingSteadyTicks;
			physicsMs += phases[phase];
		}

		var counts = PhysicsDiagnostics.Capture();
		var snapshot = W.Serializer.CreateWorldSnapshot();
		// Save into a reused buffer, as GameWorldRollback does; load with a hard reset, as a rollback does.
		var saveBuffer = FFS.Libraries.StaticPack.BinaryPackWriter.Create(new byte[snapshot.Length * 2]);
		const int snapshotRuns = 50;
		var saveTimer = Stopwatch.StartNew();
		for (var run = 0; run < snapshotRuns; run++) {
			saveBuffer.Position = 0;
			W.Serializer.CreateWorldSnapshot(ref saveBuffer);
		}
		var saveMs = saveTimer.Elapsed.TotalMilliseconds / snapshotRuns;
		var loadTimer = Stopwatch.StartNew();
		for (var run = 0; run < snapshotRuns; run++) {
			W.Serializer.LoadWorldSnapshot(snapshot, hardReset: true);
		}
		var loadMs = loadTimer.Elapsed.TotalMilliseconds / snapshotRuns;
		var moverSnapshot = (FWorldTransform[])movers.Clone();
		var burstMs = double.MaxValue;
		for (var run = 0; run < 3; run++) {
			Array.Copy(moverSnapshot, movers, movers.Length);
			var burst = Stopwatch.StartNew();
			W.Serializer.LoadWorldSnapshot(snapshot, hardReset: true);
			for (var i = 0; i < ScalingBurstTicks; i++) {
				StepLoadMovers(broadPhase, movers, tick + i);
				Step(1);
			}
			burstMs = Math.Min(burstMs, burst.Elapsed.TotalMilliseconds);
		}

		// "other" is the tick minus timed physics phases: character movers, gameplay systems, ECS overhead.
		Console.WriteLine(
			$"  {label,-22} {counts.Bodies,6} {counts.Contacts,8} {awake / ScalingSteadyTicks,5} | {settleMs,14:F3} | "
			+ $"{steadyMs,20:F3} {phases[(int)PhysicsPhase.ProxyUpdate],6:F3} {phases[(int)PhysicsPhase.PairUpdate],6:F3} "
			+ $"{phases[(int)PhysicsPhase.Narrowphase],6:F3} {phases[(int)PhysicsPhase.SolverPrepare],5:F3} {phases[(int)PhysicsPhase.Solve],6:F3} "
			+ $"{phases[(int)PhysicsPhase.Continuous],5:F3} {phases[(int)PhysicsPhase.Finalize],6:F3} {steadyMs - physicsMs,6:F3} | "
			+ $"{burstMs,8:F2} | {snapshot.Length / 1024.0,11:F1} {saveMs,7:F3} {loadMs,7:F3}");
		Shutdown();
	}

	private static void BuildScalingScene(int boxes, int staticObstacles, int patrollers) {
		CreateStaticGround(40);

		// Static obstacles on a grid in the z < -8 half; small enough that patrollers pass between them.
		var staticColumns = Math.Max(1, (int)Math.Ceiling(Math.Sqrt(staticObstacles)));
		for (var i = 0; i < staticObstacles; i++) {
			var x = -36 * 4 + 72 * 4 * (i % staticColumns) / staticColumns;
			var z = -36 * 4 + 28 * 4 * (i / staticColumns) / staticColumns;
			var obstacle = W.NewEntity<Default>();
			BodyOperations.CreateBody(obstacle, BodyType.Static, new FWorldTransform(Pos(x, 4, z, 4), FQuaternion.Identity));
			ShapeFactory.CreateShape(obstacle, Shape.MakeBox(FVector3.Zero, new FVector3(FP.FromRatio(3, 10), FP.FromRatio(3, 10), FP.FromRatio(3, 10))));
		}

		for (var i = 0; i < patrollers; i++) {
			var patroller = W.NewEntity<Default>();
			BodyOperations.CreateBody(patroller, BodyType.Kinematic, new FWorldTransform(Pos(-34 + 68 * i / Math.Max(1, patrollers - 1), 2, -20), FQuaternion.Identity));
			ShapeFactory.CreateShape(patroller, Shape.MakeCapsule(new FVector3(FP.Zero, -FP.Half, FP.Zero), new FVector3(FP.Zero, FP.Half, FP.Zero), FP.Half));
			BodyOperations.SetLinearVelocity(patroller, new FVector3(FP.Zero, FP.Zero, (i % 2 == 0 ? 1 : -1).ToFP()));
		}

		// Piles of four unit boxes, 2.5 units apart, starting at z = -4 so the movers walking along
		// z = 0 push into the first rows and keep part of the scene awake.
		var piles = boxes / 4;
		var pileColumns = Math.Max(1, (int)Math.Ceiling(Math.Sqrt(piles)));
		for (var pile = 0; pile < piles; pile++) {
			var x = -5 * pileColumns + 10 * (pile % pileColumns);
			var z = -16 + 10 * (pile / pileColumns);
			for (var level = 0; level < 4; level++) {
				CreateDynamicBox(Pos(x, 4 * level + 4, z, 4), FP.Half);
			}
		}
	}
}
