using FFS.Libraries.StaticEcs;
using Fixed;
using Fixed32;
using NUnit.Framework;
using Shenanicode.Rollback;
using static Space.GameCore.Core<Space.GameCore.Tests.CharacterMovementWorld>;
using F = Fixed64;

namespace Space.GameCore.Tests;

public struct CharacterMovementWorld : IWorldType, ISessionType;

/// <summary>
/// Character movement taken from box3d's dynamic mover: Quake acceleration, friction and air
/// steer; the jump state; and losing control on too-steep ground.
/// </summary>
[TestFixture, NonParallelizable]
public sealed class CharacterMovementTests {
	private static readonly F.FP FloorTop = F.FP.Half;

	[TearDown]
	public void TearDown() => NavTestSession.DestroyIfCreated<CharacterMovementWorld>();

	[Test]
	public void PlayerAcceleratesToFullSpeedAndStopsThroughFriction() {
		var gid = StartOnFloor();
		var maxSpeed = MoveSpeed();

		StepInput(new PlayerInput { MoveX = F.FP.One });
		var firstTick = HorizontalSpeed(gid);
		Assert.That(firstTick, Is.GreaterThan(0).And.LessThan(maxSpeed * 0.9), "one tick of input must not reach full speed");

		StepInput(new PlayerInput { MoveX = F.FP.One }, 15);
		Assert.That(HorizontalSpeed(gid), Is.EqualTo(maxSpeed).Within(0.01), "full speed within a quarter second");

		StepInput(new PlayerInput());
		var afterRelease = HorizontalSpeed(gid);
		Assert.That(afterRelease, Is.GreaterThan(0).And.LessThan(maxSpeed), "friction slows the player instead of stopping it instantly");

		StepInput(new PlayerInput(), S.TickRate / 2);
		Assert.That(HorizontalSpeed(gid), Is.Zero, "friction brings the player to a full stop");
	}

	[Test]
	public void InstantVelocityMoversFollowTheirIntentExactly() {
		var gid = StartOnFloor();
		Assert.That(gid.TryUnpack<CharacterMovementWorld>(out var player), Is.True);
		player.Ref<Mover>().InstantVelocity = true;

		StepInput(new PlayerInput { MoveX = F.FP.One });
		Assert.That(HorizontalSpeed(gid), Is.EqualTo(MoveSpeed()).Within(0.001));
		StepInput(new PlayerInput());
		Assert.That(HorizontalSpeed(gid), Is.Zero);
	}

	[Test]
	public void JumpKeepsRunningMomentumWithoutInput() {
		var gid = StartOnFloor();
		StepInput(new PlayerInput { MoveX = F.FP.One }, 20);
		var runSpeed = HorizontalSpeed(gid);

		StepInput(new PlayerInput { Jump = true });
		StepInput(new PlayerInput(), 10);
		Assert.That(gid.TryUnpack<CharacterMovementWorld>(out var player), Is.True);
		Assert.That(player.Read<Mover>().Grounded, Is.False, "still in the air");
		Assert.That(HorizontalSpeed(gid), Is.EqualTo(runSpeed).Within(0.01), "no friction and no braking in the air");
	}

	[Test]
	public void AirSteerOnlyGivesPartialControl() {
		var gid = StartOnFloor();
		StepInput(new PlayerInput { Jump = true });
		StepInput(new PlayerInput { MoveX = F.FP.One }, 3);
		var airborneSpeed = HorizontalSpeed(gid);

		NavTestSession.DestroyIfCreated<CharacterMovementWorld>();
		gid = StartOnFloor();
		StepInput(new PlayerInput { MoveX = F.FP.One }, 3);
		var groundSpeed = HorizontalSpeed(gid);

		Assert.That(airborneSpeed, Is.GreaterThan(0).And.LessThan(groundSpeed * 0.5));
	}

	[Test]
	public void StaysGroundedRunningDownAWalkableSlope() {
		// 40 degrees is walkable (the limit is 45). At full speed the pogo spring trails the
		// surface by about 0.4 here, inside the 0.5 the probe reaches below the feet, so the
		// mover stays grounded without box3d's step-down extension.
		var rotation = FQuaternion.AxisAngleDegrees(FVector3.Forward, 40.ToFP());
		var center = new F.FVector3(F.FP.Zero, 6 * F.FP.One, F.FP.Zero);
		var slope = new EntityPlacement("Slope40", LevelEntityType.StaticGeometry, new FWorldTransform(new FPos(center.X, center.Y, center.Z), rotation),
			new PlacementComponents(Body: BodyType.Static, BoxShape: new BoxShapeData(new FVector3(8.ToFP(), FP.FromRatio(1, 4), 3.ToFP()), FP.One),
				Navigation: NavContribution.Walkable, SurfaceProperties: new SurfacePropertiesData(SurfaceMaterial.Default, FP.Zero)));
		var top = new FPos(center.X, center.Y, center.Z) + rotation * new FVector3(6.ToFP(), FP.FromRatio(1, 4), FP.Zero);
		var gid = StartOnFloor(new F.FVector3(top.X, top.Y + F.FP.One + F.FP.FromRatio(1, 10), top.Z), slope);

		Assert.That(gid.TryUnpack<CharacterMovementWorld>(out var player), Is.True);
		var startY = F.FConversions.ToDouble(player.Read<Transform>().Position.Y);
		var down = FVector3.Normalize(rotation * new FVector3(-FP.One, FP.Zero, FP.Zero));
		var groundedTicks = 0;
		var ticks = 0;
		for (; ticks < S.TickRate; ticks++) {
			StepInput(new PlayerInput { MoveX = down.X < FP.Zero ? -F.FP.One : F.FP.One });
			Assert.That(gid.TryUnpack<CharacterMovementWorld>(out player), Is.True);
			if (F.FConversions.ToDouble(player.Read<Transform>().Position.X) < -4) {
				break;
			}
			groundedTicks += player.Read<Mover>().Grounded ? 1 : 0;
		}
		Assert.That(startY - F.FConversions.ToDouble(player.Read<Transform>().Position.Y), Is.GreaterThan(5), "ran most of the way down");
		Assert.That(groundedTicks, Is.EqualTo(ticks), "grounded on every tick of the descent");
	}

	[Test]
	public void JumpIsNotReGroundedByTheGroundItLeaves() {
		var gid = StartOnFloor();
		StepInput(new PlayerInput { Jump = true });
		for (var tick = 0; tick < 3; tick++) {
			Assert.That(gid.TryUnpack<CharacterMovementWorld>(out var player), Is.True);
			Assert.That(player.Read<Mover>().Jumping, Is.True, $"jumping at tick {tick}");
			Assert.That(player.Read<Mover>().Grounded, Is.False);
			StepInput(new PlayerInput());
		}
		Assert.That(gid.TryUnpack<CharacterMovementWorld>(out var risen), Is.True);
		Assert.That(F.FConversions.ToDouble(risen.Read<Transform>().Position.Y - (FloorTop + F.FP.One)), Is.GreaterThan(0.3));

		var landed = false;
		for (var tick = 0; tick < S.TickRate && !landed; tick++) {
			StepInput(new PlayerInput());
			Assert.That(gid.TryUnpack<CharacterMovementWorld>(out var player), Is.True);
			landed = player.Read<Mover>().Grounded;
		}
		Assert.That(landed, Is.True, "lands within a second");
		Assert.That(gid.TryUnpack<CharacterMovementWorld>(out var after), Is.True);
		Assert.That(after.Read<Mover>().Jumping, Is.False);
	}

	[Test]
	public void HopUnderALowCeilingLandsAsSoonAsItComesDown() {
		// Head clearance of 0.3: the jump bumps the ceiling within a few ticks and falls back.
		var ceilingBottom = FloorTop + 2 * F.FP.One + F.FP.FromRatio(3, 10);
		var ceiling = Box("Ceiling", new F.FVector3(F.FP.Zero, ceilingBottom + F.FP.Half, F.FP.Zero), new FVector3(4.ToFP(), FP.Half, 4.ToFP()));
		var gid = StartOnFloor(extra: ceiling);

		Assert.That(gid.TryUnpack<CharacterMovementWorld>(out var start), Is.True);
		var restY = start.Read<Transform>().Position.Y;
		StepInput(new PlayerInput { Jump = true });
		var ticksToLand = 0;
		var feetBackTick = -1;
		var rose = false;
		for (; ticksToLand < S.TickRate; ticksToLand++) {
			StepInput(new PlayerInput());
			Assert.That(gid.TryUnpack<CharacterMovementWorld>(out var player), Is.True);
			var height = F.FConversions.ToDouble(player.Read<Transform>().Position.Y - restY);
			rose |= height > 0.1;
			if (rose && feetBackTick < 0 && height < 0.05) {
				feetBackTick = ticksToLand;
			}
			if (player.Read<Mover>().Grounded) {
				break;
			}
		}
		// The jump bumps the ceiling and falls back; it lands the tick its feet are back on the
		// floor, not after a fixed cooldown (the old one kept it airborne for 0.2 s regardless).
		Assert.That(rose, Is.True, "the jump left the floor");
		Assert.That(ticksToLand, Is.LessThan(S.TickRate / 4), "landing is not held back by a fixed cooldown");
		Assert.That(ticksToLand - feetBackTick, Is.InRange(0, 1), "it lands as soon as its feet are back on the floor");
	}

	[Test]
	public void TooSteepGroundTakesAwayMovementControl() {
		var ramp = Sample().Entities.Single(e => e.SourcePath.EndsWith("/Slope60", StringComparison.Ordinal));
		NavTestSession.CreateWorld<CharacterMovementWorld>(new LevelData([ramp]));
		StepInput(new PlayerInput());
		var gid = SpawnPlayer();
		Assert.That(gid.TryUnpack<CharacterMovementWorld>(out var player), Is.True);
		var surface = ramp.Transform.Position + ramp.Transform.Rotation * new FVector3(FP.Zero, FP.FromRatio(1, 8), FP.Zero);
		player.Ref<Transform>().SetFromWorldTransform(new FWorldTransform(surface + FP.FromRatio(3, 2) * FVector3.Up, FQuaternion.Identity));

		// Uphill input on a 60 degree slope: the floating capsule rests on the slope before the pogo
		// reaches it, so the character has only air control and slides down.
		StepInput(new PlayerInput());
		Assert.That(gid.TryUnpack<CharacterMovementWorld>(out player), Is.True);
		var startY = player.Read<Transform>().Position.Y;
		for (var tick = 0; tick < 30; tick++) {
			StepInput(new PlayerInput { MoveY = -F.FP.One });
			Assert.That(gid.TryUnpack<CharacterMovementWorld>(out player), Is.True);
			Assert.That(player.Read<Mover>().Grounded, Is.False, "too-steep ground never grounds");
		}
		Assert.That(player.Read<Transform>().Position.Y, Is.LessThan(startY), "uphill input cannot hold the character on the slope");
	}

	private static EntityGID StartOnFloor(F.FVector3? position = null, EntityPlacement? extra = null) {
		var floor = new EntityPlacement("Floor", LevelEntityType.StaticGeometry, FWorldTransform.Identity,
			new PlacementComponents(Body: BodyType.Static, BoxShape: new BoxShapeData(new FVector3(12.ToFP(), FP.Half, 12.ToFP()), FP.One),
				Navigation: NavContribution.Walkable, SurfaceProperties: new SurfacePropertiesData(SurfaceMaterial.Default, FP.Zero)));
		NavTestSession.CreateWorld<CharacterMovementWorld>(new LevelData(extra is { } e ? [floor, e] : [floor]));
		var gid = SpawnPlayer();
		Assert.That(gid.TryUnpack<CharacterMovementWorld>(out var player), Is.True);
		player.Ref<Transform>().Position = position ?? new F.FVector3(F.FP.Zero, FloorTop + F.FP.One, F.FP.Zero);
		StepInput(new PlayerInput(), 30);
		Assert.That(gid.TryUnpack<CharacterMovementWorld>(out player), Is.True);
		Assert.That(player.Read<Mover>().Grounded, Is.True, "settled on the floor");
		return gid;
	}

	private static EntityPlacement Box(string path, F.FVector3 center, FVector3 halfExtents) =>
		new(path, LevelEntityType.StaticGeometry, new FWorldTransform(new FPos(center.X, center.Y, center.Z), FQuaternion.Identity),
			new PlacementComponents(Body: BodyType.Static, BoxShape: new BoxShapeData(halfExtents, FP.One),
				Navigation: NavContribution.Walkable, SurfaceProperties: new SurfacePropertiesData(SurfaceMaterial.Default, FP.Zero)));

	private static EntityGID SpawnPlayer() => W.NewEntity(new Player { PlayerGuid = Guid.NewGuid(), InputChannel = 1 }).GID;

	private static double MoveSpeed() => F.FConversions.ToDouble(Systems.GetResource<CharacterRes>().MoveSpeed);

	private static double HorizontalSpeed(EntityGID gid) {
		Assert.That(gid.TryUnpack<CharacterMovementWorld>(out var player), Is.True);
		var velocity = player.Read<Mover>().Velocity;
		return FVector3.Length(new FVector3(velocity.X, FP.Zero, velocity.Z)).ToDouble();
	}

	private static void StepInput(PlayerInput input, int ticks = 1) {
		for (var i = 0; i < ticks; i++) {
			S.SetApprovedInput(1, input);
			NavTestSession.Step<CharacterMovementWorld>();
			input.Jump = false;
		}
	}

	private static LevelData Sample() =>
		LevelFile.ReadFromDisk(PhysicsSmokeTest.TestLevels.SampleFile(TestContext.CurrentContext.TestDirectory)).Data;
}
