using System;
using Godot;
using Space.Client;
using Space.GameCore;
using static Space.GameCore.Core<Space.Client.ClientWorld>;

namespace Space.Tests;

/// <summary>Engine-side input and view lifecycle regression checks, run with fps_smoke.gd.</summary>
public partial class FpsSmokeTest : Node {
	public override async void _Ready() {
		try {
			var game = GD.Load<PackedScene>("res://client_game.tscn").Instantiate();
			AddChild(game);
			await ToSignal(GetTree().CreateTimer(4), SceneTreeTimer.SignalName.Timeout);
			var input = FpsInput.Current;
			Check(CameraViewBehavior.Local is not null, "local view assigned");
			Check(GetViewport().GetCamera3D()?.Fov == 80, "owned FPS camera active");
			var touchControls = game.GetNode<FpsTouchControls>("FpsHud/TouchControls");
			Check(touchControls.Visible == input.TouchControlsEnabled, "touch UI visibility matches input mode");
			if (input.TouchControlsEnabled) {
				CheckTouchControls(touchControls, input);
				CheckCanceledTouchRetry(game as ClientGame, input);
			} else {
				CheckDesktopInput(input);
			}
			await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
			CameraViewBehavior.Local.Fire();
			await ToSignal(GetTree().CreateTimer(0.1), SceneTreeTimer.SignalName.Timeout);
			var local = CameraViewBehavior.Local;
			var localGid = local.GetParent<EntityView>().EntityGid;
			var remoteGid = W.NewEntity(new Player { InputChannel = 99 }).GID;
			var remoteView = GD.Load<PackedScene>("res://entity/player.tscn").Instantiate<EntityView>();
			AddChild(remoteView);
			remoteView.AssignEntity(remoteGid);
			Check(GetViewport().GetCamera3D() == local.GetParent().GetNode<Camera3D>("FirstPersonCamera"), "remote assignment cannot take camera ownership");
			local.OnEntityRemoved(localGid);
			Check(GetViewport().GetCamera3D() is null, "local removal cannot select a remote camera");
			local.OnEntityAssigned(localGid);
			remoteView.RemoveEntity();
			remoteView.QueueFree();
			GD.Print(input.TouchControlsEnabled ? "FPS_TOUCH_SMOKE_OK" : "FPS_ENGINE_SMOKE_OK");
			GetTree().Quit();
		} catch (Exception exception) {
			GD.PushError(exception.ToString());
			GetTree().Quit(1);
		}
	}

	private void CheckDesktopInput(FpsInput input) {
		input._UnhandledInput(new InputEventKey { Keycode = Key.Escape, Pressed = true });
		var press = new InputEventMouseButton { ButtonIndex = MouseButton.Left, Pressed = true };
		Input.ParseInputEvent(press);
		input._UnhandledInput(press);
		Check(Input.MouseMode == Input.MouseModeEnum.Captured, "click captures mouse");
		Check(!input.Sample(Vector2.Zero, false).Fire, "capture press cannot fire");
		var release = new InputEventMouseButton { ButtonIndex = MouseButton.Left, Pressed = false };
		Input.ParseInputEvent(release);
		input._UnhandledInput(release);
		input._UnhandledInput(press);
		var clicked = input.Sample(Vector2.Zero, false);
		Check(clicked.Fire, "next click fires");
		input._UnhandledInput(new InputEventMouseMotion { ScreenRelative = new Vector2(-80, -40) });
		var turned = input.Sample(new Vector2(0, -1), false);
		Check(turned.LookYaw != clicked.LookYaw, "look changes while click waits for acceptance");
		Check(turned.ShotYaw == clicked.ShotYaw, "pending click keeps original shot aim");
		input.Accepted();
		input._UnhandledInput(release);
		Check(!input.Sample(Vector2.Zero, false).Fire, "accepted click is consumed");
	}

	private void CheckTouchControls(FpsTouchControls controls, FpsInput input) {
		Check(Input.MouseMode == Input.MouseModeEnum.Visible, "mobile input does not capture the mouse");
		var fire = controls.GetNode<Panel>("Fire").GetRect().GetCenter();
		var jump = controls.GetNode<Panel>("Jump").GetRect().GetCenter();
		var move = controls.Size * new Vector2(0.2f, 0.7f);
		var look = controls.Size * new Vector2(0.6f, 0.3f);
		void Touch(int finger, Vector2 position, bool pressed) => GetViewport().PushInput(new InputEventScreenTouch {
			Index = finger,
			Position = controls.GetGlobalTransformWithCanvas() * position,
			Pressed = pressed,
		}, true);
		void Drag(int finger, Vector2 position) => GetViewport().PushInput(new InputEventScreenDrag {
			Index = finger,
			Position = controls.GetGlobalTransformWithCanvas() * position,
		}, true);
		Touch(0, move, true);
		Drag(0, move + new Vector2(70, -70));
		Touch(1, look, true);
		var yaw = input.Yaw;
		Drag(1, look + new Vector2(50, -20));
		Check(input.Yaw != yaw, "right-side drag turns camera");
		Touch(2, fire, true);
		Touch(3, jump, true);
		var sample = input.Sample(Vector2.Zero, false);
		Check(sample.MoveX > Fixed64.FP.Zero && sample.MoveY < Fixed64.FP.Zero && sample.Fire && sample.Jump, "four fingers can move, look, fire and jump together");
		var fireYaw = sample.ShotYaw;
		Drag(2, fire + new Vector2(-500, -100));
		Check(input.Yaw != yaw && input.Sample(Vector2.Zero, false).ShotYaw == fireYaw, "fire finger does not become look input");
		Touch(2, fire, false);
		Touch(3, jump, false);
		Drag(1, look + new Vector2(120, -30));
		sample = input.Sample(Vector2.Zero, false);
		Check(sample.Fire && sample.Jump && sample.ShotYaw == fireYaw, "short fire/jump taps survive until accepted without freezing look");
		input.Accepted();
		Check(!input.Sample(Vector2.Zero, false).Fire && !input.Sample(Vector2.Zero, false).Jump, "accepted taps consumed");
		Touch(2, fire, true);
		input.Accepted();
		Check(input.Sample(Vector2.Zero, false).Fire, "held touch continues firing after acceptance");
		var beforeButtonDrag = input.Yaw;
		Drag(2, fire + new Vector2(-500, -100));
		Check(input.Yaw == beforeButtonDrag, "dragging a button finger never rotates the camera");
		Touch(0, move, false);
		Touch(1, look, false);
		Touch(2, fire, false);
		input.Accepted();
		sample = input.Sample(Vector2.Zero, false);
		Check(sample.MoveX == Fixed64.FP.Zero && sample.MoveY == Fixed64.FP.Zero && !sample.Fire, "releases stop movement and firing");
		Touch(0, move, true);
		Touch(2, fire, true);
		Touch(3, jump, true);
		controls.ResetTouches();
		sample = input.Sample(Vector2.Zero, false);
		Check(!sample.Fire && !sample.Jump && sample.MoveX == Fixed64.FP.Zero, "focus/resize reset clears every pending touch");
		Touch(2, fire, true);
		GetViewport().PushInput(new InputEventScreenTouch { Index = 2, Pressed = false, Canceled = true }, true);
		Touch(3, jump, true);
		GetViewport().PushInput(new InputEventScreenTouch { Index = 3, Pressed = false, Canceled = true }, true);
		Check(!input.Sample(Vector2.Zero, false).Fire && !input.Sample(Vector2.Zero, false).Jump, "OS cancellation discards unaccepted taps");
		var originalSize = controls.Size;
		controls.Size = new Vector2(800, 600);
		Check(new Rect2(Vector2.Zero, controls.Size).Encloses(controls.GetNode<Panel>("Fire").GetRect()), "fire button fits smaller viewport");
		Check(new Rect2(Vector2.Zero, controls.Size).Encloses(controls.GetNode<Panel>("Jump").GetRect()), "jump button fits smaller viewport");
		controls.Size = originalSize;
		Touch(0, new Vector2(1, 1), true);
		Check(input.Sample(Vector2.Zero, false).MoveX == Fixed64.FP.Zero, "clamped edge joystick cannot move until dragged");
		Touch(0, new Vector2(1, 1), false);
	}

	private static void CheckCanceledTouchRetry(ClientGame game, FpsInput input) {
		// Two client updates at the same clock time exercise the actual Duplicate retry path.
		game._Process(0);
		input.TouchJump();
		game._Process(0);
		Check(input.Sample(Vector2.Zero, false).Jump, "duplicate tick retains touch jump");
		input.CancelTouchJump();
		game._Process(0.02);
		Check(!S.GetInput<PlayerInput>(CLNT.Channel).Data.Jump, "canceled jump cannot survive in client retry buffer");
	}

	private static void Check(bool passed, string message) {
		if (!passed)
			throw new InvalidOperationException($"FPS smoke failed: {message}");
	}
}
