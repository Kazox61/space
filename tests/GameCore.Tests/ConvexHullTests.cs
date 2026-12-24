using FFS.Libraries.StaticEcs;
using Fixed;
using Fixed32;
using NUnit.Framework;
using Shenanicode.Rollback;
using static Space.GameCore.Core<Space.GameCore.Tests.ConvexWorld>;

namespace Space.GameCore.Tests;

public struct ConvexWorld : IWorldType, ISessionType;

[TestFixture]
public sealed class ConvexHullBuilderTests {
	[Test]
	public void CubeCornersGiveSixQuadsAndTheMassOfABox([Values(0.05, 0.5, 3.0, 25.0)] double size, [Values] bool rotated) {
		var half = Real(size);
		var rotation = rotated ? Rotation(0.3, 0.5, 0.2) : FQuaternion.Identity;
		var center = new FVector3(Real(0.25 * size), Real(-0.1 * size), FP.Zero);
		var box = Hull.MakeBox(new FVector3(half, half / 2, half), center, rotation);
		var points = box.GetCorners().Concat([center, box.GetCorners()[0]]).ToArray();
		var hull = ConvexHull.Create(points);
		Assert.Multiple(() => {
			Assert.That(hull.Points.Length, Is.EqualTo(8));
			Assert.That(hull.Normals.Length, Is.EqualTo(6));
			Assert.That(hull.Edges.Length, Is.EqualTo(12));
			Assert.That(hull.InnerRadius.ToDouble(), Is.EqualTo(size / 2).Within(0.004 + 0.001 * size));
			Assert.That(FVector3.Distance(hull.Centroid, center).ToDouble(), Is.LessThan(0.001 + 0.001 * size));
		});
		if (size > 4) {
			return;
		}
		var expected = Hull.ComputeMass(box, FP.One);
		var actual = hull.ComputeMass(FP.One);
		var tolerance = 0.0005 + 0.005 * expected.Mass.ToDouble() * Math.Max(1, size * size);
		Assert.Multiple(() => {
			Assert.That(actual.Mass.ToDouble(), Is.EqualTo(expected.Mass.ToDouble()).Within(tolerance));
			foreach (var axis in new[] { FVector3.Right, FVector3.Up, FVector3.Forward }) {
				Assert.That(FVector3.Distance(actual.Inertia * axis, expected.Inertia * axis).ToDouble(), Is.LessThan(2 * tolerance));
			}
		});
	}

	[Test]
	public void RandomCloudsGiveClosedConvexSolids([Range(0, 59)] int seed) {
		var random = new Random(seed);
		var scale = new[] { 0.1, 1, 4, 35 }[seed % 4];
		var points = Enumerable.Range(0, 4 + seed % 14)
			.Select(_ => new FVector3(Real(scale * (random.NextDouble() * 2 - 1)), Real(scale * (random.NextDouble() * 2 - 1)), Real(scale * (random.NextDouble() * 2 - 1))))
			.ToArray();
		ConvexHull hull;
		try {
			hull = ConvexHull.Create(points);
		} catch (ArgumentException error) when (error.Message.Contains("too thin")) {
			Assert.Ignore("sliver");
			return;
		}
		var shuffled = points.ToArray();
		random.Shuffle(shuffled);
		Assert.That(ConvexHull.Create(shuffled), Is.SameAs(hull), "input order does not matter");
		Assert.That(hull.Points.Length - hull.Edges.Length + hull.Normals.Length, Is.EqualTo(2), "Euler's formula");
		foreach (var edge in hull.Edges) {
			Assert.That(edge.FaceB, Is.GreaterThanOrEqualTo(0), "every edge joins two faces");
		}
		for (var face = 0; face < hull.Normals.Length; face++) {
			Assert.That(FVector3.Length(hull.Normals[face]).ToDouble(), Is.EqualTo(1).Within(0.001));
			foreach (var point in points) {
				Assert.That((FVector3.Dot(hull.Normals[face], point) - hull.Offsets[face]).ToDouble(), Is.LessThan(0.004), "contains every input point");
			}
		}
	}

	[Test]
	public void RoundedPrismKeepsFlatCaps() {
		var hull = ConvexHull.Create(Cylinder(12, 1, 0.5));
		Assert.That((hull.Points.Length, hull.Normals.Length, hull.Edges.Length), Is.EqualTo((24, 14, 36)));
	}

	[Test]
	public void UnusableInputIsRejected() {
		Assert.Multiple(() => {
			Assert.That(() => ConvexHull.Create([FVector3.Zero, FVector3.Up, FVector3.Right]), Throws.ArgumentException);
			Assert.That(() => ConvexHull.Create([FVector3.Zero, FVector3.Up, FVector3.Right, FVector3.Up + FVector3.Right]), Throws.ArgumentException, "flat");
			Assert.That(() => ConvexHull.Create([FVector3.Zero, FVector3.Up, FVector3.Up * 2, FVector3.Up * 3]), Throws.ArgumentException, "line");
			Assert.That(() => ConvexHull.Create(Cylinder(24, 5, 1)), Throws.ArgumentException, "too many corners");
			Assert.That(() => ConvexHull.Create([FVector3.Zero, FVector3.Up * 100, FVector3.Right, FVector3.Forward]), Throws.InstanceOf<ArgumentOutOfRangeException>());
			Assert.That(() => ConvexHull.Get(12345), Throws.InvalidOperationException);
		});
	}

	internal static FVector3[] Cylinder(int sides, double radius, double halfHeight) => Enumerable.Range(0, sides).SelectMany(i => {
		var angle = 2 * Math.PI * i / sides;
		var x = Real(radius * Math.Cos(angle));
		var z = Real(radius * Math.Sin(angle));
		return new[] { new FVector3(x, Real(halfHeight), z), new FVector3(x, Real(-halfHeight), z) };
	}).ToArray();

	internal static FP Real(double value) => FP.FromRaw((int)Math.Round(value * 65536));

	internal static FQuaternion Rotation(double x, double y, double z) => FQuaternion.Normalize(new FQuaternion(Real(x), Real(y), Real(z), FP.One));
}

/// <summary>Convex hulls in the narrow phase and in a running world. Boxes built as hulls check against the box code.</summary>
[TestFixture, NonParallelizable]
public sealed class ConvexCollisionTests {
	[Test]
	public void BoxesAsHullsCollideLikeBoxes([Range(0, 7)] int seed, [Values(ShapeType.Sphere, ShapeType.Capsule)] ShapeType otherType) {
		var random = new Random(seed);
		double U(double a, double b) => a + random.NextDouble() * (b - a);
		var touching = 0;
		for (var i = 0; i < 300; i++) {
			var box = Shape.MakeBox(FVector3.Zero, new FVector3(Real(U(.2, 1)), Real(U(.2, 1)), Real(U(.2, 1))));
			var hull = Shape.MakeConvex(ConvexHull.Create(box.HullShape.GetCorners()));
			var other = otherType switch {
				ShapeType.Sphere => Shape.MakeSphere(FVector3.Zero, Real(U(.1, .6))),
				_ => Shape.MakeCapsule(new FVector3(FP.Zero, Real(-.4), FP.Zero), new FVector3(FP.Zero, Real(.4), FP.Zero), Real(U(.1, .4))),
			};
			var xfA = new FWorldTransform(FPos.FromLocal(new FVector3(FP.One, FP.One, FP.One)), ConvexHullBuilderTests.Rotation(U(-1, 1), U(-1, 1), U(-1, 1)));
			var xfB = new FWorldTransform(FPos.FromLocal(new FVector3(Real(1 + U(-1.2, 1.2)), Real(1 + U(-1.2, 1.2)), Real(1 + U(-1.2, 1.2)))), ConvexHullBuilderTests.Rotation(U(-1, 1), U(-1, 1), U(-1, 1)));
			var expected = Manifold.Collide(box, xfA, other, xfB);
			Check(expected, Manifold.Collide(hull, xfA, other, xfB), $"hull first, case {i}");
			Check(Manifold.Collide(other, xfB, box, xfA), Manifold.Collide(other, xfB, hull, xfA), $"hull second, case {i}");
			touching += expected.PointCount > 0 ? 1 : 0;
		}
		Assert.That(touching, Is.GreaterThan(50), "the poses overlap often enough to test something");
	}

	/// <summary>
	/// Compares with the exact separating axis search in floating point. Face contacts are preferred for
	/// stability, so a face may win over a slightly better edge, but only when its points are as shallow.
	/// </summary>
	[Test]
	public void PairsSeparateAlongNearlyTheBestAxis([Range(0, 7)] int seed, [Values("hulls", "mixed", "boxes", "box on a floor")] string kind) {
		var random = new Random(seed);
		double U(double a, double b) => a + random.NextDouble() * (b - a);
		var hulls = new[] {
			ConvexHull.Create(Wedge(1.2, .7, .5)),
			ConvexHull.Create([V(.6, .6, .6), V(.6, -.6, -.6), V(-.6, .6, -.6), V(-.6, -.6, .6)]),
			ConvexHull.Create(ConvexHullBuilderTests.Cylinder(8, .5, .4)),
			ConvexHull.Create(Hull.MakeBox(V(.3, .6, .9), FVector3.Zero).GetCorners()),
		};
		var touching = 0;
		for (var i = 0; i < 300; i++) {
			var hullB = hulls[random.Next(hulls.Length)];
			var a = Shape.MakeConvex(hulls[random.Next(hulls.Length)]);
			var b = Shape.MakeConvex(hullB);
			var box = Shape.MakeBox(FVector3.Zero, V(U(.2, 1), U(.2, 1), U(.2, 1)));
			var offset = V(U(-1.2, 1.2), U(-1.2, 1.2), U(-1.2, 1.2));
			var rotationA = ConvexHullBuilderTests.Rotation(U(-1, 1), U(-1, 1), U(-1, 1));
			if (kind == "mixed") {
				(a, b) = i % 2 == 0 ? (a, box) : (box, b);
			} else if (kind != "hulls") {
				b = box;
				a = Shape.MakeBox(FVector3.Zero, V(U(.2, 1), U(.2, 1), U(.2, 1)));
			}
			if (kind == "box on a floor") {
				a = Shape.MakeBox(FVector3.Zero, V(20, 1, 20));
				offset = rotationA * V(20 + U(-.3, 1), 1 + U(-.3, 1), U(-15, 15));
			}
			var rotationB = ConvexHullBuilderTests.Rotation(U(-1, 1), U(-1, 1), U(-1, 1));
			var manifold = Manifold.Collide(a, new FWorldTransform(FPos.Zero, rotationA), b, new FWorldTransform(FPos.FromLocal(offset), rotationB));

			var solidA = Solid(a, rotationA, FVector3.Zero);
			var solidB = Solid(b, rotationB, offset);
			var axes = solidA.Normals.Concat(solidB.Normals.Select(n => -n))
				.Concat(solidA.Edges.SelectMany(u => solidB.Edges.Select(v => System.Numerics.Vector3.Cross(u, v)))
					.Where(c => c.Length() > .01f).Select(System.Numerics.Vector3.Normalize).SelectMany(n => new[] { n, -n }));
			double Separation(System.Numerics.Vector3 n) =>
				solidB.Points.Min(p => System.Numerics.Vector3.Dot(n, p)) - solidA.Points.Max(p => System.Numerics.Vector3.Dot(n, p));
			var best = axes.Max(Separation);
			if (manifold.PointCount == 0) {
				Assert.That(best, Is.GreaterThan(-.005), $"case {i} lost its contact");
				continue;
			}
			touching++;
			Assert.That(best, Is.LessThan(.022), $"case {i} is apart");
			Assert.That(manifold.MinSeparation().ToDouble(), Is.GreaterThan(best - .02 - .15 * Math.Abs(best)), $"case {i} is not pushed too far");
			if (manifold.PointCount == 1) {
				Assert.That(Separation(Float(rotationA * manifold.Normal)), Is.EqualTo(best).Within(.02 + .15 * Math.Abs(best)), $"case {i} edge normal");
			}
		}
		Assert.That(touching, Is.GreaterThan(50));
	}

	/// <summary>Six entries once had their faces swapped, which hid half of all edge contacts between boxes.</summary>
	[Test]
	public void BoxEdgesRunCounterClockwiseAroundTheirFirstFace() {
		foreach (var edge in Hull.Edges) {
			Assert.That(Follows(edge.FaceA, edge.V0, edge.V1) && Follows(edge.FaceB, edge.V1, edge.V0), Is.True, $"edge {edge.V0}-{edge.V1}");
		}

		static bool Follows(int face, int from, int to) {
			var f = Hull.Faces[face];
			int[] loop = [f.V0, f.V1, f.V2, f.V3];
			return loop[(Array.IndexOf(loop, from) + 1) % 4] == to;
		}
	}

	private static System.Numerics.Vector3 Float(FVector3 v) => new((float)v.X.ToDouble(), (float)v.Y.ToDouble(), (float)v.Z.ToDouble());

	private static (System.Numerics.Vector3[] Points, System.Numerics.Vector3[] Normals, System.Numerics.Vector3[] Edges) Solid(Shape shape, FQuaternion rotation, FVector3 offset) {
		var hull = shape.Type == ShapeType.Convex ? shape.Convex : ConvexHull.Create(shape.HullShape.GetCorners());
		var points = hull.Points.ToArray().Select(p => Float(rotation * p) + Float(offset)).ToArray();
		return (points, hull.Normals.ToArray().Select(n => Float(rotation * n)).ToArray(),
			hull.Edges.ToArray().Select(e => System.Numerics.Vector3.Normalize(points[e.V1] - points[e.V0])).ToArray());
	}

	private static void Check(Manifold expected, Manifold actual, string message) {
		if (expected.PointCount == 0 || actual.PointCount == 0) {
			// Rounding may decide differently right at the speculative distance or at the end of an edge.
			var other = expected.PointCount > 0 ? expected : actual;
			Assert.That(other.PointCount == 0 || other.MinSeparation() > -B3Config.LinearSlop, Is.True, message + ": only one touches");
			return;
		}
		Assert.That((actual.MinSeparation() - expected.MinSeparation()).ToDouble(), Is.EqualTo(0).Within(0.012 + 0.12 * Math.Abs(expected.MinSeparation().ToDouble())), message + ": depth");
	}

	[SetUp]
	public void SetUp() => NavTestSession.CreateWorld<ConvexWorld>(new LevelData([]));

	[TearDown]
	public void TearDown() => NavTestSession.DestroyIfCreated<ConvexWorld>();

	private static FVector3[] Wedge(double length, double height, double halfWidth) => [
		V(0, 0, -halfWidth), V(length, 0, -halfWidth), V(length, height, -halfWidth),
		V(0, 0, halfWidth), V(length, 0, halfWidth), V(length, height, halfWidth),
	];

	[TestCase("box")]
	[TestCase("cylinder")]
	[TestCase("tetrahedron")]
	[TestCase("wedge")]
	[TestCase("rock")]
	public void HullsComeToRestOnBoxAndHullFloors(string kind) {
		FVector3[] points = kind switch {
			"box" => Hull.MakeBox(V(.5, .5, .5), FVector3.Zero).GetCorners(),
			"cylinder" => ConvexHullBuilderTests.Cylinder(12, .5, .4),
			"tetrahedron" => [V(.6, .6, .6), V(.6, -.6, -.6), V(-.6, .6, -.6), V(-.6, -.6, .6)],
			"wedge" => Wedge(1.2, .7, .5),
			_ => [.. Enumerable.Range(0, 20).Select(i => {
				var random = new Random(i);
				var d = V(random.NextDouble() * 2 - 1, random.NextDouble() * 2 - 1, random.NextDouble() * 2 - 1);
				return Real(.6) * FVector3.Normalize(d);
			})],
		};
		Create(BodyType.Static, 0, -1, Shape.MakeBox(FVector3.Zero, V(20, 1, 20)));
		Create(BodyType.Static, 50, -1, Shape.MakeConvex(ConvexHull.Create(Hull.MakeBox(V(20, 1, 20), FVector3.Zero).GetCorners())));
		var hull = ConvexHull.Create(points);
		var bodies = new[] { 0.0, 50.0 }.Select(x => {
			var body = Create(BodyType.Dynamic, x, 2, Shape.MakeConvex(hull), ConvexHullBuilderTests.Rotation(.4, .2, .7));
			BodyOperations.SetAngularVelocity(body, V(1, 2, 1));
			return body;
		}).ToArray();
		Step(600);
		foreach (var body in bodies) {
			var lowest = hull.Points.ToArray().Min(p => Y(FWorldTransform.TransformPoint(body.Read<Body>().Transform, p)));
			Assert.Multiple(() => {
				Assert.That(lowest, Is.EqualTo(0).Within(0.02), "lies on the floor");
				Assert.That(body.Read<Body>().IsAwake, Is.False, "falls asleep");
			});
		}
	}

	[Test]
	public void HullStacksStand() {
		Create(BodyType.Static, 0, -1, Shape.MakeBox(FVector3.Zero, V(20, 1, 20)));
		var shape = Shape.MakeConvex(ConvexHull.Create(ConvexHullBuilderTests.Cylinder(10, .5, .25)));
		var bodies = Enumerable.Range(0, 6).Select(i => Create(BodyType.Dynamic, 0, .25 + .5 * i, shape)).ToArray();
		Step(600);
		for (var i = 0; i < bodies.Length; i++) {
			Assert.That(Y(bodies[i].Read<Body>().Transform.Position), Is.EqualTo(.25 + .5 * i).Within(.03), $"disc {i}");
		}
	}

	[Test]
	public void BodiesSlideDownASmoothRampAndHoldOnARoughOne([Values("box", "hull", "capsule")] string kind, [Values] bool smooth) {
		// Rises towards +X at about 30 degrees.
		var ramp = Shape.MakeConvex(ConvexHull.Create(Wedge(10, 5.7735, 3)));
		ramp.Material.Friction = smooth ? FP.Zero : FP.One;
		Create(BodyType.Static, 0, 0, ramp);
		var shape = kind switch {
			"box" => Shape.MakeBox(FVector3.Zero, V(.3, .3, .3)),
			"hull" => Shape.MakeConvex(ConvexHull.Create(Hull.MakeBox(V(.3, .3, .3), FVector3.Zero).GetCorners())),
			_ => Shape.MakeCapsule(V(-.3, 0, 0), V(.3, 0, 0), Real(.3)),
		};
		shape.Material.Friction = smooth ? FP.Zero : FP.One;
		var tilt = FQuaternion.Normalize(new FQuaternion(FP.Zero, FP.Zero, Real(Math.Sin(Math.PI / 12)), Real(Math.Cos(Math.PI / 12))));
		var body = Create(BodyType.Dynamic, 7 - .3 * .5, 7 * .57735 + .3 * .866, shape, tilt);
		W.GetResource<PhysicsWorld>().Gravity = V(0, -10, 0);
		Step(60);
		var velocity = body.Read<Body>().LinearVelocity;
		var speed = FVector3.Length(velocity).ToDouble();
		// Free sliding for one second: g * sin(30).
		Assert.That(speed, Is.EqualTo(smooth ? 5 : 0).Within(.15));
	}

	[Test]
	public void FastBodiesAndBulletsStopAtHulls([Values(20.0, 60.0)] double speed, [Values] bool bullet) {
		Create(BodyType.Static, 3, 0, Shape.MakeConvex(ConvexHull.Create(Hull.MakeBox(V(.05, 2, 2), FVector3.Zero).GetCorners())));
		var mover = Create(BodyType.Dynamic, 0, 0, Shape.MakeConvex(ConvexHull.Create([V(.15, 0, 0), V(-.1, .1, .1), V(-.1, -.1, .1), V(-.1, 0, -.15)])));
		W.GetResource<PhysicsWorld>().Gravity = FVector3.Zero;
		BodyOperations.SetBullet(mover, bullet);
		BodyOperations.SetLinearVelocity(mover, V(speed, 0, 0));
		for (var i = 0; i < 60; i++) {
			Step(1);
			Assert.That(mover.Read<Body>().Transform.Position.X.To32().ToDouble(), Is.LessThan(2.95));
		}
	}

	[Test]
	public void QueriesHitTheHullSurface() {
		Create(BodyType.Static, 0, 0, Shape.MakeConvex(ConvexHull.Create(Wedge(4, 2, 2))));
		Step(1);
		var broadPhase = W.GetResource<BroadPhase>();
		Assert.That(PhysicsQueries.CastRayClosest(broadPhase, FPos.FromLocal(V(2, 5, 0)), V(0, -10, 0), Filter.Default, out var ray), Is.True);
		Assert.That(PhysicsQueries.CastShapeClosest(broadPhase, new FWorldTransform(FPos.FromLocal(V(2, 5, 0)), FQuaternion.Identity),
			ShapeProxy.MakePoint(FVector3.Zero, Real(.5)), V(0, -10, 0), Filter.Default, QuerySensorMode.Exclude, out var cast), Is.True);
		Assert.Multiple(() => {
			Assert.That(Y(ray.Point), Is.EqualTo(1).Within(.005));
			Assert.That(ray.Normal.Y.ToDouble(), Is.EqualTo(2 / Math.Sqrt(5)).Within(.002));
			// A ball of radius .5 touches the slope when its centre is .5 / cos(slope) above it.
			Assert.That(5 - 10 * cast.Fraction.ToDouble(), Is.EqualTo(1 + .5 * Math.Sqrt(5) / 2).Within(.02));
			Assert.That(PhysicsQueries.CastRayClosest(broadPhase, FPos.FromLocal(V(-1, 5, 0)), V(0, -10, 0), Filter.Default, out _), Is.False);
			Assert.That(PhysicsQueries.CastRayClosest(broadPhase, FPos.FromLocal(V(1, 1, 0)), V(0, 10, 0), Filter.Default, out _), Is.False, "starts above the slope");
		});
	}

	[Test]
	public void ReplayWithHullsIsIdentical() {
		Create(BodyType.Static, 0, 0, Shape.MakeConvex(ConvexHull.Create(Wedge(10, 4, 5))));
		var shape = Shape.MakeConvex(ConvexHull.Create(ConvexHullBuilderTests.Cylinder(8, .4, .3)));
		for (var i = 0; i < 6; i++) {
			Create(BodyType.Dynamic, 3 + i, 5 + .3 * i, shape, ConvexHullBuilderTests.Rotation(.1 * i, .3, .2));
		}
		StepPhysics(20);
		var writer = NavTestSession.SnapshotWriter<ConvexWorld>();
		var snapshot = W.Serializer.CreateWorldSnapshot();
		StepPhysics(120);
		var expected = NavTestSession.WorldHash<ConvexWorld>(ref writer);
		W.Serializer.LoadWorldSnapshot(snapshot, hardReset: true);
		StepPhysics(120);
		Assert.That(NavTestSession.WorldHash<ConvexWorld>(ref writer), Is.EqualTo(expected));
	}

	[Test]
	public void ExplosionAreaMatchesABox() {
		var box = Shape.MakeBox(FVector3.Zero, V(.5, 1, .25));
		var hull = Shape.MakeConvex(ConvexHull.Create(box.HullShape.GetCorners()));
		foreach (var direction in new[] { V(1, 0, 0), V(0, -1, 0), FVector3.Normalize(V(1, 2, -1)) }) {
			Assert.That(PhysicsExplosion.ProjectedArea(hull, direction).ToDouble(), Is.EqualTo(PhysicsExplosion.ProjectedArea(box, direction).ToDouble()).Within(.005));
		}
	}

	private static void Step(int ticks) {
		for (var i = 0; i < ticks; i++) {
			NavTestSession.Step<ConvexWorld>();
		}
	}

	private static void StepPhysics(int ticks) {
		for (var i = 0; i < ticks; i++) {
			W.Tick();
			new ShapeProxySystem().Update();
			new ContactSystem().Update();
			new ContactSolverSystem().Update();
		}
	}

	private static FP Real(double value) => ConvexHullBuilderTests.Real(value);

	private static FVector3 V(double x, double y, double z) => new(Real(x), Real(y), Real(z));

	private static double Y(FPos position) => Fixed64.FConversions.ToDouble(position.Y);

	private static W.Entity Create(BodyType type, double x, double y, Shape shape, FQuaternion? rotation = null) {
		var entity = W.NewEntity<Default>();
		BodyOperations.CreateBody(entity, type, new FWorldTransform(FPos.FromLocal(V(x, y, 0)), rotation ?? FQuaternion.Identity));
		ShapeFactory.CreateShape(entity, shape);
		return entity;
	}
}
