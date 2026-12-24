using FFS.Libraries.StaticEcs;
using Fixed;
using Fixed32;
using NUnit.Framework;
using Shenanicode.Rollback;
using static Space.GameCore.Core<Space.GameCore.Tests.ImpactWorld>;

namespace Space.GameCore.Tests;

public struct ImpactWorld : IWorldType, ISessionType;

/// <summary>What a fast impact does to a body and which events it reports.</summary>
[TestFixture, NonParallelizable]
public sealed class ImpactTests {
	private EventReceiver<ImpactWorld, ContactBeginTouchEvent> _begin;
	private EventReceiver<ImpactWorld, ContactEndTouchEvent> _end;
	private EventReceiver<ImpactWorld, ContactHitEvent> _hit;

	[SetUp]
	public void SetUp() {
		NavTestSession.CreateWorld<ImpactWorld>(new LevelData([]));
		W.GetResource<PhysicsWorld>().Gravity = FVector3.Zero;
		_begin = W.RegisterEventReceiver<ContactBeginTouchEvent>();
		_end = W.RegisterEventReceiver<ContactEndTouchEvent>();
		_hit = W.RegisterEventReceiver<ContactHitEvent>();
	}

	[TearDown]
	public void TearDown() => NavTestSession.DestroyIfCreated<ImpactWorld>();

	[Test]
	public void BouncyBodiesReboundAndReportOneTouch(
		[Values] bool box,
		[Values(2.0, 5.0, 10.0, 20.0, 40.0, 60.0)] double speed,
		[Values(0.0, 0.13, 0.37)] double start) {
		Create(BodyType.Static, 3, 0, Box(0.5, 2, 1));
		var mover = Create(BodyType.Dynamic, start, 0, box ? Box(0.15, 0.15, 1) : Ball(0.1, 1));
		BodyOperations.SetLinearVelocity(mover, Vector(speed, 0));
		var (begins, ends, hits) = Run(120);
		Assert.Multiple(() => {
			Assert.That(mover.Read<Body>().LinearVelocity.X.ToDouble(), Is.EqualTo(-speed).Within(0.06 * speed));
			Assert.That(begins, Is.EqualTo(1), "begin touch");
			Assert.That(ends, Is.EqualTo(1), "end touch");
			Assert.That(hits, Is.EqualTo(1), "hit");
		});
	}

	[Test]
	public void FastBoxesNeverPassAThinWall(
		[Values(0.0, 0.5, 1.0)] double restitution,
		[Values(15.0, 40.0, 60.0)] double speed,
		[Values(0.0, 0.3, 0.7854, 1.2)] double angle,
		[Values(0.0, 0.2, 0.45)] double start) {
		Create(BodyType.Static, 3, 0, Box(0.05, 4, restitution));
		var half = angle / 2;
		var rotation = FQuaternion.Normalize(new FQuaternion(Real(Math.Sin(half) * 0.6), FP.Zero, Real(Math.Sin(half) * 0.8), Real(Math.Cos(half))));
		var mover = Create(BodyType.Dynamic, start, 0, Box(0.15, 0.15, restitution), rotation);
		BodyOperations.SetLinearVelocity(mover, Vector(speed, 0));
		BodyOperations.SetAngularVelocity(mover, new FVector3(FP.Zero, FP.One, 3.ToFP()));
		var furthest = double.MinValue;
		var begins = 0;
		for (var tick = 0; tick < 90; tick++) {
			begins += Run(1).Begins;
			furthest = Math.Max(furthest, X(mover));
		}
		Assert.Multiple(() => {
			Assert.That(furthest, Is.LessThan(2.95), "stays in front of the wall");
			Assert.That(begins, Is.GreaterThanOrEqualTo(1), "reports the impact");
		});
	}

	[TestCase(false, 40)]
	[TestCase(true, 40)]
	[TestCase(true, 60)]
	public void FastDynamicBulletsPushWhatTheyHit(bool box, double speed) {
		var target = Create(BodyType.Dynamic, 3, 0, Box(0.5, 0.5, 0));
		var bullet = Create(BodyType.Dynamic, 0.13, 0, box ? Box(0.15, 0.15, 0) : Ball(0.2, 0));
		BodyOperations.SetBullet(bullet, true);
		BodyOperations.SetLinearVelocity(bullet, Vector(speed, 0));
		var momentum = Momentum(bullet);
		Run(30);
		Assert.Multiple(() => {
			Assert.That(target.Read<Body>().LinearVelocity.X, Is.GreaterThan(FP.Zero));
			Assert.That(Momentum(bullet) + Momentum(target), Is.EqualTo(momentum).Within(0.03 * momentum), "momentum is conserved");
		});
	}

	[Test]
	public void KinematicBulletsStillStopAtTheImpact() {
		Create(BodyType.Static, 3, 0, Box(0.5, 2, 1));
		var bullet = Create(BodyType.Kinematic, 0, 0, Ball(0.1, 1));
		BodyOperations.SetBullet(bullet, true);
		BodyOperations.SetLinearVelocity(bullet, Vector(40, 0));
		Run(60);
		Assert.That(X(bullet), Is.LessThan(2.5));
	}

	[Test]
	public void RestingBodiesDoNotFlickerTouchEvents([Values] bool box) {
		W.GetResource<PhysicsWorld>().Gravity = new FVector3(FP.Zero, -10.ToFP(), FP.Zero);
		Create(BodyType.Static, 0, -1, Shape.MakeBox(FVector3.Zero, new FVector3(20.ToFP(), FP.One, 20.ToFP())));
		for (var i = 0; i < 3; i++) {
			var body = Create(BodyType.Dynamic, box ? 0 : 2 * i, box ? 0.5 + i : 0.5, box ? Box(0.5, 0.5, 0) : Ball(0.5, 0));
			BodyOperations.SetSleepEnabled(body, false);
		}
		var (begins, ends, _) = Run(300);
		Assert.Multiple(() => {
			Assert.That(begins, Is.EqualTo(3), "one touch per contact");
			Assert.That(ends, Is.Zero);
		});
	}

	[Test]
	public void ReplayFromAnyImpactTickIsIdentical() {
		Create(BodyType.Static, 3, 0, Box(0.5, 2, 1));
		var mover = Create(BodyType.Dynamic, 0.13, 0, Box(0.15, 0.15, 1));
		BodyOperations.SetLinearVelocity(mover, Vector(40, 0));
		const int ticks = 12;
		var snapshots = new byte[ticks][];
		var hashes = new ulong[ticks];
		var impactTicks = 0;
		var writer = NavTestSession.SnapshotWriter<ImpactWorld>();
		for (var tick = 0; tick < ticks; tick++) {
			snapshots[tick] = W.Serializer.CreateWorldSnapshot();
			StepPhysics();
			hashes[tick] = NavTestSession.WorldHash<ImpactWorld>(ref writer);
			impactTicks += mover.Read<Body>().HadTimeOfImpact ? 1 : 0;
		}
		Assert.That(impactTicks, Is.EqualTo(1), "the replay covers a continuous impact");
		for (var from = 0; from < ticks; from++) {
			W.Serializer.LoadWorldSnapshot(snapshots[from], hardReset: true);
			for (var tick = from; tick < ticks; tick++) {
				StepPhysics();
				Assert.That(NavTestSession.WorldHash<ImpactWorld>(ref writer), Is.EqualTo(hashes[tick]), $"from {from}, tick {tick}");
			}
		}
	}

	private static void StepPhysics() {
		W.Tick();
		new ShapeProxySystem().Update();
		new ContactSystem().Update();
		new ContactSolverSystem().Update();
	}

	private (int Begins, int Ends, int Hits) Run(int ticks) {
		int begins = 0, ends = 0, hits = 0;
		for (var tick = 0; tick < ticks; tick++) {
			NavTestSession.Step<ImpactWorld>();
			foreach (var _ in _begin) {
				begins++;
			}
			foreach (var _ in _end) {
				ends++;
			}
			foreach (var _ in _hit) {
				hits++;
			}
		}
		return (begins, ends, hits);
	}

	private static double Momentum(W.Entity entity) => entity.Read<Body>().Mass.ToDouble() * entity.Read<Body>().LinearVelocity.X.ToDouble();

	private static FP Real(double value) => FP.FromRaw((int)Math.Round(value * 65536));

	private static FVector3 Vector(double x, double y) => new(Real(x), Real(y), FP.Zero);

	private static double X(W.Entity entity) => Fixed64.FConversions.ToDouble(entity.Read<Body>().Transform.Position.X);

	private static Shape Box(double halfX, double halfYz, double restitution) =>
		Eventful(Shape.MakeBox(FVector3.Zero, new FVector3(Real(halfX), Real(halfYz), Real(halfYz))), restitution);

	private static Shape Ball(double radius, double restitution) => Eventful(Shape.MakeSphere(FVector3.Zero, Real(radius)), restitution);

	private static Shape Eventful(Shape shape, double restitution) {
		shape.Density = FP.One;
		shape.Material.Restitution = Real(restitution);
		shape.EnableContactEvents = true;
		shape.EnableHitEvents = true;
		return shape;
	}

	private static W.Entity Create(BodyType type, double x, double y, Shape shape, FQuaternion? rotation = null) {
		var entity = W.NewEntity<Default>();
		BodyOperations.CreateBody(entity, type, new FWorldTransform(FPos.FromLocal(Vector(x, y)), rotation ?? FQuaternion.Identity));
		ShapeFactory.CreateShape(entity, shape);
		return entity;
	}
}
