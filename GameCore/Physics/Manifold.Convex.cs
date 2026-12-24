using System;
using Fixed;
using Fixed32;

namespace Space.GameCore;

/// <summary>
/// Collision of <see cref="ConvexHull"/>s, ported from box3d's convex_manifold.c. Unlike the box path, one
/// frame holds both shapes and every separating axis is measured with the full support of both, so an axis
/// that fixed-point rounding picked wrongly can never report a gap that isn't there.
/// </summary>
public partial struct Manifold {
	/// <summary>A box or convex hull with its geometry in the frame of the collision.</summary>
	private readonly ref struct Polytope {
		public readonly ReadOnlySpan<FVector3> Points;
		public readonly ReadOnlySpan<FVector3> Normals;
		public readonly ReadOnlySpan<FP> Offsets;
		public readonly ConvexTopology Topology;
		public readonly FVector3 Center;

		public Polytope(ConvexHull hull) {
			Points = hull.Points;
			Normals = hull.Normals;
			Offsets = hull.Offsets;
			Topology = hull.Topology;
			Center = hull.Centroid;
		}

		/// <summary>Moves the shape by <paramref name="transform"/>, writing into the caller's buffers.</summary>
		public Polytope(in Shape shape, FTransform transform, Span<FVector3> points, Span<FVector3> normals, Span<FP> offsets) {
			if (shape.Type == ShapeType.Hull) {
				Topology = ConvexTopology.Box;
				Points = points[..8];
				Normals = normals[..6];
				shape.HullShape.WriteCorners(points);
				var rotation = transform.Rotation * shape.HullShape.Rotation;
				for (var i = 0; i < 6; i++) {
					normals[i] = rotation * Hull.Faces[i].Normal;
				}
				Center = FTransform.TransformPoint(transform, shape.HullShape.Center);
			} else {
				var hull = shape.Convex;
				Topology = hull.Topology;
				Points = points[..hull.Points.Length];
				Normals = normals[..hull.Normals.Length];
				hull.Points.CopyTo(points);
				for (var i = 0; i < Normals.Length; i++) {
					normals[i] = transform.Rotation * hull.Normals[i];
				}
				Center = FTransform.TransformPoint(transform, hull.Centroid);
			}
			for (var i = 0; i < Points.Length; i++) {
				points[i] = FTransform.TransformPoint(transform, points[i]);
			}
			// Measured from the moved points, so rounding cannot push a face away from its own corners.
			for (var face = 0; face < Normals.Length; face++) {
				var offset = FP.MinValue;
				foreach (var vertex in Loop(Topology, face)) {
					offset = FP.Max(offset, FVector3.Dot(normals[face], points[vertex]));
				}
				offsets[face] = offset;
			}
			Offsets = offsets[..Normals.Length];
		}

		public ReadOnlySpan<int> Loop(int face) => Loop(Topology, face);

		private static ReadOnlySpan<int> Loop(ConvexTopology topology, int face) =>
			topology.LoopVertices.AsSpan(topology.FaceStarts[face]..topology.FaceStarts[face + 1]);

		public ReadOnlySpan<int> LoopEdges(int face) => Topology.LoopEdges.AsSpan(Topology.FaceStarts[face]..Topology.FaceStarts[face + 1]);

		public FVector3 EdgeStart(int edge) => Points[Topology.Edges[edge].V0];

		public FVector3 EdgeVector(int edge) => Points[Topology.Edges[edge].V1] - Points[Topology.Edges[edge].V0];

		/// <summary>The smallest projection of any point on <paramref name="direction"/>.</summary>
		public FP Lowest(FVector3 direction) {
			var lowest = FP.MaxValue;
			foreach (ref readonly var point in Points) {
				lowest = FP.Min(lowest, FVector3.Dot(direction, point));
			}
			return lowest;
		}

		public int FaceAlong(FVector3 direction) {
			var best = 0;
			var bestDot = FP.MinValue;
			for (var i = 0; i < Normals.Length; i++) {
				var dot = FVector3.Dot(Normals[i], direction);
				if (dot > bestDot) {
					bestDot = dot;
					best = i;
				}
			}
			return best;
		}

		/// <summary>The outward unit normal of an edge that is perpendicular to it and to <paramref name="other"/>.</summary>
		public bool TryEdgeNormal(int edge, FVector3 unitEdge, FVector3 other, out FVector3 normal) {
			normal = FVector3.Cross(unitEdge, other);
			var lengthSqr = FVector3.LengthSqr(normal);
			// Unit edges, so this is the squared sine of their angle; box3d's kTolerance is 0.005.
			if (lengthSqr < FP.FromRatio(25, 1000000)) {
				return false;
			}
			normal /= FP.Sqrt(lengthSqr);
			var faces = Topology.Edges[edge];
			if (FVector3.Dot(normal, Normals[faces.FaceA] + Normals[faces.FaceB]) < FP.Zero) {
				normal = -normal;
			}
			return true;
		}
	}

	private static bool IsPolytope(ShapeType type) => type is ShapeType.Hull or ShapeType.Convex;

	private static Manifold CollideConvex(in Shape a, in Shape b, FTransform xfBinA) {
		if (IsPolytope(a.Type) && IsPolytope(b.Type)) {
			return CollidePolytopes(a, b, xfBinA);
		}
		if (a.Type == ShapeType.Convex) {
			return CollideConvexRound(a.Convex, b, xfBinA);
		}
		// The hull is B: collide in its frame, then bring the result back into A's.
		var inverseRotation = FQuaternion.Inverse(xfBinA.Rotation);
		var manifold = CollideConvexRound(b.Convex, a, new FTransform(-(inverseRotation * xfBinA.Position), inverseRotation));
		TransformManifoldBToA(ref manifold, xfBinA.Position, xfBinA.Rotation);
		return manifold;
	}

	private static Manifold CollidePolytopes(in Shape shapeA, in Shape shapeB, FTransform xfBinA) {
		Span<FVector3> pointsA = stackalloc FVector3[ConvexHull.MaxVertices];
		Span<FVector3> normalsA = stackalloc FVector3[ConvexHull.MaxFaces];
		Span<FP> offsetsA = stackalloc FP[ConvexHull.MaxFaces];
		var a = shapeA.Type == ShapeType.Convex
			? new Polytope(shapeA.Convex)
			: new Polytope(shapeA, FTransform.Identity, pointsA, normalsA, offsetsA);
		Span<FVector3> pointsB = stackalloc FVector3[ConvexHull.MaxVertices];
		Span<FVector3> normalsB = stackalloc FVector3[ConvexHull.MaxFaces];
		Span<FP> offsetsB = stackalloc FP[ConvexHull.MaxFaces];
		var b = new Polytope(shapeB, xfBinA, pointsB, normalsB, offsetsB);

		var speculative = B3Config.SpeculativeDistance;
		var faceA = QueryFaces(a, b);
		if (faceA.Separation > speculative) {
			return default;
		}
		var faceB = QueryFaces(b, a);
		if (faceB.Separation > speculative) {
			return default;
		}
		var edges = QueryEdges(a, b);
		if (edges.Separation > speculative) {
			return default;
		}

		var absTolerance = FP.Half * B3Config.LinearSlop;
		var manifold = new Manifold();
		if (faceB.Separation > faceA.Separation + absTolerance) {
			ClipFaces(b, faceB.FaceIndex, a, ref manifold);
			manifold.Normal = -manifold.Normal;
			FlipManifoldFeatures(ref manifold);
		} else {
			ClipFaces(a, faceA.FaceIndex, b, ref manifold);
		}

		// The face contact is empty when it doesn't realize the axis of minimum penetration. Use the edges
		// then, or when they are clearly better.
		if (edges.EdgeA >= 0 && (manifold.PointCount == 0
			|| edges.Separation > FP.FromRatio(90, 100) * manifold.MinSeparation() + absTolerance)) {
			var edgeManifold = new Manifold();
			// BuildBoxEdgeContact expects shape A's center at the origin.
			if (BuildBoxEdgeContact(a.EdgeStart(edges.EdgeA) - a.Center, a.EdgeVector(edges.EdgeA),
				b.EdgeStart(edges.EdgeB) - a.Center, b.EdgeVector(edges.EdgeB), edges.EdgeA, edges.EdgeB, ref edgeManifold)) {
				edgeManifold.Point0.Point += a.Center;
				manifold = edgeManifold;
			}
		}
		return manifold;
	}

	private static FaceQuery QueryFaces(in Polytope reference, in Polytope other) {
		var best = new FaceQuery { Separation = FP.MinValue };
		for (var i = 0; i < reference.Normals.Length; i++) {
			var separation = other.Lowest(reference.Normals[i]) - reference.Offsets[i];
			if (separation > best.Separation) {
				best = new FaceQuery { Separation = separation, FaceIndex = i };
			}
		}
		return best;
	}

	private static EdgeQuery QueryEdges(in Polytope a, in Polytope b) {
		var best = new EdgeQuery { Separation = FP.MinValue, EdgeA = -1, EdgeB = -1 };
		var edgesA = a.Topology.Edges;
		var edgesB = b.Topology.Edges;
		Span<FVector3> unitsA = stackalloc FVector3[edgesA.Length];
		for (var i = 0; i < edgesA.Length; i++) {
			unitsA[i] = FVector3.NormalizeSafe(a.EdgeVector(i));
		}
		for (var j = 0; j < edgesB.Length; j++) {
			var unitB = FVector3.NormalizeSafe(b.EdgeVector(j));
			var uB = b.Normals[edgesB[j].FaceA];
			var vB = b.Normals[edgesB[j].FaceB];
			for (var i = 0; i < edgesA.Length; i++) {
				if (!IsMinkowskiFace(a.Normals[edgesA[i].FaceA], a.Normals[edgesA[i].FaceB], unitsA[i], uB, vB, unitB)
					|| !a.TryEdgeNormal(i, unitsA[i], unitB, out var normal)) {
					continue;
				}
				var separation = b.Lowest(normal) + a.Lowest(-normal);
				if (separation > best.Separation) {
					best = new EdgeQuery { Separation = separation, EdgeA = i, EdgeB = j };
				}
			}
		}
		return best;
	}

	/// <summary>
	/// Clips the incident face of <paramref name="other"/> against the sides of a reference face
	/// (box3d's b3BuildFaceAContact). The normal points away from <paramref name="reference"/>.
	/// </summary>
	private static void ClipFaces(in Polytope reference, int referenceFace, in Polytope other, ref Manifold manifold) {
		var normal = reference.Normals[referenceFace];
		var plane = new FPlane(normal, reference.Offsets[referenceFace]);
		var incidentFace = other.FaceAlong(-normal);
		var incidentLoop = other.Loop(incidentFace);
		var incidentEdges = other.LoopEdges(incidentFace);
		var referenceLoop = reference.Loop(referenceFace);
		var referenceEdges = reference.LoopEdges(referenceFace);

		// Every side plane adds at most one corner to a convex polygon.
		var capacity = incidentLoop.Length + referenceLoop.Length + 1;
		Span<ClipVertex> input = stackalloc ClipVertex[capacity];
		Span<ClipVertex> output = stackalloc ClipVertex[capacity];
		var count = incidentLoop.Length;
		for (var i = 0; i < count; i++) {
			var position = other.Points[incidentLoop[i]];
			input[i] = new ClipVertex {
				Position = position,
				Separation = FPlane.Separation(plane, position),
				Pair = ContactFeaturePair.Make(1, incidentEdges[(i + count - 1) % count], 1, incidentEdges[i]),
			};
		}

		for (var i = 0; i < referenceLoop.Length; i++) {
			var corner = reference.Points[referenceLoop[i]];
			var next = reference.Points[referenceLoop[(i + 1) % referenceLoop.Length]];
			var side = FVector3.NormalizeSafe(FVector3.Cross(next - corner, normal));
			count = ClipPolygon(output, input, count, FPlane.FromNormalAndPoint(side, corner), referenceEdges[i], plane);
			var swap = input;
			input = output;
			output = swap;
			if (count < 3) {
				return;
			}
		}

		Span<ManifoldPoint> points = stackalloc ManifoldPoint[count];
		var deepest = FP.MaxValue;
		for (var i = 0; i < count; i++) {
			var vertex = input[i];
			// The half-way point stays put whether A or B ends up the reference face.
			points[i] = new ManifoldPoint {
				Point = vertex.Position - FP.Half * vertex.Separation * normal,
				Separation = vertex.Separation,
				FeatureId = vertex.Pair.Id,
				HasFeatureId = true,
			};
			deepest = FP.Min(deepest, vertex.Separation);
		}
		if (deepest < B3Config.SpeculativeDistance) {
			ReduceManifoldPoints(points, count, normal, ref manifold);
		}
	}

	/// <summary>
	/// Hull against a sphere or capsule in the hull's frame, normal from the hull outward: GJK while the
	/// round shape's core is outside, SAT once it is inside (box3d's b3CollideHullAndSphere and
	/// b3CollideHullAndCapsule).
	/// </summary>
	private static Manifold CollideConvexRound(ConvexHull hull, in Shape round, FTransform xfRound) {
		var isCapsule = round.Type == ShapeType.Capsule;
		var radius = isCapsule ? round.CapsuleShape.Radius : round.SphereShape.Radius;
		var c1 = FTransform.TransformPoint(xfRound, isCapsule ? round.CapsuleShape.Center1 : round.SphereShape.Center);
		var c2 = isCapsule ? FTransform.TransformPoint(xfRound, round.CapsuleShape.Center2) : c1;

		var cache = SimplexCache.Empty;
		var distance = Distance.ShapeDistance(new DistanceInput {
			ProxyA = ShapeProxy.MakeHull(hull),
			ProxyB = isCapsule ? ShapeProxy.MakeSegment(c1, c2, FP.Zero) : ShapeProxy.MakePoint(c1, FP.Zero),
			Transform = FTransform.Identity,
		}, ref cache);
		if (distance.Distance > radius + B3Config.SpeculativeDistance) {
			return default;
		}

		var polytope = new Polytope(hull);
		var manifold = new Manifold();
		// Below this GJK's fixed-point distance is noise; see CollideBoxCapsule.
		if (distance.Distance > FP.FromRatio(1, 100) * B3Config.LinearSlop) {
			var face = polytope.FaceAlong(distance.Normal);
			// Two points when a capsule lies on a face.
			if (isCapsule && FVector3.Dot(polytope.Normals[face], distance.Normal) > FP.FromRatio(998, 1000)
				&& ClipCapsuleToFace(polytope, face, c1, c2, radius, ref manifold)) {
				return manifold;
			}
			return new Manifold {
				Normal = distance.Normal,
				PointCount = 1,
				Point0 = new ManifoldPoint {
					Point = FP.Half * (distance.PointA + distance.PointB - radius * distance.Normal),
					Separation = distance.Distance - radius,
				},
			};
		}

		var bestFace = 0;
		var faceSeparation = FP.MinValue;
		for (var i = 0; i < polytope.Normals.Length; i++) {
			var normal = polytope.Normals[i];
			var separation = FP.Min(FVector3.Dot(normal, c1), FVector3.Dot(normal, c2)) - polytope.Offsets[i];
			if (separation > faceSeparation) {
				faceSeparation = separation;
				bestFace = i;
			}
		}
		if (!isCapsule) {
			var normal = polytope.Normals[bestFace];
			return new Manifold {
				Normal = normal,
				PointCount = 1,
				Point0 = new ManifoldPoint {
					Point = c1 - FP.Half * (faceSeparation + radius) * normal,
					Separation = faceSeparation - radius,
				},
			};
		}

		faceSeparation -= radius;
		if (ClipCapsuleToFace(polytope, bestFace, c1, c2, radius, ref manifold)) {
			faceSeparation = manifold.MinSeparation();
		}
		var bestEdge = -1;
		var edgeSeparation = FP.MinValue;
		var axis = FVector3.NormalizeSafe(c2 - c1);
		for (var i = 0; i < polytope.Topology.Edges.Length; i++) {
			var edge = polytope.Topology.Edges[i];
			if (!IsMinkowskiFaceIsolated(polytope.Normals[edge.FaceA], polytope.Normals[edge.FaceB], axis)
				|| !polytope.TryEdgeNormal(i, FVector3.NormalizeSafe(polytope.EdgeVector(i)), axis, out var normal)) {
				continue;
			}
			var separation = FP.Min(FVector3.Dot(normal, c1), FVector3.Dot(normal, c2)) + polytope.Lowest(-normal) - radius;
			if (separation > edgeSeparation) {
				edgeSeparation = separation;
				bestEdge = i;
			}
		}
		if (bestEdge >= 0 && (manifold.PointCount == 0
			|| edgeSeparation > FP.FromRatio(90, 100) * faceSeparation + FP.Half * B3Config.LinearSlop)) {
			var edgeManifold = new Manifold();
			var center = polytope.Center;
			if (BuildBoxCapsuleEdgeContact(polytope.EdgeStart(bestEdge) - center, polytope.EdgeVector(bestEdge), c1 - center, c2 - c1, radius, bestEdge, ref edgeManifold)) {
				edgeManifold.Point0.Point += center;
				manifold = edgeManifold;
			}
		}
		return manifold;
	}

	private static bool ClipCapsuleToFace(in Polytope hull, int face, FVector3 c1, FVector3 c2, FP radius, ref Manifold manifold) {
		var normal = hull.Normals[face];
		Span<ClipVertex> segment = stackalloc ClipVertex[2];
		segment[0] = new ClipVertex { Position = c1, Pair = ContactFeaturePair.Make(0, 0, 0, 0) };
		segment[1] = new ClipVertex { Position = c2, Pair = ContactFeaturePair.Make(0, 1, 0, 1) };
		var loop = hull.Loop(face);
		for (var i = 0; i < loop.Length; i++) {
			var corner = hull.Points[loop[i]];
			var side = FVector3.NormalizeSafe(FVector3.Cross(hull.Points[loop[(i + 1) % loop.Length]] - corner, normal));
			if (ClipSegment(segment, FPlane.FromNormalAndPoint(side, corner)) < 2) {
				return false;
			}
		}
		var plane = new FPlane(normal, hull.Offsets[face]);
		var distance1 = FPlane.Separation(plane, segment[0].Position);
		var distance2 = FPlane.Separation(plane, segment[1].Position);
		if (FP.Min(distance1, distance2) > radius + B3Config.SpeculativeDistance) {
			return false;
		}
		manifold.Normal = normal;
		manifold.PointCount = 2;
		manifold.Point0 = MakePoint(segment[0], distance1);
		manifold.Point1 = MakePoint(segment[1], distance2);
		return true;

		ManifoldPoint MakePoint(ClipVertex vertex, FP distance) => new() {
			Point = vertex.Position - FP.Half * (distance + radius) * normal,
			Separation = distance - radius,
			FeatureId = vertex.Pair.Id,
			HasFeatureId = true,
		};
	}
}
