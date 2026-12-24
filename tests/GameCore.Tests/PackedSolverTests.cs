using FFS.Libraries.StaticEcs;
using NUnit.Framework;
using Shenanicode.Rollback;
using C = Space.GameCore.Core<Space.GameCore.Tests.PackedSolverWorld>;
using F = Fixed64;

namespace Space.GameCore.Tests;

public struct PackedSolverWorld : IWorldType, ISessionType;
public struct PackedSolverRestoreWorld : IWorldType, ISessionType;

[TestFixture, NonParallelizable]
public sealed class PackedSolverTests {
	// Recorded from the committed pre-D ECS solver (665585a), before changing production code.
	// Rebased once for Contact v2 (cached BodyA/BodyB GIDs), which changes snapshot bytes only:
	// a hash of bodies, transforms, contact manifolds/impulses and broad-phase state that excludes
	// the new fields matched the previous code on all 480 ticks, and the old code reproduced the
	// original recording exactly in the same harness. Rebased again when Mover gained the jump,
	// slide and InstantVelocity state (and CharacterRes the movement tuning): with InstantVelocity the player's route, every body,
	// transform, contact and the broad phase matched the previous code on all 480 ticks.
	// Rebased once more when the Explosive component and ExplosiveBarrel entity type were registered:
	// the lab has no barrels, and bodies, transforms, health, contacts and movers matched on all 480 ticks.
	// Rebased for box3d joints and the dynamic character mover. Unlike the rebases above this is not an
	// equivalence check: characters became dynamic bodies driven by mover and pogo joints, so their
	// bodies, shapes, joints and contacts are new simulation state. The hashes are a fresh baseline.
	// Rebased when the friction effective mass moved to Fixed64 (it wrapped for light bodies). Not an
	// equivalence check: tangent masses round differently, so trajectories diverge. With only that
	// calculation reverted, the same code reproduced the previous recording on all 480 ticks.
	// Rebased for Body v1 (HadTimeOfImpact) and for contacts that count as touching while the solver
	// pushes on them. Final positions of all 125 moving bodies matched the previous code exactly.
	// Rebased for the box edge contact fix (Hull.Edges winding, axis direction), a behaviour change: the
	// first 96 ticks are unchanged, then tumbling boxes find edge contacts they used to miss.
	private const string PreDHashes =
		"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";

	[TearDown]
	public void TearDown() {
		NavTestSession.DestroyIfCreated<PackedSolverWorld>();
		NavTestSession.DestroyIfCreated<PackedSolverRestoreWorld>();
	}

	[Test]
	public void CachedDeltaRotationMatchesQuaternionOperatorRawResults() {
		var random = new Random(734209);
		for (var i = 0; i < 4096; i++) {
			Fixed32.FP Next(int bound) => Fixed32.FP.FromRaw(random.Next(-bound, bound + 1));
			// Include non-unit and negative-W values: caching must not normalize or alter
			// coefficients, even for static participants whose actual deltas are gathered.
			var q = new Fixed32.FQuaternion(Next(65536), Next(65536), Next(65536), Next(65536));
			var v = new Fixed32.FVector3(Next(64 * 65536), Next(64 * 65536), Next(64 * 65536));
			var expected = q * v;
			var actual = C.ContactSolverSystem.MakeDeltaRotationMatrix(q) * v;
			Assert.That(actual.Equals(expected), Is.True, $"rotation raw result {i}");
		}
	}

	[Test]
	public void SolverMatrixProductMatchesRawLibraryResults() {
		var random = new Random(916721);
		int[] edges = [int.MinValue, int.MaxValue, -65537, -65536, -65535, -1, 0, 1, 65535, 65536, 65537];
		for (var i = 0; i < 8192; i++) {
			Fixed32.FP Next() => Fixed32.FP.FromRaw(i < 512
				? edges[random.Next(edges.Length)] : (int)random.NextInt64(int.MinValue, (long)int.MaxValue + 1));
			Fixed32.FVector3 Vector() => new(Next(), Next(), Next());
			var matrix = new Fixed32.FMatrix3(Vector(), Vector(), Vector());
			var vector = Vector();
			var expected = matrix * vector;
			var actual = C.ContactSolverSystem.MultiplySolverMatrix(matrix, vector);
			Assert.That(actual.Equals(expected), Is.True, $"matrix raw result {i}");
		}
	}

	[Test]
	public void SolverCrossProductMatchesRawLibraryResults() {
		var random = new Random(294617);
		int[] edges = [int.MinValue, int.MaxValue, -65537, -65536, -65535, -1, 0, 1, 65535, 65536, 65537];
		for (var i = 0; i < 8192; i++) {
			Fixed32.FP Next() => Fixed32.FP.FromRaw(i < 512
				? edges[random.Next(edges.Length)] : (int)random.NextInt64(int.MinValue, (long)int.MaxValue + 1));
			Fixed32.FVector3 Vector() => new(Next(), Next(), Next());
			var a = Vector();
			var b = Vector();
			var expected = Fixed32.FVector3.Cross(a, b);
			var actual = C.ContactSolverSystem.CrossSolverVectors(a, b);
			Assert.That(actual.Equals(expected), Is.True, $"cross raw result {i}");
		}
	}

	[Test]
	public void SolverVectorSubtractionMatchesRawLibraryResults() {
		var random = new Random(460217);
		int[] edges = [int.MinValue, int.MaxValue, -65537, -65536, -65535, -1, 0, 1, 65535, 65536, 65537];
		for (var i = 0; i < 8192; i++) {
			Fixed32.FP Next() => Fixed32.FP.FromRaw(i < 512
				? edges[random.Next(edges.Length)] : (int)random.NextInt64(int.MinValue, (long)int.MaxValue + 1));
			Fixed32.FVector3 Vector() => new(Next(), Next(), Next());
			var a = Vector();
			var b = Vector();
			var expected = a - b;
			var actual = C.ContactSolverSystem.SubtractSolverVectors(a, b);
			Assert.That(actual.Equals(expected), Is.True, $"vector subtraction raw result {i}");
		}
	}

	[Test]
	public void SolverVectorAdditionMatchesRawLibraryResults() {
		var random = new Random(617209);
		int[] edges = [int.MinValue, int.MaxValue, -65537, -65536, -65535, -1, 0, 1, 65535, 65536, 65537];
		for (var i = 0; i < 8192; i++) {
			Fixed32.FP Next() => Fixed32.FP.FromRaw(i < 512
				? edges[random.Next(edges.Length)] : (int)random.NextInt64(int.MinValue, (long)int.MaxValue + 1));
			Fixed32.FVector3 Vector() => new(Next(), Next(), Next());
			var a = Vector();
			var b = Vector();
			var expected = a + b;
			var actual = C.ContactSolverSystem.AddSolverVectors(a, b);
			Assert.That(actual.Equals(expected), Is.True, $"vector addition raw result {i}");
		}
	}

	[Test]
	public void SolverVectorScalingMatchesRawLibraryResults() {
		var random = new Random(903617);
		int[] edges = [int.MinValue, int.MaxValue, -65537, -65536, -65535, -1, 0, 1, 65535, 65536, 65537];
		for (var i = 0; i < 8192; i++) {
			Fixed32.FP Next() => Fixed32.FP.FromRaw(i < 512
				? edges[random.Next(edges.Length)] : (int)random.NextInt64(int.MinValue, (long)int.MaxValue + 1));
			var vector = new Fixed32.FVector3(Next(), Next(), Next());
			var scale = Next();
			var actual = C.ContactSolverSystem.ScaleSolverVector(vector, scale);
			Assert.That(actual.Equals(vector * scale), Is.True, $"vector/scale raw result {i}");
			Assert.That(actual.Equals(scale * vector), Is.True, $"scale/vector raw result {i}");
		}
	}

	[Test]
	public void SolverDotProductMatchesRawLibraryResults() {
		var random = new Random(418903);
		int[] edges = [int.MinValue, int.MaxValue, -65537, -65536, -65535, -1, 0, 1, 65535, 65536, 65537];
		for (var i = 0; i < 8192; i++) {
			Fixed32.FP Next() => Fixed32.FP.FromRaw(i < 512
				? edges[random.Next(edges.Length)] : (int)random.NextInt64(int.MinValue, (long)int.MaxValue + 1));
			Fixed32.FVector3 Vector() => new(Next(), Next(), Next());
			var a = Vector();
			var b = Vector();
			var expected = Fixed32.FVector3.Dot(a, b);
			var actual = C.ContactSolverSystem.DotSolverVectors(a, b);
			Assert.That(actual.RawValue, Is.EqualTo(expected.RawValue), $"dot raw result {i}");
		}
	}

	[Test]
	public void AuthoredLabMatchesEveryPreDTickHash() {
		var sample = LevelFile.ReadFromDisk(PhysicsSmokeTest.TestLevels.SampleFile(TestContext.CurrentContext.TestDirectory)).Data;
		// The recording predates explosive barrels; replay the scene it was made from.
		var level = new LevelData(sample.Entities.Where(static entity => entity.Type != LevelEntityType.ExplosiveBarrel), sample.Navigation, sample.NavZones);
		NavTestSession.CreateWorld<PackedSolverWorld>(level);
		// The pre-D recording predates spawn-to-navmesh snapping. Keep its initial transform so
		// these hashes continue to check solver equivalence against the independent recording.
		NavTestSession.FindCharacter<PackedSolverWorld>().Ref<Transform>().Position = C.Systems.GetResource<NavCharacterRes>().SpawnPosition;
		var playerGid = C.W.NewEntity(new Player { PlayerGuid = Guid.Parse("609a190b-e3cc-4904-b74c-2f8e5d4cbab0"), InputChannel = 1 }).GID;
		Assert.That(playerGid.TryUnpack<PackedSolverWorld>(out var player), Is.True);
		player.Ref<Transform>().Position = new F.FVector3(9 * F.FP.One, F.FP.FromRatio(3, 2), -33 * F.FP.One);
		// The recording predates the player's acceleration model; exact intent velocity keeps
		// the recorded route, so this stays a solver check rather than a movement-feel check.
		player.Ref<Mover>().InstantVelocity = true;
		var hashes = new ulong[480];
		var writer = NavTestSession.SnapshotWriter<PackedSolverWorld>();
		for (var tick = 0; tick < hashes.Length; tick++) {
			C.S.SetApprovedInput(1, new PlayerInput { MoveX = tick < 160 ? F.FP.One : F.FP.Zero });
			NavTestSession.Step<PackedSolverWorld>();
			hashes[tick] = NavTestSession.WorldHash<PackedSolverWorld>(ref writer);
		}
		var expected = Convert.FromBase64String(PreDHashes);
		Assert.That(expected.Length, Is.EqualTo(hashes.Length * sizeof(ulong)));
		for (var tick = 0; tick < hashes.Length; tick++) {
			Assert.That(hashes[tick], Is.EqualTo(System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(expected.AsSpan(tick * sizeof(ulong)))), $"pre-D world snapshot at tick {tick}");
		}
	}

	[Test]
	public void RestoredWorldRebuildsPoisonedScratchAndRetainsNoHandlesBetweenTicks() {
		NavTestSession.CreateWorld<PackedSolverRestoreWorld>(NavTestSession.Level());
		var bodyGid = World<PackedSolverRestoreWorld>.NewEntity<Default>().GID;
		Assert.That(bodyGid.TryUnpack<PackedSolverRestoreWorld>(out var body), Is.True);
		Core<PackedSolverRestoreWorld>.BodyOperations.CreateBody(body, BodyType.Dynamic,
			new Fixed.FWorldTransform(new Fixed.FPos(20 * F.FP.One, F.FP.One, 20 * F.FP.One), Fixed32.FQuaternion.Identity));
		Core<PackedSolverRestoreWorld>.ShapeFactory.CreateShape(body,
			Shape.MakeBox(Fixed32.FVector3.Zero, new Fixed32.FVector3(Fixed32.FP.Half, Fixed32.FP.Half, Fixed32.FP.Half)));
		Core<PackedSolverRestoreWorld>.BodyOperations.SetSleepEnabled(body, false);
		for (var tick = 0; tick < 120; tick++) {
			NavTestSession.Step<PackedSolverRestoreWorld>();
		}
		var snapshot = World<PackedSolverRestoreWorld>.Serializer.CreateWorldSnapshot();
		var writer = NavTestSession.SnapshotWriter<PackedSolverRestoreWorld>();
		var hashes = new ulong[30];
		for (var tick = 0; tick < hashes.Length; tick++) {
			StepPhysics();
			hashes[tick] = NavTestSession.WorldHash<PackedSolverRestoreWorld>(ref writer);
		}
		World<PackedSolverRestoreWorld>.Serializer.LoadWorldSnapshot(snapshot, hardReset: true);
		var runtime = Core<PackedSolverRestoreWorld>.PhysicsRuntime.Get();
		// This resource intentionally survives hard reset. Garbage packed state must never become
		// authoritative, and the next step must rebuild rather than trust old buffer indices.
		runtime.SolverStates.Add(new Core<PackedSolverRestoreWorld>.ContactSolverSystem.SolverBodyState {
			LinearVelocity = new Fixed32.FVector3(50 * Fixed32.FP.One, 50 * Fixed32.FP.One, 50 * Fixed32.FP.One)
		});
		Assert.That(bodyGid.TryUnpack<PackedSolverRestoreWorld>(out var restored), Is.True);
		runtime.BodyIndices.Add(restored, int.MaxValue);
		runtime.SolverStateBodies.Add(restored);
		runtime.SolverBodies.Add(restored);
		for (var tick = 0; tick < hashes.Length; tick++) {
			StepPhysics();
			Assert.That(NavTestSession.WorldHash<PackedSolverRestoreWorld>(ref writer), Is.EqualTo(hashes[tick]), $"restored packed tick {tick}");
			Assert.Multiple(() => {
				Assert.That(runtime.Stats.AwakeBodies, Is.GreaterThan(0));
				Assert.That(runtime.Stats.Constraints, Is.GreaterThan(0), "restored contact must actually exercise packed indices/scatter");
				Assert.That(runtime.SolverStates, Is.Empty);
				Assert.That(runtime.SolverInputs, Is.Empty);
				Assert.That(runtime.SolverBodies, Is.Empty);
				Assert.That(runtime.SolverStateBodies, Is.Empty);
				Assert.That(runtime.SolverConstraints, Is.Empty);
				Assert.That(runtime.BodyIndices, Is.Empty);
				Assert.That(runtime.IslandEdges, Is.Empty);
			});
		}
	}

	private static void StepPhysics() {
		World<PackedSolverRestoreWorld>.Tick();
		new Core<PackedSolverRestoreWorld>.ShapeProxySystem().Update();
		new Core<PackedSolverRestoreWorld>.ContactSystem().Update();
		new Core<PackedSolverRestoreWorld>.ContactSolverSystem().Update();
	}
}
