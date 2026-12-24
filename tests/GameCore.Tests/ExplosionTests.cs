using FFS.Libraries.StaticEcs;
using Fixed;
using Fixed32;
using NUnit.Framework;
using Shenanicode.Rollback;
using static Space.GameCore.Core<Space.GameCore.Tests.ExplosionWorld>;
using F = Fixed64;

namespace Space.GameCore.Tests;

public struct ExplosionWorld : IWorldType, ISessionType;

[TestFixture, NonParallelizable]
public sealed class ExplosionTests {
	[SetUp]
	public void SetUp() => NavTestSession.CreateWorld<ExplosionWorld>(new LevelData([]));

	[TearDown]
	public void TearDown() => NavTestSession.DestroyIfCreated<ExplosionWorld>();

	[Test]
	public void PushesDynamicBodiesAwayWithFalloff() {
		var near = Box(2, 0);
		var mid = Box(4, 0);
		var far = Box(7, 0);
		Ready();
		Explode(radius: 2, falloff: 4, impulsePerArea: 1);

		var nearV = Velocity(near);
		var midV = Velocity(mid);
		Assert.Multiple(() => {
			Assert.That(nearV.X, Is.GreaterThan(FP.Zero), "pushed away from the center");
			Assert.That(FP.Abs(nearV.Y) + FP.Abs(nearV.Z), Is.LessThan(FP.FromRatio(1, 100)), "straight away along the center line");
			Assert.That(midV.X, Is.GreaterThan(FP.Zero).And.LessThan(nearV.X), "falloff weakens the impulse");
			Assert.That(Velocity(far), Is.EqualTo(FVector3.Zero), "beyond radius plus falloff");
		});
	}

	[Test]
	public void FullImpulseInsideRadiusMatchesFacingArea() {
		// Unit box (half extents 0.5) facing the blast with one face: area 1, mass 1.
		var box = Box(2, 0);
		Ready();
		Explode(radius: 3, falloff: 0, impulsePerArea: 5);
		Assert.That(gidBody(box).InvMass, Is.EqualTo(FP.One));
		Assert.That(Velocity(box).X.ToDouble(), Is.EqualTo(5).Within(0.01));
	}

	[Test]
	public void ImplosionPullsTowardTheCenter() {
		var box = Box(2, 0);
		Ready();
		Explode(radius: 3, falloff: 0, impulsePerArea: -1);
		Assert.That(Velocity(box).X, Is.LessThan(FP.Zero));
	}

	[Test]
	public void OffCenterHitSpinsTheBody() {
		// The closest point is the near face's corner region, off the line through the center of mass.
		var box = Box(2, 1);
		Ready();
		Explode(radius: 3, falloff: 0, impulsePerArea: 1);
		Assert.That(FVector3.LengthSqr(gidBody(box).AngularVelocity), Is.GreaterThan(FP.Zero));
	}

	[Test]
	public void WakesSleepingBodies() {
		var box = Box(2, 0);
		Ready();
		Assert.That(box.TryUnpack<ExplosionWorld>(out var entity), Is.True);
		entity.Ref<Body>().IsAwake = false;
		Assert.That(PhysicsSleep.IsSimulated(entity.Read<Body>()), Is.False);
		Explode(radius: 3, falloff: 0, impulsePerArea: 1);
		Assert.That(PhysicsSleep.IsSimulated(gidBody(box)), Is.True);
		Assert.That(Velocity(box).X, Is.GreaterThan(FP.Zero));
	}

	[Test]
	public void IgnoresStaticBodiesSensorsAndZeroScaleShapes() {
		var staticBox = Box(2, 0, BodyType.Static);
		var sensorBody = Box(0, 2, shape: Shape.MakeBox(FVector3.Zero, Half()) with { IsSensor = true });
		var unscaled = Box(-2, 0, shape: Shape.MakeBox(FVector3.Zero, Half()) with { ExplosionScale = FP.Zero });
		Ready();
		Explode(radius: 3, falloff: 0, impulsePerArea: 1);
		Assert.Multiple(() => {
			Assert.That(Velocity(staticBox), Is.EqualTo(FVector3.Zero));
			Assert.That(Velocity(sensorBody), Is.EqualTo(FVector3.Zero));
			Assert.That(Velocity(unscaled), Is.EqualTo(FVector3.Zero));
		});
	}

	[Test]
	public void SpheresGetTheirCrossSection() {
		var sphere = Box(2, 0, shape: Shape.MakeSphere(FVector3.Zero, FP.Half));
		Ready();
		Explode(radius: 3, falloff: 0, impulsePerArea: 1);
		ref readonly var body = ref gidBody(sphere);
		// pi * 0.25 area over the sphere's mass.
		var expected = Math.PI * 0.25 * body.InvMass.ToDouble();
		Assert.That(Velocity(sphere).X.ToDouble(), Is.EqualTo(expected).Within(0.01));
	}

	private static FVector3 Half() => new(FP.Half, FP.Half, FP.Half);

	private static EntityGID Box(int x, int z, BodyType type = BodyType.Dynamic, Shape? shape = null) {
		var gid = W.NewEntity<Default>().GID;
		Assert.That(gid.TryUnpack<ExplosionWorld>(out var entity), Is.True);
		BodyOperations.CreateBody(entity, type, new FWorldTransform(new FPos(x * F.FP.One, 5 * F.FP.One, z * F.FP.One), FQuaternion.Identity));
		ShapeFactory.CreateShape(entity, shape ?? Shape.MakeBox(FVector3.Zero, Half()));
		return gid;
	}

	/// <summary>One tick so ShapeProxySystem creates the proxies, then rest every body again.</summary>
	private static void Ready() {
		NavTestSession.Step<ExplosionWorld>();
		foreach (var entity in W.Query<All<Body>>().Entities()) {
			ref var body = ref entity.Ref<Body>();
			body.LinearVelocity = FVector3.Zero;
			body.AngularVelocity = FVector3.Zero;
		}
	}

	private static void Explode(int radius, int falloff, int impulsePerArea) {
		var def = ExplosionDef.Default;
		def.Position = new FPos(F.FP.Zero, 5 * F.FP.One, F.FP.Zero);
		def.Radius = radius.ToFP();
		def.Falloff = falloff.ToFP();
		def.ImpulsePerArea = impulsePerArea.ToFP();
		PhysicsExplosion.Explode(W.GetResource<BroadPhase>(), def);
	}

	private static ref Body gidBody(EntityGID gid) {
		Assert.That(gid.TryUnpack<ExplosionWorld>(out var entity), Is.True);
		return ref entity.Ref<Body>();
	}

	private static FVector3 Velocity(EntityGID gid) => gidBody(gid).LinearVelocity;
}
