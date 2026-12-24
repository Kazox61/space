using FFS.Libraries.StaticEcs;
using Fixed;
using Fixed32;
using NUnit.Framework;
using Shenanicode.Rollback;
using static Space.GameCore.Core<Space.GameCore.Tests.ExplosiveBarrelWorld>;
using F = Fixed64;

namespace Space.GameCore.Tests;

public struct ExplosiveBarrelWorld : IWorldType, ISessionType;

[TestFixture, NonParallelizable]
public sealed class ExplosiveBarrelTests {
	private sealed class Sink : IFxSink {
		public readonly List<FxEvent> Events = [];
		public void Record(in FxEvent fx, int tick) => Events.Add(fx);
		public void Clear() => Events.Clear();
	}

	private Sink _sink = null!;

	[SetUp]
	public void SetUp() {
		_sink = new Sink();
		FxSink = _sink;
	}

	[TearDown]
	public void TearDown() {
		FxSink = null;
		NavTestSession.DestroyIfCreated<ExplosiveBarrelWorld>();
	}

	[Test]
	public void ShotBarrelExplodesPushingCratesAndHurtingPlayers() {
		Load(Barrel("Barrel", 0, -4), Crate("Crate", 2, -4));
		Systems.GetResource<CharacterRes>().AttackDelay = Const.DeltaTime;
		var player = SpawnPlayer(0, 0);
		Step(30);
		Assert.That(Find(LevelEntityType.ExplosiveBarrel), Is.Not.Null);

		Step(1, new PlayerInput { AttackY = -F.FP.One });
		var exploded = false;
		for (var tick = 0; tick < 60 && !exploded; tick++) {
			Step(1);
			exploded = Find(LevelEntityType.ExplosiveBarrel) is null;
		}
		Assert.That(exploded, Is.True, "the shot destroyed the barrel");
		Step(2);

		var crate = Find(LevelEntityType.Crate);
		Assert.That(crate, Is.Not.Null);
		Assert.That(crate!.Value.TryUnpack<ExplosiveBarrelWorld>(out var crateEntity), Is.True);
		Assert.That(crateEntity.Read<Body>().LinearVelocity.X, Is.GreaterThan(FP.One), "the crate beside the barrel flies away from it");
		Assert.That(player.TryUnpack<ExplosiveBarrelWorld>(out var playerEntity), Is.True);
		var health = playerEntity.Read<Health>();
		Assert.That(health.Value, Is.LessThan(health.MaxValue).And.GreaterThan(0), "the shooter 4 units away is hurt by the falloff, not killed");
		Assert.That(_sink.Events.Count(static fx => fx.Kind == FxKind.Explosion), Is.EqualTo(1));
	}

	[Test]
	public void NearbyBarrelsChainReact() {
		Load(Barrel("A", 0, 0), Barrel("B", 2, 0), Barrel("C", 4, 0), Barrel("Far", 20, 0));
		Step(30);
		W.SendEvent(new DamageEvent { Amount = 1, Target = Find(LevelEntityType.ExplosiveBarrel, "A")!.Value });
		Step(10);

		Assert.That(Count(LevelEntityType.ExplosiveBarrel), Is.EqualTo(1), "only the far barrel survives");
		var keys = _sink.Events.Where(static fx => fx.Kind == FxKind.Explosion).Select(static fx => fx.Channel).ToArray();
		Assert.That(keys, Is.EquivalentTo(new ushort[] { 0, 1, 2 }), "one effect per barrel, keyed by level order");
	}

	[Test]
	public void BarrelNeedsADynamicBodyAndHealth() {
		var noHealth = Barrel("NoHealth", 0, 0) with { Components = Barrel("x", 0, 0).Components with { Health = null } };
		var staticBody = Barrel("Static", 0, 0) with { Components = Barrel("x", 0, 0).Components with { Body = BodyType.Static } };
		Assert.Throws<InvalidDataException>(() => LevelDataValidation.Validate(noHealth));
		Assert.Throws<InvalidDataException>(() => LevelDataValidation.Validate(staticBody));
		Assert.DoesNotThrow(() => LevelDataValidation.Validate(Barrel("Ok", 0, 0)));
	}

	[Test]
	public void BarrelPlacementsRoundTripThroughTheLevelCodec() {
		var level = new LevelData([Floor(), Barrel("Barrel", 0, 0)]);
		var decoded = LevelDataCodec.Deserialize(LevelDataCodec.Serialize(level));
		Assert.That(decoded.Entities, Is.EquivalentTo(level.Entities), "the codec orders entities by source path");
	}

	private static void Load(params EntityPlacement[] placements) =>
		NavTestSession.CreateWorld<ExplosiveBarrelWorld>(new LevelData([Floor(), .. placements]));

	private static EntityPlacement Floor() => new("Floor", LevelEntityType.StaticGeometry, FWorldTransform.Identity,
		new PlacementComponents(Body: BodyType.Static, BoxShape: new BoxShapeData(new FVector3(30.ToFP(), FP.Half, 30.ToFP()), FP.One),
			Navigation: NavContribution.Walkable));

	private static EntityPlacement Barrel(string path, int x, int z) => new(path, LevelEntityType.ExplosiveBarrel, Pose(x, z),
		new PlacementComponents(Health: 1, Body: BodyType.Dynamic, BoxShape: new BoxShapeData(new FVector3(FP.FromRatio(2, 5), FP.FromRatio(3, 5), FP.FromRatio(2, 5)), FP.One),
			View: ViewAsset.ExplosiveBarrel));

	private static EntityPlacement Crate(string path, int x, int z) => new(path, LevelEntityType.Crate, Pose(x, z),
		new PlacementComponents(Health: 100, Loot: LootKind.None, Body: BodyType.Dynamic, BoxShape: new BoxShapeData(new FVector3(FP.Half, FP.Half, FP.Half), FP.One),
			View: ViewAsset.Crate));

	private static FWorldTransform Pose(int x, int z) => new(new FPos(x * F.FP.One, F.FP.FromRatio(11, 10), z * F.FP.One), FQuaternion.Identity);

	private static EntityGID SpawnPlayer(int x, int z) {
		var player = W.NewEntity(new Player { PlayerGuid = Guid.NewGuid(), InputChannel = 1 });
		player.Ref<Transform>().Position = new F.FVector3(x * F.FP.One, F.FP.FromRatio(3, 2), z * F.FP.One);
		return player.GID;
	}

	/// <summary>Entities of a level type, identified by their components (barrels by Explosive, crates by LootDrop).</summary>
	private static List<W.Entity> OfType(LevelEntityType type) {
		var found = new List<W.Entity>();
		if (type == LevelEntityType.ExplosiveBarrel) {
			foreach (var entity in W.Query<All<Explosive>>().Entities()) {
				found.Add(entity);
			}
		} else {
			foreach (var entity in W.Query<All<LootDrop>>().Entities()) {
				found.Add(entity);
			}
		}
		return found;
	}

	private static int Count(LevelEntityType type) => OfType(type).Count();

	private static EntityGID? Find(LevelEntityType type, string? barrelPath = null) {
		foreach (var entity in OfType(type)) {
			if (barrelPath is null || entity.Read<Explosive>().Key == BarrelKey(barrelPath)) {
				return entity.GID;
			}
		}
		return null;
	}

	private static ushort BarrelKey(string path) => path switch {
		"A" => 0,
		"B" => 1,
		"C" => 2,
		_ => 3,
	};

	private static void Step(int ticks, PlayerInput input = default) {
		for (var i = 0; i < ticks; i++) {
			S.SetApprovedInput(1, input);
			NavTestSession.Step<ExplosiveBarrelWorld>();
			input = default;
		}
	}
}
