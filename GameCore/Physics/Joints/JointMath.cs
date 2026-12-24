using Fixed;
using Fixed32;
using FP64 = Fixed64.FP;
using Vector64 = Fixed64.FVector3;

namespace Space.GameCore;

/// <summary>
/// Math shared by the joint solvers, ported from box3d's math_functions.h/math_internal.h/joint.h.
/// <para>
/// Q16.16 has ~1.5e-5 resolution and a ~32767 range. Effective-mass matrices of heavy bodies have
/// entries near that resolution and their determinants are products of three of them, while squared
/// impulse magnitudes easily pass the range. So every matrix inversion, linear solve and magnitude
/// clamp runs in Fixed64 (Q32.31) and saturates back into Q16.16. Everything else stays Fixed32,
/// like the contact solver.
/// </para>
/// </summary>
internal static class JointMath {
	private static readonly long MaxRaw32 = (long)int.MaxValue << (FP64.FractionalBits - FP.FractionalBits);
	private static readonly long MinRaw32 = (long)int.MinValue << (FP64.FractionalBits - FP.FractionalBits);

	/// <summary>
	/// Smallest determinant of a diagonal-normalized matrix treated as invertible (box3d uses
	/// 1000 * FLT_MIN on the raw matrix). Solves divide the matrix by its largest diagonal entry
	/// first, so entries stay within [-1, 1] and the threshold is scale independent.
	/// </summary>
	private static readonly FP64 DeterminantEpsilon = FP64.FromRaw(1 << 8);

	/// <summary>Raw-matrix threshold for "both bodies have locked rotation".</summary>
	private static readonly FP64 FixedRotationEpsilon = FP64.FromRaw(1);

	/// <summary>Demotes to Q16.16, saturating instead of wrapping.</summary>
	public static FP Saturate(FP64 value) {
		var raw = value.RawValue;
		if (raw >= MaxRaw32) {
			return FP.MaxValue;
		}
		if (raw <= MinRaw32) {
			return FP.MinValue;
		}
		return value.To32();
	}

	public static FVector3 Saturate(Vector64 v) => new(Saturate(v.X), Saturate(v.Y), Saturate(v.Z));

	/// <summary>1 / k, or zero when k is not positive (box3d's <c>k &gt; 0 ? 1 / k : 0</c>).</summary>
	public static FP InvertPositive(FP64 k) => k > FP64.Zero ? Saturate(FP64.One / k) : FP.Zero;

	/// <summary>Quadratic form a · M · a in Fixed64.</summary>
	public static FP64 QuadraticForm(in FMatrix3 m, FVector3 a) => Dot64(a, Mul64(m, a));

	/// <summary>Bilinear form a · M · b in Fixed64.</summary>
	public static FP64 BilinearForm(in FMatrix3 m, FVector3 a, FVector3 b) => Dot64(a, Mul64(m, b));

	public static Vector64 Mul64(in FMatrix3 m, FVector3 v) {
		var x = v.X.To64();
		var y = v.Y.To64();
		var z = v.Z.To64();
		return new Vector64(
			m.Cx.X.To64() * x + m.Cy.X.To64() * y + m.Cz.X.To64() * z,
			m.Cx.Y.To64() * x + m.Cy.Y.To64() * y + m.Cz.Y.To64() * z,
			m.Cx.Z.To64() * x + m.Cy.Z.To64() * y + m.Cz.Z.To64() * z);
	}

	public static FP64 Dot64(FVector3 a, Vector64 b) => a.X.To64() * b.X + a.Y.To64() * b.Y + a.Z.To64() * b.Z;

	public static FP64 Determinant64(in FMatrix3 m) {
		var cx = m.Cx.To64();
		var cy = m.Cy.To64();
		var cz = m.Cz.To64();
		return Vector64.Dot(cx, Vector64.Cross(cy, cz));
	}

	/// <summary>Box3d's <c>det(invIA + invIB) &lt; 1000 * FLT_MIN</c>: both bodies have locked rotation.</summary>
	public static bool IsFixedRotation(in FMatrix3 invInertiaSum) => Determinant64(invInertiaSum) < FixedRotationEpsilon;

	/// <summary>1 / max(diagonal), or zero when the diagonal is not positive.</summary>
	private static FP64 InverseScale(FP64 a, FP64 b, FP64 c) {
		var s = FP64.Max(a, FP64.Max(b, c));
		return s > FP64.Zero ? FP64.One / s : FP64.Zero;
	}

	/// <summary>General 3x3 inverse (box3d's b3InvertMatrix), zero when singular.</summary>
	public static FMatrix3 Invert(in FMatrix3 m) {
		var invScale = InverseScale(FP64.Abs(m.Cx.X.To64()), FP64.Abs(m.Cy.Y.To64()), FP64.Abs(m.Cz.Z.To64()));
		if (invScale == FP64.Zero) {
			return FMatrix3.Zero;
		}
		var cx = m.Cx.To64() * invScale;
		var cy = m.Cy.To64() * invScale;
		var cz = m.Cz.To64() * invScale;
		var det = Vector64.Dot(cx, Vector64.Cross(cy, cz));
		if (FP64.Abs(det) <= DeterminantEpsilon) {
			return FMatrix3.Zero;
		}
		// inv(M) = inv(M / s) / s.
		var invDet = invScale / det;
		// Rows of the inverse are the cross products of the columns, scaled by 1/det.
		var r0 = Vector64.Cross(cy, cz) * invDet;
		var r1 = Vector64.Cross(cz, cx) * invDet;
		var r2 = Vector64.Cross(cx, cy) * invDet;
		return new FMatrix3(
			new FVector3(Saturate(r0.X), Saturate(r1.X), Saturate(r2.X)),
			new FVector3(Saturate(r0.Y), Saturate(r1.Y), Saturate(r2.Y)),
			new FVector3(Saturate(r0.Z), Saturate(r1.Z), Saturate(r2.Z)));
	}

	/// <summary>Solves a symmetric positive semi-definite 2x2 system (box3d's b3Solve2), zero when singular.</summary>
	public static void Solve2(FP64 kxx, FP64 kxy, FP64 kyy, FP bx, FP by, out FP x, out FP y) {
		var invScale = InverseScale(kxx, kyy, FP64.Zero);
		kxx *= invScale;
		kxy *= invScale;
		kyy *= invScale;
		var det = kxx * kyy - kxy * kxy;
		if (det <= DeterminantEpsilon) {
			x = FP.Zero;
			y = FP.Zero;
			return;
		}
		var invDet = invScale / det;
		var b0 = bx.To64();
		var b1 = by.To64();
		x = Saturate(invDet * (kyy * b0 - kxy * b1));
		y = Saturate(invDet * (kxx * b1 - kxy * b0));
	}

	/// <summary>Inverse of a symmetric positive semi-definite 2x2 matrix, computed in Fixed64; zero when singular.</summary>
	public static void InvertSymmetric2(FP kxx, FP kxy, FP kyy, out FP xx, out FP xy, out FP yy) {
		var invScale = InverseScale(kxx.To64(), kyy.To64(), FP64.Zero);
		var a = kxx.To64() * invScale;
		var b = kxy.To64() * invScale;
		var c = kyy.To64() * invScale;
		var det = a * c - b * b;
		if (det <= DeterminantEpsilon) {
			xx = FP.Zero;
			xy = FP.Zero;
			yy = FP.Zero;
			return;
		}
		var invDet = invScale / det;
		xx = Saturate(c * invDet);
		xy = Saturate(-b * invDet);
		yy = Saturate(a * invDet);
	}

	/// <summary>
	/// Point-constraint solve: K⁻¹ · rhs with K = (mA + mB)·I - skew(rA)·iA·skew(rA) - skew(rB)·iB·skew(rB)
	/// (box3d's b3SolvePointConstraint), computed in Fixed64.
	/// </summary>
	public static FVector3 SolvePointConstraint(FP mA, FP mB, in FMatrix3 iA, in FMatrix3 iB, FVector3 rA, FVector3 rB, FVector3 rhs) {
		AddPointMass(iA, rA, out var axx, out var ayy, out var azz, out var axy, out var axz, out var ayz);
		AddPointMass(iB, rB, out var bxx, out var byy, out var bzz, out var bxy, out var bxz, out var byz);

		var m = mA.To64() + mB.To64();
		var kxx = axx + bxx + m;
		var kyy = ayy + byy + m;
		var kzz = azz + bzz + m;
		var invScale = InverseScale(kxx, kyy, kzz);
		if (invScale == FP64.Zero) {
			return FVector3.Zero;
		}
		kxx *= invScale;
		kyy *= invScale;
		kzz *= invScale;
		var kxy = (axy + bxy) * invScale;
		var kxz = (axz + bxz) * invScale;
		var kyz = (ayz + byz) * invScale;

		var cxx = kyy * kzz - kyz * kyz;
		var cyy = kxx * kzz - kxz * kxz;
		var czz = kxx * kyy - kxy * kxy;
		var cxy = kxz * kyz - kxy * kzz;
		var cxz = kxy * kyz - kyy * kxz;
		var cyz = kxy * kxz - kxx * kyz;

		var det = kxx * cxx + kxy * cxy + kxz * cxz;
		if (FP64.Abs(det) <= DeterminantEpsilon) {
			return FVector3.Zero;
		}

		var invDet = invScale / det;
		var x = rhs.X.To64();
		var y = rhs.Y.To64();
		var z = rhs.Z.To64();
		return new FVector3(
			Saturate(invDet * (cxx * x + cxy * y + cxz * z)),
			Saturate(invDet * (cxy * x + cyy * y + cyz * z)),
			Saturate(invDet * (cxz * x + cyz * y + czz * z)));
	}

	/// <summary>-skew(r)·I·skew(r) for a symmetric inverse inertia I, as its six unique entries.</summary>
	private static void AddPointMass(in FMatrix3 inertia, FVector3 r, out FP64 xx, out FP64 yy, out FP64 zz, out FP64 xy, out FP64 xz, out FP64 yz) {
		// skew(r) * v = r x v. The product -skew(r) I skew(r) = skew(r)^T I skew(r).
		var rx = r.X.To64();
		var ry = r.Y.To64();
		var rz = r.Z.To64();
		var ix = inertia.Cx.To64();
		var iy = inertia.Cy.To64();
		var iz = inertia.Cz.To64();

		// Columns of S = skew(r): S e_x = (0, rz, -ry), S e_y = (-rz, 0, rx), S e_z = (ry, -rx, 0).
		var sx = new Vector64(FP64.Zero, rz, -ry);
		var sy = new Vector64(-rz, FP64.Zero, rx);
		var sz = new Vector64(ry, -rx, FP64.Zero);

		// I * S columns.
		var isx = ix * sx.X + iy * sx.Y + iz * sx.Z;
		var isy = ix * sy.X + iy * sy.Y + iz * sy.Z;
		var isz = ix * sz.X + iy * sz.Y + iz * sz.Z;

		xx = Vector64.Dot(sx, isx);
		yy = Vector64.Dot(sy, isy);
		zz = Vector64.Dot(sz, isz);
		xy = Vector64.Dot(sx, isy);
		xz = Vector64.Dot(sx, isz);
		yz = Vector64.Dot(sy, isz);
	}

	/// <summary>Scales <paramref name="v"/> back onto the ball of radius <paramref name="max"/> when longer.</summary>
	public static FVector3 ClampLength(FVector3 v, FP max) {
		var v64 = v.To64();
		var lengthSquared = Vector64.LengthSqr(v64);
		var max64 = max.To64();
		if (lengthSquared <= max64 * max64) {
			return v;
		}
		var length = FP64.Sqrt(lengthSquared);
		return length > FP64.Zero ? Saturate(v64 * (max64 / length)) : FVector3.Zero;
	}

	/// <summary>2D version of <see cref="ClampLength(FVector3, FP)"/>.</summary>
	public static void ClampLength(ref FP x, ref FP y, FP max) {
		var x64 = x.To64();
		var y64 = y.To64();
		var lengthSquared = x64 * x64 + y64 * y64;
		var max64 = max.To64();
		if (lengthSquared <= max64 * max64) {
			return;
		}
		var length = FP64.Sqrt(lengthSquared);
		if (length <= FP64.Zero) {
			x = FP.Zero;
			y = FP.Zero;
			return;
		}
		var scale = max64 / length;
		x = Saturate(x64 * scale);
		y = Saturate(y64 * scale);
	}

	public static FP Length64(FVector3 v) => Saturate(Vector64.Length(v.To64()));

	/// <summary>h · force, saturating (force limits default to <see cref="FP.MaxValue"/>).</summary>
	public static FP MaxImpulse(FP h, FP force) => Saturate(h.To64() * force.To64());

	/// <summary>inv(q1) * q2 (box3d's b3InvMulQuat).</summary>
	public static FQuaternion InvMulQuat(FQuaternion q1, FQuaternion q2) {
		var v1 = new FVector3(q1.X, q1.Y, q1.Z);
		var v2 = new FVector3(q2.X, q2.Y, q2.Z);
		var t = FVector3.Cross(v2, v1) + q1.W * v2 - q2.W * v1;
		return new FQuaternion(t.X, t.Y, t.Z, q1.W * q2.W + FVector3.Dot(v1, v2));
	}

	/// <summary>Pseudo angular velocity that rotates <paramref name="q"/> toward <paramref name="target"/> (box3d's b3DeltaQuatToRotation).</summary>
	public static FVector3 DeltaQuatToRotation(FQuaternion q, FQuaternion target) {
		var s = FQuaternion.Dot(q, target) < FP.Zero ? -q : q;
		var diff = new FQuaternion(target.X - s.X, target.Y - s.Y, target.Z - s.Z, target.W - s.W);
		var conjugate = new FQuaternion(-s.X, -s.Y, -s.Z, s.W);
		var product = diff * conjugate;
		return new FVector3(2 * product.X, 2 * product.Y, 2 * product.Z);
	}

	/// <summary>Twist angle about the z-axis, in [-pi, pi] (box3d's b3GetTwistAngle).</summary>
	public static FP GetTwistAngle(FQuaternion q) => FQuaternion.GetTwistAngle(q);

	/// <summary>Swing angle away from the z-axis (box3d's b3GetSwingAngle).</summary>
	public static FP GetSwingAngle(FQuaternion q) => FQuaternion.GetSwingAngle(q);

	/// <summary>Wraps an angle into [-pi, pi] (box3d's b3UnwindAngle).</summary>
	public static FP UnwindAngle(FP radians) {
		var twoPi = 2 * FP.Pi;
		while (radians > FP.Pi) {
			radians -= twoPi;
		}
		while (radians < -FP.Pi) {
			radians += twoPi;
		}
		return radians;
	}

	/// <summary>Implicit one-dimensional spring-damper step; returns the new velocity (box3d's b3SpringDamper).</summary>
	public static FP SpringDamper(FP hertz, FP dampingRatio, FP position, FP velocity, FP timeStep) {
		var omega = 2 * FP.Pi * hertz;
		var omegaH = omega * timeStep;
		return (velocity - omega * omegaH * position) / (FP.One + 2 * dampingRatio * omegaH + omegaH * omegaH);
	}

	/// <summary>0.5 · rotate(quatA, relQ.s · axis + relQ.v × axis): the swing Jacobian axis used by the revolute and parallel joints.</summary>
	public static FVector3 PerpAxis(FQuaternion quatA, FQuaternion relQ, FVector3 axis) {
		var v = new FVector3(relQ.X, relQ.Y, relQ.Z);
		return FP.Half * (quatA * (relQ.W * axis + FVector3.Cross(v, axis)));
	}
}
