using FFS.Libraries.StaticEcs;
using Fixed;
using Fixed32;
using NUnit.Framework;
using Shenanicode.Rollback;
using static Space.GameCore.Core<Space.GameCore.Tests.PreSolveWorld>;
using F = Fixed64;

namespace Space.GameCore.Tests;

public struct PreSolveWorld : IWorldType, ISessionType;

/// <summary>One-way platforms through <c>PhysicsCallbacks.PreSolve</c>.</summary>
[TestFixture, NonParallelizable]
public sealed class PreSolveTests {
	private static EntityGID s_platform;

	[SetUp]
	public void SetUp() => NavTestSession.CreateWorld<PreSolveWorld>(new LevelData([]));

	[TearDown]
	public void TearDown() {
		PhysicsCallbacks.PreSolve = null;
		NavTestSession.DestroyIfCreated<PreSolveWorld>();
	}

	[TestCase(true)]
	[TestCase(false)]
	public void BoxFromBelowPassesThroughOnlyAOneWayPlatform(bool oneWay) {
		s_platform = Platform();
		if (oneWay) {
			PhysicsCallbacks.PreSolve = OneWay;
		}
		var box = DynamicBox(F.FP.Half);
		Assert.That(box.TryUnpack<PreSolveWorld>(out var entity), Is.True);
		entity.Ref<Body>().LinearVelocity = new FVector3(FP.Zero, 9.ToFP(), FP.Zero);

		var highest = double.MinValue;
		for (var tick = 0; tick < 40; tick++) {
			NavTestSession.Step<PreSolveWorld>();
			highest = Math.Max(highest, Y(box));
		}
		// The box clears the platform's top (2.1) only if the platform lets it through.
		Assert.That(highest > 2.6, Is.EqualTo(oneWay), $"highest center {highest:F3}");
	}

	[Test]
	public void BoxFromAboveLandsOnAOneWayPlatform() {
		s_platform = Platform();
		PhysicsCallbacks.PreSolve = OneWay;
		var box = DynamicBox(5 * F.FP.One);
		for (var tick = 0; tick < 120; tick++) {
			NavTestSession.Step<PreSolveWorld>();
		}
		Assert.That(Y(box), Is.EqualTo(2.6).Within(0.05), "resting on the platform top (2.1) plus half a box");
	}

	[Test]
	public void CallbackOnlyRunsForShapesThatEnableIt() {
		s_platform = Platform(enablePreSolve: false);
		var calls = 0;
		PhysicsCallbacks.PreSolve = (_, _, _, _) => {
			calls++;
			return false;
		};
		var box = DynamicBox(5 * F.FP.One);
		for (var tick = 0; tick < 120; tick++) {
			NavTestSession.Step<PreSolveWorld>();
		}
		Assert.That(calls, Is.Zero);
		Assert.That(Y(box), Is.EqualTo(2.6).Within(0.05), "a normal platform still collides");
	}

	/// <summary>Collide only when the other shape is above the platform: the normal points up away from it.</summary>
	private static bool OneWay(EntityGID shapeA, EntityGID shapeB, FPos point, FVector3 normal) {
		if (shapeA == s_platform) {
			return normal.Y > FP.Zero;
		}
		if (shapeB == s_platform) {
			return normal.Y < FP.Zero;
		}
		return true;
	}

	private static EntityGID Platform(bool enablePreSolve = true) {
		var body = W.NewEntity<Default>();
		BodyOperations.CreateBody(body, BodyType.Static, new FWorldTransform(new FPos(F.FP.Zero, 2 * F.FP.One, F.FP.Zero), FQuaternion.Identity));
		var shape = Shape.MakeBox(FVector3.Zero, new FVector3(3.ToFP(), FP.FromRatio(1, 10), 3.ToFP())) with { EnablePreSolveEvents = enablePreSolve };
		return ShapeFactory.CreateShape(body, shape).GID;
	}

	private static EntityGID DynamicBox(F.FP y) {
		var gid = W.NewEntity<Default>().GID;
		Assert.That(gid.TryUnpack<PreSolveWorld>(out var body), Is.True);
		BodyOperations.CreateBody(body, BodyType.Dynamic, new FWorldTransform(new FPos(F.FP.Zero, y, F.FP.Zero), FQuaternion.Identity));
		ShapeFactory.CreateShape(body, Shape.MakeBox(FVector3.Zero, new FVector3(FP.Half, FP.Half, FP.Half)));
		return gid;
	}

	private static double Y(EntityGID gid) {
		Assert.That(gid.TryUnpack<PreSolveWorld>(out var entity), Is.True);
		return F.FConversions.ToDouble(entity.Read<Body>().Transform.Position.Y);
	}
}
