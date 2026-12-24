using FFS.Libraries.StaticEcs;
using Fixed;
using Fixed32;
using NUnit.Framework;
using Shenanicode.Rollback;
using static Space.GameCore.Core<Space.GameCore.Tests.SolverEdgeCaseWorld>;

namespace Space.GameCore.Tests;

public struct SolverEdgeCaseWorld : IWorldType, ISessionType;

/// <summary>Fixed-point range and box3d parity cases in the contact solver, CCD and explosions.</summary>
[TestFixture, NonParallelizable]
public sealed class SolverEdgeCaseTests {
	[SetUp]
	public void SetUp() => NavTestSession.CreateWorld<SolverEdgeCaseWorld>(new LevelData([]));

	[TearDown]
	public void TearDown() => NavTestSession.DestroyIfCreated<SolverEdgeCaseWorld>();

	// Below roughly 14 g the effective-mass determinant used to wrap in Q16.16 and friction added energy.
	[TestCase(0.4, 0.02)]
	[TestCase(0.3, 0.05)]
	[TestCase(0.17, 0.35)]
	[TestCase(0.5, 1.0)]
	[TestCase(2.4, 2.0)]
	public void FrictionStopsASlidingBoxOfAnyMass(double halfExtent, double density) {
		Floor();
		var box = Create(BodyType.Dynamic, 0, halfExtent, Box(halfExtent, density));
		BodyOperations.SetLinearVelocity(box, Vector(5, 0));
		var maximumSpeed = 0.0;
		for (var tick = 0; tick < 180; tick++) {
			Step();
			maximumSpeed = Math.Max(maximumSpeed, FVector3.Length(box.Read<Body>().LinearVelocity).ToDouble());
		}
		Assert.Multiple(() => {
			Assert.That(maximumSpeed, Is.LessThan(5.01), "friction never adds speed");
			Assert.That(FVector3.Length(box.Read<Body>().LinearVelocity).ToDouble(), Is.LessThan(0.05), "the box stops");
			// v^2 / (2 * mu * g) = 25 / 12
			Assert.That(X(box), Is.EqualTo(25.0 / 12.0).Within(0.15), "stopping distance");
		});
	}

	[Test]
	public void FrictionBetweenTwoLightBoxesKeepsThemStacked() {
		Floor();
		var lower = Create(BodyType.Dynamic, 0, 0.15, Box(0.15, 1));
		var upper = Create(BodyType.Dynamic, 0, 0.45, Box(0.15, 1));
		BodyOperations.SetLinearVelocity(upper, Vector(0.5, 0));
		Step(300);
		Assert.That(Fixed64.FConversions.ToDouble(upper.Read<Body>().Transform.Position.Y
			- lower.Read<Body>().Transform.Position.Y), Is.EqualTo(0.3).Within(0.02));
	}

	// 200^2 and 500^2 wrap negative in Q16.16, 300^2 wraps to a positive value.
	[TestCase(100)]
	[TestCase(200)]
	[TestCase(-300)]
	[TestCase(500)]
	public void SolverClampsSpeedsWhoseSquareOverflows(double speed) {
		var ball = Create(BodyType.Dynamic, 0, 0, Ball(0.5));
		ball.Ref<Body>().LinearVelocity = Vector(speed, 0);
		Step();
		var maximum = W.GetResource<PhysicsWorld>().MaximumLinearSpeed.ToDouble();
		Assert.That(ball.Read<Body>().LinearVelocity.X.ToDouble(), Is.EqualTo(Math.Sign(speed) * maximum).Within(0.1));
	}

	[TestCase(200)]
	[TestCase(-500)]
	public void SolverClampsSpinsWhoseSquareOverflows(double speed) {
		var ball = Create(BodyType.Dynamic, 0, 0, Ball(0.5));
		ball.Ref<Body>().AngularVelocity = Vector(speed, 0);
		Step();
		var maximum = BodyOperations.MaximumAngularSpeed(ball.Read<Body>()).ToDouble();
		Assert.That(ball.Read<Body>().AngularVelocity.X.ToDouble(), Is.EqualTo(Math.Sign(speed) * maximum).Within(0.1));
	}

	[TestCase(1000)]
	[TestCase(32000)]
	[TestCase(-32000)]
	public void ExtremeExplosionsSaturateInTheRightDirection(int impulsePerArea) {
		var box = Create(BodyType.Dynamic, 0, 0, Box(1, 1));
		Step();
		box.Ref<Body>().LinearVelocity = FVector3.Zero;
		var def = ExplosionDef.Default;
		def.Position = new FPos(-2 * Fixed64.FP.One, Fixed64.FP.Zero, Fixed64.FP.Zero);
		def.Radius = 5.ToFP();
		def.ImpulsePerArea = impulsePerArea.ToFP();
		PhysicsExplosion.Explode(W.GetResource<BroadPhase>(), def);
		var maximum = W.GetResource<PhysicsWorld>().MaximumLinearSpeed.ToDouble();
		Assert.That(box.Read<Body>().LinearVelocity.X.ToDouble(), Is.EqualTo(Math.Sign(impulsePerArea) * maximum).Within(0.1));
	}

	[Test]
	public void ExplosionsRespectMotionLocks() {
		var box = Create(BodyType.Dynamic, 0, 0, Box(0.5, 1));
		box.Ref<Body>().MotionLocks = new MotionLocks { LinearX = true, AngularX = true, AngularY = true, AngularZ = true };
		Step();
		var def = ExplosionDef.Default;
		def.Position = new FPos(-2 * Fixed64.FP.One, Fixed64.FP.One, Fixed64.FP.Zero);
		def.Radius = 5.ToFP();
		def.ImpulsePerArea = FP.One;
		PhysicsExplosion.Explode(W.GetResource<BroadPhase>(), def);
		Assert.Multiple(() => {
			Assert.That(box.Read<Body>().LinearVelocity.X, Is.EqualTo(FP.Zero));
			Assert.That(box.Read<Body>().AngularVelocity, Is.EqualTo(FVector3.Zero));
		});
	}

	[TestCase(2.5, false, false)]
	[TestCase(5, false, false)]
	[TestCase(40, false, false)]
	[TestCase(40, false, true)]
	[TestCase(5, true, false)]
	[TestCase(40, true, false)]
	[TestCase(40, true, true)]
	public void ContinuousCollisionFollowsCollideConnected(double speed, bool collideConnected, bool bullet) {
		W.GetResource<PhysicsWorld>().Gravity = FVector3.Zero;
		var wall = Create(BodyType.Static, 3, 0, Box(0.5, 1));
		var ball = Create(BodyType.Dynamic, 0, 0, Ball(0.1));
		if (bullet) {
			BodyOperations.SetBullet(ball, true);
		}
		// A zero-stiffness spring: the joint only carries the collision rule.
		var def = DistanceJointDef.Default;
		def.Base.BodyA = wall.GID;
		def.Base.BodyB = ball.GID;
		def.Base.CollideConnected = collideConnected;
		def.EnableSpring = true;
		def.Hertz = FP.Zero;
		def.Length = 3.ToFP();
		JointOperations.CreateDistanceJoint(def);
		BodyOperations.SetLinearVelocity(ball, Vector(speed, 0));
		Step(150);
		Assert.That(X(ball), collideConnected ? Is.LessThan(2.5) : Is.GreaterThan(3.5));
	}

	private static FP Real(double value) => FP.FromRaw((int)Math.Round(value * 65536));

	private static FVector3 Vector(double x, double y) => new(Real(x), Real(y), FP.Zero);

	private static double X(W.Entity entity) => Fixed64.FConversions.ToDouble(entity.Read<Body>().Transform.Position.X);

	private static Shape Box(double halfExtent, double density) =>
		Shape.MakeBox(FVector3.Zero, new FVector3(Real(halfExtent), Real(halfExtent), Real(halfExtent))) with { Density = Real(density) };

	private static Shape Ball(double radius) => Shape.MakeSphere(FVector3.Zero, Real(radius)) with { Density = FP.One };

	private static void Floor() =>
		Create(BodyType.Static, 0, -1, Shape.MakeBox(FVector3.Zero, new FVector3(39.ToFP(), FP.One, 39.ToFP())));

	private static W.Entity Create(BodyType type, double x, double y, Shape shape) {
		var entity = W.NewEntity<Default>();
		BodyOperations.CreateBody(entity, type, new FWorldTransform(FPos.FromLocal(Vector(x, y)), FQuaternion.Identity));
		ShapeFactory.CreateShape(entity, shape);
		return entity;
	}

	private static void Step(int ticks = 1) {
		for (var tick = 0; tick < ticks; tick++) {
			NavTestSession.Step<SolverEdgeCaseWorld>();
		}
	}
}
