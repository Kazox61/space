using FFS.Libraries.StaticEcs;
using Fixed64;
using NUnit.Framework;
using Shenanicode.Rollback;
using static Space.GameCore.Tests.NavTestSession;

namespace Space.GameCore.Tests;

public struct FpsTestWorld : IWorldType, ISessionType;

[TestFixture]
[NonParallelizable]
public sealed class FpsTests {
	[TearDown]
	public void Cleanup() => DestroyIfCreated<FpsTestWorld>();

	[TestCase(0, 0, -1)]
	[TestCase(90, -1, 0)]
	[TestCase(-90, 1, 0)]
	[TestCase(180, 0, 1)]
	public void ForwardMovementAndShotAgreeAtCardinalYaw(int degrees, int x, int z) {
		var yaw = degrees.ToFP() * FP.Deg2Rad;
		var move = FpsControls.Move(FP.Zero, -FP.One, yaw);
		var aim = FpsControls.Aim(yaw, FP.Zero);
		Assert.Multiple(() => {
			Assert.That(move.X.ToDouble(), Is.EqualTo(x).Within(0.0001));
			Assert.That(move.Y.ToDouble(), Is.EqualTo(z).Within(0.0001));
			Assert.That(aim.X.ToDouble(), Is.EqualTo(x).Within(0.0001));
			Assert.That(aim.Z.ToDouble(), Is.EqualTo(z).Within(0.0001));
		});
	}

	[Test]
	public void PitchIsClampedAndAimStaysNormalized() {
		var up = FpsControls.Aim(FP.Zero, 100.ToFP());
		var down = FpsControls.Aim(FP.Zero, -100.ToFP());
		Assert.Multiple(() => {
			Assert.That(up, Is.EqualTo(FpsControls.Aim(FP.Zero, FpsControls.PitchLimit)));
			Assert.That(down, Is.EqualTo(FpsControls.Aim(FP.Zero, -FpsControls.PitchLimit)));
			Assert.That(up.Y.ToDouble(), Is.GreaterThan(0.9));
			Assert.That(down.Y.ToDouble(), Is.LessThan(-0.9));
			Assert.That(FVector3.Length(up).ToDouble(), Is.EqualTo(1).Within(0.0001));
		});
	}

	[Test]
	public void FreshFireUsesPitchAndCooldownWhileAgedFireDoesNotRepeat() {
		CreateWorld<FpsTestWorld>(Level());
		World<FpsTestWorld>.NewEntity<Player>(new Player { InputChannel = 0 });
		var input = new PlayerInput { FirstPerson = true, Fire = true, LookPitch = FP.Half, ShotPitch = FP.Half };
		Core<FpsTestWorld>.S.SetApprovedInput(0, input);
		Step<FpsTestWorld>();
		Assert.That(World<FpsTestWorld>.Query<All<ProjectileOrigin>>().EntitiesCount(), Is.EqualTo(1));
		foreach (var shot in World<FpsTestWorld>.Query<All<ProjectileOrigin, Body>>().Entities()) {
			Assert.That(shot.Read<Transform>().Position.Y.ToDouble(), Is.GreaterThan(2.0), "shot originates at eye height");
			Assert.That(Fixed32.FConversions.ToDouble(shot.Read<Body>().LinearVelocity.Y), Is.GreaterThan(20), "pitch produces upward velocity");
		}
		Core<FpsTestWorld>.S.SetApprovedInput(0, input);
		Step<FpsTestWorld>();
		Assert.That(World<FpsTestWorld>.Query<All<ProjectileOrigin>>().EntitiesCount(), Is.EqualTo(1), "fresh fire within cooldown is rejected");
		var cooldownGid = default(EntityGID);
		foreach (var shot in World<FpsTestWorld>.Query<All<PendingShot>>().Entities()) {
			cooldownGid = shot.GID;
			break;
		}
		Assert.That(cooldownGid.TryUnpack<FpsTestWorld>(out var cooldown), Is.True);
		var snapshot = World<FpsTestWorld>.Serializer.CreateWorldSnapshot();
		var nextFire = cooldown.Read<PendingShot>().CooldownUntil;
		cooldown.Ref<PendingShot>().CooldownUntil = 999;
		World<FpsTestWorld>.Serializer.LoadWorldSnapshot(snapshot, hardReset: true);
		Assert.That(cooldownGid.TryUnpack<FpsTestWorld>(out cooldown), Is.True);
		Assert.That(cooldown.Read<PendingShot>().CooldownUntil, Is.EqualTo(nextFire), "cooldown is restored by rollback");
		for (var i = 0; i < 15; i++)
			Step<FpsTestWorld>();
		Assert.That(World<FpsTestWorld>.Query<All<ProjectileOrigin>>().EntitiesCount(), Is.EqualTo(1), "aged fire cannot create ghost projectiles");
		Core<FpsTestWorld>.S.SetApprovedInput(0, input);
		Step<FpsTestWorld>();
		Assert.That(World<FpsTestWorld>.Query<All<ProjectileOrigin>>().EntitiesCount(), Is.EqualTo(2), "fresh fire after cooldown is accepted");
	}

	[Test]
	public void PendingShotAimDoesNotOverrideCurrentMovementYaw() {
		CreateWorld<FpsTestWorld>(Level());
		World<FpsTestWorld>.NewEntity<Player>(new Player { InputChannel = 0 });
		Core<FpsTestWorld>.S.SetApprovedInput(0, new PlayerInput {
			FirstPerson = true,
			Fire = true,
			MoveY = -FP.One,
			LookYaw = FP.Pi * FP.Half,
			ShotYaw = FP.Zero,
			ShotPitch = FP.Half,
		});
		Step<FpsTestWorld>();
		foreach (var player in World<FpsTestWorld>.Query<All<PlayerInfo, CharacterMoveIntent>>().Entities()) {
			Assert.That(player.Read<CharacterMoveIntent>().Velocity.X.ToDouble(), Is.LessThan(-6.9));
			Assert.That(Math.Abs(player.Read<CharacterMoveIntent>().Velocity.Y.ToDouble()), Is.LessThan(0.001));
		}
		foreach (var shot in World<FpsTestWorld>.Query<All<ProjectileOrigin, Body>>().Entities()) {
			Assert.That(Math.Abs(Fixed32.FConversions.ToDouble(shot.Read<Body>().LinearVelocity.X)), Is.LessThan(0.001));
			Assert.That(Fixed32.FConversions.ToDouble(shot.Read<Body>().LinearVelocity.Z), Is.LessThan(-50));
		}
	}

	[Test]
	public void RemoteReleaseFeedbackSurvivesDelayAndIsDeduplicated() {
		var log = new FxLog(120) { LocalChannel = 0 };
		var playback = new CountingFxPlayer();
		var release = new FxEvent { Kind = FxKind.ShotReleased, Channel = 1, KeyTick = 10 };
		log.Record(release, 10);
		log.Flush(40, playback);
		log.Record(release, 10);
		log.Flush(41, playback);
		Assert.That(playback.Count, Is.EqualTo(1));
	}

	private sealed class CountingFxPlayer : IFxPlayer {
		public int Count;
		public void Play(in FxEvent fx, int ageTicks) => Count++;
	}

	[Test]
	public void EyeOriginCannotCrossAnOverhangingObstacle() {
		CreateWorld<FpsTestWorld>(Level());
		var player = World<FpsTestWorld>.NewEntity<Player>(new Player { InputChannel = 0 });
		player.Ref<Transform>().Position = new FVector3(20.ToFP(), 5.ToFP(), 20.ToFP());
		var ceiling = World<FpsTestWorld>.NewEntity<Default>();
		Core<FpsTestWorld>.BodyOperations.CreateBody(ceiling, BodyType.Static,
			new Fixed.FWorldTransform(new Fixed.FPos(20.ToFP(), FP.FromRatio(54, 10), 20.ToFP()), Fixed32.FQuaternion.Identity));
		Core<FpsTestWorld>.ShapeFactory.CreateShape(ceiling, Shape.MakeBox(Fixed32.FVector3.Zero,
			new Fixed32.FVector3(Fixed32.FP.FromRatio(1, 5), Fixed32.FP.FromRatio(1, 20), Fixed32.FP.FromRatio(1, 5))));
		new Core<FpsTestWorld>.ShapeProxySystem().Update();
		Core<FpsTestWorld>.S.SetApprovedInput(0, new PlayerInput { FirstPerson = true, Fire = true });
		new Core<FpsTestWorld>.ShootSystem().Update();
		Assert.That(World<FpsTestWorld>.Query<All<ProjectileOrigin>>().EntitiesCount(), Is.Zero, "no shot may originate beyond the obstruction");
		Assert.That(World<FpsTestWorld>.Query<All<PendingShot>>().EntitiesCount(), Is.EqualTo(1), "blocked shots still consume their cooldown");
	}
}
