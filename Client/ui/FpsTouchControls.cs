using Godot;

namespace Space.Client;

/// <summary>Each finger owns one role until release. UI touches never become mouse fire or look.</summary>
public partial class FpsTouchControls : Control {
	[Export] private Panel _fireButton;
	[Export] private Panel _jumpButton;
	[Export] private Label _desktopHint;
	private const float StickRadius = 120;
	private const float Deadzone = 0.2f;
	private int _moveFinger = -1;
	private int _lookFinger = -1;
	private int _fireFinger = -1;
	private int _jumpFinger = -1;
	private Vector2 _stickCenter;
	private Vector2 _stickTip;
	private Vector2 _moveOrigin;
	private Vector2 _lastLookPosition;
	private Rect2 _safeRect;
	private FpsInput _input;

	public override void _Ready() {
		_input = FpsInput.Current;
		Visible = _input.TouchControlsEnabled;
		_desktopHint.Visible = !Visible;
		SetProcessInput(Visible);
		Resized += LayoutControls;
		GetWindow().FocusExited += ResetTouches;
		LayoutControls();
	}

	public override void _ExitTree() {
		Resized -= LayoutControls;
		GetWindow().FocusExited -= ResetTouches;
		ResetTouches();
	}

	public override void _Notification(int what) {
		if (what == NotificationApplicationPaused || what == NotificationVisibilityChanged && !IsVisibleInTree()) {
			ResetTouches();
		}
	}

	private void LayoutControls() {
		ResetTouches();
		_safeRect = new Rect2(Vector2.Zero, Size);
		if (OS.HasFeature("mobile")) {
			var screenSafeArea = DisplayServer.GetDisplaySafeArea();
			var screenToLocal = GetGlobalTransformWithCanvas().AffineInverse() * GetViewport().GetScreenTransform().AffineInverse();
			var safe = screenToLocal * new Rect2(screenSafeArea.Position, screenSafeArea.Size);
			if (safe.HasArea())
				_safeRect = _safeRect.Intersection(safe);
		}
		// Keep controls inside the safe area, scaling down for small/portrait viewports.
		var scale = Mathf.Min(1, Mathf.Min(_safeRect.Size.X / 1000, _safeRect.Size.Y / 700));
		_fireButton.Size = new Vector2(180, 180) * scale;
		_fireButton.Position = _safeRect.End - new Vector2(260, 280) * scale;
		_jumpButton.Size = new Vector2(150, 150) * scale;
		_jumpButton.Position = _safeRect.End - new Vector2(245, 480) * scale;
		_stickCenter = DefaultStickCenter();
		_stickTip = _stickCenter;
		QueueRedraw();
	}

	private float Radius => Mathf.Min(StickRadius, Mathf.Min(_safeRect.Size.X, _safeRect.Size.Y) * 0.17f);
	private Vector2 DefaultStickCenter() => _safeRect.Position + new Vector2(_safeRect.Size.X * 0.18f, _safeRect.Size.Y * 0.76f);
	public void ResetTouches() {
		_moveFinger = _lookFinger = _fireFinger = _jumpFinger = -1;
		_input?.ResetTouch();
		_stickCenter = DefaultStickCenter();
		_stickTip = _stickCenter;
		if (_fireButton is not null)
			_fireButton.Modulate = Colors.White;
		if (_jumpButton is not null)
			_jumpButton.Modulate = Colors.White;
		QueueRedraw();
	}

	public override void _Input(InputEvent inputEvent) {
		if (!IsVisibleInTree() || _input is null)
			return;
		if (inputEvent is InputEventScreenTouch touch) {
			var position = GetGlobalTransformWithCanvas().AffineInverse() * touch.Position;
			if (!touch.Pressed || touch.Canceled) {
				ReleaseFinger(touch.Index, touch.Canceled);
			} else if (!_safeRect.HasPoint(position)) {
				// Screen edges reserved for device UI must not acquire a control finger.
			} else if (_fireButton.GetRect().HasPoint(position)) {
				if (_fireFinger < 0) {
					_fireFinger = touch.Index;
					_input.SetTouchFire(true);
					_fireButton.Modulate = new Color(1, 0.7f, 0.3f);
				}
			} else if (_jumpButton.GetRect().HasPoint(position)) {
				if (_jumpFinger < 0) {
					_jumpFinger = touch.Index;
					_input.TouchJump();
					_jumpButton.Modulate = new Color(0.6f, 0.9f, 1);
				}
			} else if (position.X < _safeRect.GetCenter().X) {
				if (_moveFinger < 0) {
					_moveFinger = touch.Index;
					_moveOrigin = position;
					_stickCenter = position.Clamp(_safeRect.Position + Vector2.One * Radius, _safeRect.End - Vector2.One * Radius);
					UpdateStick(position);
				}
			} else if (_lookFinger < 0) {
				_lookFinger = touch.Index;
				_lastLookPosition = position;
			}
			GetViewport().SetInputAsHandled();
		} else if (inputEvent is InputEventScreenDrag drag) {
			var position = GetGlobalTransformWithCanvas().AffineInverse() * drag.Position;
			if (drag.Index == _moveFinger)
				UpdateStick(position);
			else if (drag.Index == _lookFinger) {
				_input.TouchLook((position - _lastLookPosition) / Mathf.Max(Size.Y, 1));
				_lastLookPosition = position;
			}
			GetViewport().SetInputAsHandled();
		}
	}

	private void UpdateStick(Vector2 position) {
		// The visual center is clamped, but movement stays relative to the actual initial
		// finger position so touching near an edge cannot immediately start moving.
		var offset = (position - _moveOrigin).LimitLength(Radius);
		_stickTip = _stickCenter + offset;
		var amount = offset.Length() / Mathf.Max(Radius, 1);
		_input.SetTouchMovement(amount <= Deadzone ? Vector2.Zero : offset.Normalized() * ((amount - Deadzone) / (1 - Deadzone)));
		QueueRedraw();
	}

	private void ReleaseFinger(int finger, bool canceled) {
		if (finger == _moveFinger) {
			_moveFinger = -1;
			_input.SetTouchMovement(Vector2.Zero);
			_stickCenter = DefaultStickCenter();
			_stickTip = _stickCenter;
			QueueRedraw();
		}
		if (finger == _lookFinger)
			_lookFinger = -1;
		if (finger == _fireFinger) {
			_fireFinger = -1;
			if (canceled)
				_input.CancelTouchFire();
			else
				_input.SetTouchFire(false);
			_fireButton.Modulate = Colors.White;
		}
		if (finger == _jumpFinger) {
			_jumpFinger = -1;
			if (canceled)
				_input.CancelTouchJump();
			_jumpButton.Modulate = Colors.White;
		}
	}

	public override void _Draw() {
		DrawCircle(_stickCenter, Radius, new Color(0.1f, 0.1f, 0.1f, 0.35f));
		DrawArc(_stickCenter, Radius, 0, Mathf.Tau, 64, new Color(1, 1, 1, 0.45f), 5, true);
		DrawCircle(_stickTip, Radius * 0.4f, new Color(1, 1, 1, _moveFinger < 0 ? 0.35f : 0.65f));
	}
}
