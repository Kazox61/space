using Fixed64;
using Godot;
using Space.GameCore;

namespace Space.Client;

/// <summary>Render-rate mouse/touch look. Only absolute quantized angles enter the tick input stream.</summary>
public partial class FpsInput : Node {
	[Export] public float Sensitivity = 0.0025f;
	/// <summary>Radians turned by a touch swipe one screen-height long.</summary>
	[Export] public float TouchSensitivity = 3.0f;
	public bool TouchControlsEnabled { get; private set; }
	public static FpsInput Current { get; private set; }
	public float Yaw { get; private set; }
	public float Pitch { get; private set; }
	private bool _pendingFire;
	private FP _fireYaw;
	private FP _firePitch;
	private bool _suppressCapturePress;
	private Vector2 _touchMovement;
	private bool _touchFireHeld;
	private bool _pendingTouchJump;
	private bool _focused = true;
	private bool _previousTouchEmulation;

	public override void _Ready() {
		Current = this;
		var mobile = OS.HasFeature("mobile") || OS.HasFeature("android") || OS.HasFeature("ios");
		var preview = System.Array.IndexOf(OS.GetCmdlineUserArgs(), "--touch-controls") >= 0;
		TouchControlsEnabled = mobile || preview;
		_previousTouchEmulation = Input.EmulateTouchFromMouse;
		if (preview && !mobile)
			Input.EmulateTouchFromMouse = true;
		Input.MouseMode = TouchControlsEnabled ? Input.MouseModeEnum.Visible : Input.MouseModeEnum.Captured;
		GetWindow().FocusExited += OnFocusExited;
		GetWindow().FocusEntered += OnFocusEntered;
	}

	public override void _ExitTree() {
		GetWindow().FocusExited -= OnFocusExited;
		GetWindow().FocusEntered -= OnFocusEntered;
		ReleaseMouse();
		Input.EmulateTouchFromMouse = _previousTouchEmulation;
		if (Current == this)
			Current = null;
	}

	private void ReleaseMouse() {
		Input.MouseMode = Input.MouseModeEnum.Visible;
		_pendingFire = false;
		_suppressCapturePress = false;
		ResetTouch();
	}

	private void OnFocusExited() {
		_focused = false;
		ReleaseMouse();
	}

	private void OnFocusEntered() => _focused = true;

	public void ResetTouch() {
		_touchMovement = Vector2.Zero;
		_touchFireHeld = false;
		_pendingTouchJump = false;
		if (TouchControlsEnabled)
			_pendingFire = false;
	}

	public void SetTouchMovement(Vector2 movement) => _touchMovement = movement.LimitLength();
	public void TouchJump() => _pendingTouchJump = true;
	public void CancelTouchJump() => _pendingTouchJump = false;
	public void CancelTouchFire() {
		_touchFireHeld = false;
		_pendingFire = false;
	}
	public void SetTouchFire(bool pressed) {
		if (pressed && !_touchFireHeld)
			QueueFire();
		_touchFireHeld = pressed;
	}

	public void TouchLook(Vector2 screenFraction) => ApplyLook(screenFraction * TouchSensitivity);

	private void QueueFire() {
		_pendingFire = true;
		_fireYaw = Quantize(Yaw);
		_firePitch = Quantize(Pitch);
	}

	private void ApplyLook(Vector2 radians) {
		var previous = new Vector2(Yaw, Pitch);
		Yaw = Mathf.Wrap(Yaw - radians.X, -Mathf.Pi, Mathf.Pi);
		Pitch = Mathf.Clamp(Pitch - radians.Y, -FpsControls.PitchLimit.ToFloat(), FpsControls.PitchLimit.ToFloat());
		CameraViewBehavior.Local?.LookDelta(new Vector2(Mathf.AngleDifference(previous.X, Yaw), Pitch - previous.Y));
	}

	public override void _UnhandledInput(InputEvent inputEvent) {
		// Touch events have their own multi-finger router; emulated mouse events must never fire.
		if (TouchControlsEnabled || !_focused)
			return;
		if (inputEvent is InputEventKey { Pressed: true, Keycode: Key.Escape }) {
			ReleaseMouse();
			GetViewport().SetInputAsHandled();
		} else if (inputEvent is InputEventMouseButton { Pressed: true, ButtonIndex: MouseButton.Left }) {
			if (Input.MouseMode != Input.MouseModeEnum.Captured) {
				Input.MouseMode = Input.MouseModeEnum.Captured;
				_suppressCapturePress = true;
			} else {
				QueueFire();
			}
			GetViewport().SetInputAsHandled();
		} else if (inputEvent is InputEventMouseButton { Pressed: false, ButtonIndex: MouseButton.Left }) {
			_suppressCapturePress = false;
		} else if (inputEvent is InputEventMouseMotion motion && Input.MouseMode == Input.MouseModeEnum.Captured) {
			ApplyLook(motion.ScreenRelative * Sensitivity);
		}
	}

	public PlayerInput Sample(Vector2 movement, bool jump) {
		var active = _focused && (TouchControlsEnabled || Input.MouseMode == Input.MouseModeEnum.Captured);
		if (TouchControlsEnabled && _touchMovement.LengthSquared() > 0)
			movement = _touchMovement;
		var heldFire = TouchControlsEnabled ? _touchFireHeld : !_suppressCapturePress && Input.IsMouseButtonPressed(MouseButton.Left);
		var fire = active && (TouchControlsEnabled || !_suppressCapturePress) && (_pendingFire || heldFire);
		return new PlayerInput {
			FirstPerson = true,
			MoveX = active ? movement.X.ToFP() : FP.Zero,
			MoveY = active ? movement.Y.ToFP() : FP.Zero,
			LookYaw = Quantize(Yaw),
			LookPitch = Quantize(Pitch),
			ShotYaw = _pendingFire ? _fireYaw : Quantize(Yaw),
			ShotPitch = _pendingFire ? _firePitch : Quantize(Pitch),
			Fire = fire,
			Jump = active && (jump || _pendingTouchJump),
		};
	}

	public void Accepted() {
		_pendingFire = false;
		_pendingTouchJump = false;
	}
	private static FP Quantize(float radians) => FP.FromRatio(Mathf.RoundToInt(radians * 4096), 4096);
}
