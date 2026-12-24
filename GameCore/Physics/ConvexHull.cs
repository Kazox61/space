using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Fixed;
using Fixed32;
using FP64 = Fixed64.FP;

namespace Space.GameCore;

/// <summary>
/// How a convex polytope's faces and edges connect, by index only. Face f's corners are
/// <c>LoopVertices[FaceStarts[f]..FaceStarts[f + 1]]</c>, counter-clockwise seen from outside;
/// <c>LoopEdges[i]</c> is the edge from corner i to the next corner of the same face.
/// </summary>
internal sealed class ConvexTopology {
	public readonly int[] FaceStarts;
	public readonly int[] LoopVertices;
	public readonly int[] LoopEdges;
	public readonly HullEdge[] Edges;

	public int FaceCount => FaceStarts.Length - 1;

	public static readonly ConvexTopology Box = new(Hull.Faces.ToArray().Select(static f => new[] { f.V0, f.V1, f.V2, f.V3 }).ToArray());

	public ConvexTopology(int[][] loops) {
		FaceStarts = new int[loops.Length + 1];
		LoopVertices = loops.SelectMany(static loop => loop).ToArray();
		LoopEdges = new int[LoopVertices.Length];
		var edges = new List<HullEdge>();
		var halfEdges = new Dictionary<(int, int), (int Edge, int Face)>();
		for (var face = 0; face < loops.Length; face++) {
			var loop = loops[face];
			var start = FaceStarts[face];
			FaceStarts[face + 1] = start + loop.Length;
			for (var i = 0; i < loop.Length; i++) {
				var from = loop[i];
				var to = loop[(i + 1) % loop.Length];
				if (halfEdges.TryGetValue((to, from), out var twin)) {
					edges[twin.Edge] = new HullEdge(to, from, twin.Face, face);
					LoopEdges[start + i] = twin.Edge;
				} else {
					halfEdges.Add((from, to), (edges.Count, face));
					LoopEdges[start + i] = edges.Count;
					edges.Add(new HullEdge(from, to, face, -1));
				}
			}
		}
		Edges = edges.ToArray();
	}
}

/// <summary>
/// Immutable convex polytope (box3d's b3HullData), for ramps, wedges and rocks. Boxes keep the cheaper
/// <see cref="Hull"/>. A <see cref="Shape"/> stores only <see cref="Id"/>, so the geometry never enters a
/// snapshot: whoever loads a snapshot must have created the same hulls, normally by loading the same level.
/// The builder runs on exact integers, so equal points give an equal hull on every machine.
/// </summary>
public sealed class ConvexHull {
	/// <summary>Limits the cost of one contact, which grows with the product of both shapes' edge counts.</summary>
	public const int MaxVertices = 32;
	/// <summary>Euler's formula: a polytope with V vertices has at most 2V - 4 faces.</summary>
	internal const int MaxFaces = 2 * MaxVertices - 4;
	public const int MaxInputPoints = 256;
	/// <summary>The builder's own coordinate limit, which keeps its integer products inside Int128.</summary>
	private const int MaxCoordinate = 64 << 16;

	private static readonly ConcurrentDictionary<ulong, ConvexHull> Registry = new();

	private readonly FVector3[] _points;
	private readonly FVector3[] _normals;
	private readonly FP[] _offsets;
	private readonly FP[] _areas;
	private readonly FP64 _volume;
	/// <summary>Inertia about the centroid, divided by the mass.</summary>
	private readonly Fixed64.FMatrix3 _unitInertia;

	/// <summary>Content hash of <see cref="Points"/>; never zero.</summary>
	public ulong Id { get; }
	public ReadOnlySpan<FVector3> Points => _points;
	/// <summary>Unit outward face normals.</summary>
	public ReadOnlySpan<FVector3> Normals => _normals;
	/// <summary>Per face, the largest projection of any vertex on its normal.</summary>
	public ReadOnlySpan<FP> Offsets => _offsets;
	internal ConvexTopology Topology { get; }
	public ReadOnlySpan<HullEdge> Edges => Topology.Edges;
	public FVector3 Centroid { get; }
	/// <summary>Distance from the centroid to the nearest face.</summary>
	public FP InnerRadius { get; }
	/// <summary>Distance from the centroid to the farthest vertex.</summary>
	public FP OuterRadius { get; }

	/// <summary>
	/// Builds the convex hull of <paramref name="points"/> and registers it. Points inside the hull and
	/// points closer together than a few millimetres are dropped, and nearly coplanar faces are merged
	/// so that flat sides stay flat after rounding. Returns the existing hull when one is equal.
	/// </summary>
	public static ConvexHull Create(ReadOnlySpan<FVector3> points) {
		var hull = new ConvexHull(points);
		var registered = Registry.GetOrAdd(hull.Id, hull);
		if (!registered.Points.SequenceEqual(hull.Points)) {
			throw new InvalidOperationException("Two different convex hulls have the same content hash.");
		}
		return registered;
	}

	/// <summary>Resolves <see cref="Shape.ConvexId"/>.</summary>
	public static ConvexHull Get(ulong id) => Registry.TryGetValue(id, out var hull)
		? hull
		: throw new InvalidOperationException($"Convex hull {id:X16} was never created in this process. Load the level that owns it before the snapshot.");

	private ConvexHull(ReadOnlySpan<FVector3> input) {
		if (input.Length is < 4 or > MaxInputPoints) {
			throw new ArgumentException($"A convex hull needs 4 to {MaxInputPoints} points.", nameof(input));
		}
		var lower = input[0];
		var upper = input[0];
		foreach (var point in input) {
			lower = FVector3.MinComponents(lower, point);
			upper = FVector3.MaxComponents(upper, point);
			if (Math.Abs((long)point.X.RawValue) > MaxCoordinate || Math.Abs((long)point.Y.RawValue) > MaxCoordinate || Math.Abs((long)point.Z.RawValue) > MaxCoordinate) {
				throw new ArgumentOutOfRangeException(nameof(input), "Convex hull points must be within +/-64 of the shape's origin.");
			}
		}
		// Small hulls need a finer tolerance to keep their shape.
		var size = upper - lower;
		var tolerance = Math.Clamp(FP.Max(size.X, FP.Max(size.Y, size.Z)).RawValue / 256, 2, (B3Config.LinearSlop / 2).RawValue);

		var candidates = Weld(input, tolerance);
		var triangles = BuildTriangles(candidates);
		// Exactly coplanar triangles always form proper faces, so the second attempt cannot fail.
		var loops = MergeFaces(candidates, triangles, tolerance) ?? MergeFaces(candidates, triangles, 0)
			?? throw new ArgumentException("The convex hull is degenerate.", nameof(input));

		var used = loops.SelectMany(static loop => loop).Distinct().Order().ToArray();
		if (used.Length > MaxVertices) {
			throw new ArgumentException($"The convex hull has {used.Length} vertices; at most {MaxVertices} are supported. Simplify the shape.", nameof(input));
		}
		var remap = new int[candidates.Length];
		for (var i = 0; i < used.Length; i++) {
			remap[used[i]] = i;
		}
		var points = used.Select(i => candidates[i]).ToArray();
		_points = points.Select(static p => new FVector3(FP.FromRaw((int)p.X), FP.FromRaw((int)p.Y), FP.FromRaw((int)p.Z))).ToArray();
		Topology = new ConvexTopology(loops.Select(loop => loop.Select(i => remap[i]).ToArray()).ToArray());

		var faceCount = Topology.FaceCount;
		_normals = new FVector3[faceCount];
		_offsets = new FP[faceCount];
		_areas = new FP[faceCount];
		var volume6 = BigInteger.Zero;
		var moments = new BigInteger[3];
		var products = new BigInteger[3, 3];
		var origin = points[0];
		for (var face = 0; face < faceCount; face++) {
			var start = Topology.FaceStarts[face];
			var end = Topology.FaceStarts[face + 1];
			var a = points[Topology.LoopVertices[start]];
			var areaVector = default(Point);
			for (var i = start + 1; i + 1 < end; i++) {
				var b = points[Topology.LoopVertices[i]];
				var c = points[Topology.LoopVertices[i + 1]];
				var cross = Point.Cross(b - a, c - a);
				areaVector += cross;
				Accumulate(a - origin, b - origin, c - origin, ref volume6, moments, products);
			}
			_normals[face] = Normalize(areaVector, out var doubleArea);
			// doubleArea has 32 fractional bits; half of it in 16 bits is a shift by 17.
			_areas[face] = FP.FromRaw((int)(doubleArea >> 17));
			_offsets[face] = _points.Select(point => FVector3.Dot(_normals[face], point)).Aggregate(FP.Max);
		}
		if (volume6 <= 0) {
			throw new ArgumentException("The convex hull has no volume.", nameof(input));
		}

		// One sixth of volume6, which has 48 fractional bits.
		_volume = FP64.FromRaw((long)(volume6 * FP64.One.RawValue / (6 * (BigInteger.One << 48))));
		Centroid = new FVector3(
			FP.FromRaw((int)(origin.X + (long)(moments[0] / (4 * volume6)))),
			FP.FromRaw((int)(origin.Y + (long)(moments[1] / (4 * volume6)))),
			FP.FromRaw((int)(origin.Z + (long)(moments[2] / (4 * volume6)))));
		_unitInertia = UnitInertia(volume6, moments, products);

		var inner = FP.MaxValue;
		for (var face = 0; face < faceCount; face++) {
			inner = FP.Min(inner, _offsets[face] - FVector3.Dot(_normals[face], Centroid));
		}
		if (inner < B3Config.LinearSlop) {
			throw new ArgumentException($"The convex hull is too thin; every face must be at least {B3Config.LinearSlop} from its centroid.", nameof(input));
		}
		InnerRadius = inner;
		OuterRadius = _points.Select(point => FVector3.Distance(point, Centroid)).Aggregate(FP.Max);
		Id = Hash(_points);
	}

	public MassData ComputeMass(FP density) {
		var mass = _volume * density.To64();
		var inertia = mass * _unitInertia;
		return new MassData {
			Mass = mass.To32Checked(),
			Center = Centroid,
			Inertia = new FMatrix3(Narrow(inertia.Cx), Narrow(inertia.Cy), Narrow(inertia.Cz)),
		};

		static FVector3 Narrow(Fixed64.FVector3 v) => new(v.X.To32Checked(), v.Y.To32Checked(), v.Z.To32Checked());
	}

	public FAABB ComputeAABB(FTransform transform) {
		var rotation = FMatrix3.FromQuaternion(transform.Rotation);
		var lower = rotation * _points[0];
		var upper = lower;
		for (var i = 1; i < _points.Length; i++) {
			var point = rotation * _points[i];
			lower = FVector3.MinComponents(lower, point);
			upper = FVector3.MaxComponents(upper, point);
		}
		return new FAABB(lower + transform.Position, upper + transform.Position);
	}

	/// <summary>Area facing along unit <paramref name="direction"/> (box3d's b3GetShapeProjectedArea).</summary>
	public FP ProjectedArea(FVector3 direction) {
		var area = FP.Zero;
		for (var i = 0; i < _normals.Length; i++) {
			area += _areas[i] * FP.Max(FVector3.Dot(_normals[i], direction), FP.Zero);
		}
		return area;
	}

	/// <summary>
	/// Clips the ray against every face plane (box3d's b3RayCastHull). A ray that starts inside, and a
	/// zero length ray, report a point query: a hit at the origin with zero fraction and normal.
	/// </summary>
	public CastOutput RayCast(RayCastInput input) {
		var output = new CastOutput();
		var direction = FVector3.GetLengthAndNormalize(input.Translation, out var length);
		var enter = FP64.Zero;
		var exit = (length * input.MaxFraction).To64();
		var enterFace = -1;
		for (var i = 0; i < _normals.Length; i++) {
			var distance = _offsets[i] - FVector3.Dot(_normals[i], input.Origin);
			var speed = FVector3.Dot(_normals[i], direction);
			if (length == FP.Zero || FP.Abs(speed) < FP.CalculationsEpsilon) {
				if (distance < FP.Zero) {
					return output;
				}
				continue;
			}
			// 64 bits: a grazing ray divides by almost nothing.
			var time = distance.To64() / speed.To64();
			if (speed > FP.Zero) {
				exit = FP64.Min(exit, time);
			} else if (time > enter) {
				enter = time;
				enterFace = i;
			}
			if (enter > exit) {
				return output;
			}
		}

		output.Hit = true;
		output.Point = input.Origin;
		if (enterFace >= 0) {
			var travelled = enter.To32();
			output.Fraction = travelled / length;
			output.Normal = _normals[enterFace];
			output.Point = input.Origin + travelled * direction;
		}
		return output;
	}

	/// <summary>An integer point or vector in raw Q16.16 steps, wide enough for exact products.</summary>
	private readonly record struct Point(Int128 X, Int128 Y, Int128 Z) {
		public static Point operator +(Point a, Point b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
		public static Point operator -(Point a, Point b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
		public static Int128 Dot(Point a, Point b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;
		public static Point Cross(Point a, Point b) => new(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);
	}

	private readonly record struct Triangle(int A, int B, int C);

	/// <summary>Sorts the points, so their input order does not matter, and drops near duplicates.</summary>
	private static Point[] Weld(ReadOnlySpan<FVector3> input, int tolerance) {
		var sorted = input.ToArray().Select(static p => new Point(p.X.RawValue, p.Y.RawValue, p.Z.RawValue))
			.OrderBy(static p => p.X).ThenBy(static p => p.Y).ThenBy(static p => p.Z);
		var kept = new List<Point>();
		foreach (var point in sorted) {
			if (!kept.Exists(other => Int128.Abs(other.X - point.X) <= tolerance && Int128.Abs(other.Y - point.Y) <= tolerance && Int128.Abs(other.Z - point.Z) <= tolerance)) {
				kept.Add(point);
			}
		}
		return kept.ToArray();
	}

	/// <summary>Incremental hull with exact orientation tests; coplanar facets come out triangulated.</summary>
	private static List<Triangle> BuildTriangles(Point[] points) {
		int second = -1, third = -1, fourth = -1;
		var best = Int128.Zero;
		for (var i = 1; i < points.Length; i++) {
			Pick(Point.Dot(points[i] - points[0], points[i] - points[0]), i, ref best, ref second);
		}
		best = 0;
		for (var i = 1; second > 0 && i < points.Length; i++) {
			var cross = Point.Cross(points[second] - points[0], points[i] - points[0]);
			Pick(Point.Dot(cross, cross), i, ref best, ref third);
		}
		best = 0;
		for (var i = 1; third > 0 && i < points.Length; i++) {
			Pick(Int128.Abs(Side(points, new Triangle(0, second, third), points[i])), i, ref best, ref fourth);
		}
		if (fourth < 0) {
			throw new ArgumentException("Convex hull points must not all lie on one plane.", nameof(points));
		}
		if (Side(points, new Triangle(0, second, third), points[fourth]) > 0) {
			(second, third) = (third, second);
		}

		var triangles = new List<Triangle> {
			new(0, second, third), new(0, fourth, second), new(second, fourth, third), new(third, fourth, 0),
		};
		for (var i = 1; i < points.Length; i++) {
			if (i == second || i == third || i == fourth) {
				continue;
			}
			var visible = triangles.FindAll(triangle => Side(points, triangle, points[i]) > 0);
			if (visible.Count == 0) {
				continue;
			}
			var edges = new HashSet<(int, int)>();
			foreach (var t in visible) {
				edges.Add((t.A, t.B));
				edges.Add((t.B, t.C));
				edges.Add((t.C, t.A));
			}
			triangles.RemoveAll(visible.Contains);
			foreach (var t in visible) {
				AddHorizon(t.A, t.B);
				AddHorizon(t.B, t.C);
				AddHorizon(t.C, t.A);
			}

			void AddHorizon(int from, int to) {
				if (!edges.Contains((to, from))) {
					triangles.Add(new Triangle(from, to, i));
				}
			}
		}
		return triangles;

		static void Pick(Int128 score, int index, ref Int128 best, ref int bestIndex) {
			if (score > best) {
				best = score;
				bestIndex = index;
			}
		}
	}

	/// <summary>Positive when <paramref name="point"/> is in front of the triangle's outward side.</summary>
	private static Int128 Side(Point[] points, Triangle t, Point point) =>
		Point.Dot(Point.Cross(points[t.B] - points[t.A], points[t.C] - points[t.A]), point - points[t.A]);

	/// <summary>
	/// Joins neighbouring triangles whose corners stay within <paramref name="tolerance"/> of the largest
	/// one's plane, and returns each face's corner loop. Merging whole triangles of a closed surface keeps
	/// every edge shared by exactly two faces. Null when a merged face is not a simple polygon.
	/// </summary>
	private static int[][]? MergeFaces(Point[] points, List<Triangle> triangles, int tolerance) {
		var owner = new Dictionary<(int, int), int>();
		for (var i = 0; i < triangles.Count; i++) {
			var t = triangles[i];
			owner[(t.A, t.B)] = i;
			owner[(t.B, t.C)] = i;
			owner[(t.C, t.A)] = i;
		}
		var bySize = Enumerable.Range(0, triangles.Count).OrderByDescending(i => {
			var t = triangles[i];
			var cross = Point.Cross(points[t.B] - points[t.A], points[t.C] - points[t.A]);
			return Point.Dot(cross, cross);
		}).ThenBy(static i => i).ToArray();

		var faceOf = Enumerable.Repeat(-1, triangles.Count).ToArray();
		var members = new List<List<int>>();
		foreach (var seedIndex in bySize) {
			if (faceOf[seedIndex] >= 0) {
				continue;
			}
			var seed = triangles[seedIndex];
			var plane = Point.Cross(points[seed.B] - points[seed.A], points[seed.C] - points[seed.A]);
			var planeLength = SquareRoot(Point.Dot(plane, plane));
			var face = new List<int> { seedIndex };
			faceOf[seedIndex] = members.Count;
			for (var next = 0; next < face.Count; next++) {
				var t = triangles[face[next]];
				TryJoin(owner[(t.B, t.A)]);
				TryJoin(owner[(t.C, t.B)]);
				TryJoin(owner[(t.A, t.C)]);
			}
			members.Add(face);

			void TryJoin(int index) {
				if (faceOf[index] >= 0) {
					return;
				}
				var t = triangles[index];
				var cross = Point.Cross(points[t.B] - points[t.A], points[t.C] - points[t.A]);
				if (Point.Dot(cross, plane) > 0 && Near(t.A) && Near(t.B) && Near(t.C)) {
					faceOf[index] = members.Count;
					face.Add(index);
				}
			}

			bool Near(int vertex) => Int128.Abs(Point.Dot(plane, points[vertex] - points[seed.A])) <= tolerance * planeLength;
		}

		// A corner of the merged surface touches at least three faces; the rest lie on an edge or inside a face.
		var facesAt = new HashSet<int>[points.Length];
		for (var i = 0; i < triangles.Count; i++) {
			var t = triangles[i];
			foreach (var vertex in new[] { t.A, t.B, t.C }) {
				(facesAt[vertex] ??= []).Add(faceOf[i]);
			}
		}

		var loops = new int[members.Count][];
		for (var face = 0; face < members.Count; face++) {
			var next = new Dictionary<int, int>();
			var firstVertex = -1;
			foreach (var index in members[face]) {
				var t = triangles[index];
				foreach (var (from, to) in new[] { (t.A, t.B), (t.B, t.C), (t.C, t.A) }) {
					if (faceOf[owner[(to, from)]] == face) {
						continue;
					}
					if (!next.TryAdd(from, to)) {
						return null;
					}
					firstVertex = firstVertex < 0 ? from : firstVertex;
				}
			}
			var loop = new List<int>();
			var walked = 0;
			for (var vertex = firstVertex; walked == 0 || vertex != firstVertex; vertex = next[vertex]) {
				if (facesAt[vertex].Count >= 3) {
					loop.Add(vertex);
				}
				walked++;
			}
			if (walked != next.Count || loop.Count < 3) {
				return null;
			}
			loops[face] = loop.ToArray();
		}
		return loops.Length >= 4 ? loops : null;
	}

	/// <summary>Adds the tetrahedron (origin, a, b, c) to the volume integrals.</summary>
	private static void Accumulate(Point a, Point b, Point c, ref BigInteger volume6, BigInteger[] moments, BigInteger[,] products) {
		BigInteger determinant = Point.Dot(a, Point.Cross(b, c));
		var sum = a + b + c;
		volume6 += determinant;
		for (var i = 0; i < 3; i++) {
			moments[i] += determinant * Axis(sum, i);
			for (var j = 0; j < 3; j++) {
				products[i, j] += determinant * (Axis(a, i) * Axis(a, j) + Axis(b, i) * Axis(b, j) + Axis(c, i) * Axis(c, j) + Axis(sum, i) * Axis(sum, j));
			}
		}
	}

	private static Fixed64.FMatrix3 UnitInertia(BigInteger volume6, BigInteger[] moments, BigInteger[,] products) {
		// Covariance about the centroid: products / (20 V) - (moments / (4 V))^2 over one denominator.
		// Raw squares have 32 fractional bits.
		var denominator = 80 * volume6 * volume6 * (BigInteger.One << 32);
		var covariance = new FP64[3, 3];
		for (var i = 0; i < 3; i++) {
			for (var j = 0; j < 3; j++) {
				var numerator = 4 * volume6 * products[i, j] - 5 * moments[i] * moments[j];
				covariance[i, j] = FP64.FromRaw((long)(numerator * FP64.One.RawValue / denominator));
			}
		}
		return new Fixed64.FMatrix3(
			new Fixed64.FVector3(covariance[1, 1] + covariance[2, 2], -covariance[0, 1], -covariance[0, 2]),
			new Fixed64.FVector3(-covariance[0, 1], covariance[0, 0] + covariance[2, 2], -covariance[1, 2]),
			new Fixed64.FVector3(-covariance[0, 2], -covariance[1, 2], covariance[0, 0] + covariance[1, 1]));
	}

	private static Int128 Axis(Point p, int axis) => axis switch { 0 => p.X, 1 => p.Y, _ => p.Z };

	private static FVector3 Normalize(Point v, out Int128 length) {
		var exactLength = SquareRoot(Point.Dot(v, v));
		length = exactLength;
		return new FVector3(Component(v.X), Component(v.Y), Component(v.Z));

		FP Component(Int128 value) {
			var rounding = value < 0 ? -exactLength / 2 : exactLength / 2;
			return FP.FromRaw((int)((value * FP.One.RawValue + rounding) / exactLength));
		}
	}

	private static Int128 SquareRoot(Int128 value) {
		if (value <= 0) {
			return 0;
		}
		// Newton's method from above decreases until it reaches the floor of the root.
		var root = Int128.One << ((int)Int128.Log2(value) / 2 + 1);
		while (true) {
			var next = (root + value / root) / 2;
			if (next >= root) {
				return root;
			}
			root = next;
		}
	}

	/// <summary>64-bit FNV-1a over the raw coordinates.</summary>
	private static ulong Hash(FVector3[] points) {
		var hash = 14695981039346656037UL;
		foreach (var point in points) {
			Add(point.X.RawValue);
			Add(point.Y.RawValue);
			Add(point.Z.RawValue);
		}
		return hash == 0 ? 1 : hash;

		void Add(int value) {
			for (var shift = 0; shift < 32; shift += 8) {
				hash = (hash ^ (byte)(value >> shift)) * 1099511628211UL;
			}
		}
	}
}
