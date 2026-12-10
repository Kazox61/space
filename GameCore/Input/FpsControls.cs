using Fixed64;

namespace Space.GameCore;

/// <summary>Shared deterministic camera conventions: Godot forward is -Z, positive yaw turns left.</summary>
public static class FpsControls {
	public static readonly FP EyeOffset = FP.FromRatio(3, 5);
	public static readonly FP PitchLimit = FP.FromRatio(14, 10);
	public static readonly FP FireInterval = FP.FromRatio(1, 5);

	public static FVector2 Move(FP x, FP z, FP yaw) {
		var stick = FVector2.NormalizeSafe(new FVector2(x, z));
		var sin = FP.Sin(yaw);
		var cos = FP.Cos(yaw);
		return new FVector2(cos * stick.X + sin * stick.Y, -sin * stick.X + cos * stick.Y);
	}

	public static FVector3 Aim(FP yaw, FP pitch) {
		pitch = FP.Clamp(pitch, -PitchLimit, PitchLimit);
		var cosPitch = FP.Cos(pitch);
		return FVector3.NormalizeSafe(new FVector3(-FP.Sin(yaw) * cosPitch, FP.Sin(pitch), -FP.Cos(yaw) * cosPitch));
	}
}
