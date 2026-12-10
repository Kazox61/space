using FFS.Libraries.StaticEcs;
using Fixed32;
using Fixed64;
using Godot;
using Space.GameCore;
using static Space.GameCore.Core<Space.Client.ClientWorld>;

namespace Space.Client;

[GlobalClass]
public partial class CameraViewBehavior : EntityBehavior {
	[Export] private float _fov = 80.0f;
	private Camera3D _camera;
	[Export] private Node3D _visualRoot;
	[Export] private PackedScene _armsScene;
	public static CameraViewBehavior Local { get; private set; }
	private CanvasLayer _layer;
	private Control _arms;
	private SubViewport _armsViewport;
	private bool _wasGrounded;
	private bool _hasState;

	public override void _Ready() {
		_layer = new CanvasLayer { Layer = 1 };
		AddChild(_layer);
		_arms = _armsScene.Instantiate<Control>();
		_layer.AddChild(_arms);
		_armsViewport = _arms.GetNode<SubViewport>("SubViewport");
		_arms.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
		_layer.Visible = false;
		_armsViewport.RenderTargetUpdateMode = SubViewport.UpdateMode.Disabled;
		_arms.ProcessMode = ProcessModeEnum.Disabled;
	}

	public override void OnEntityAssigned(EntityGID entityGid) {
		OnEntityUpdate(entityGid);
	}

	public override void OnEntityRemoved(EntityGID entityGid) {
		SetLocal(false);
		_arms.Call("reset");
		_hasState = false;
		if (Local == this)
			Local = null;
	}

	public override void _ExitTree() {
		if (Local == this)
			Local = null;
	}

	public void LookDelta(Vector2 delta) => _arms.Call("set_look_delta", delta);
	public void Fire() => _arms.Call("fire");

	private void SetLocal(bool local) {
		_visualRoot.Visible = !local;
		_layer.Visible = local;
		_armsViewport.RenderTargetUpdateMode = local ? SubViewport.UpdateMode.Always : SubViewport.UpdateMode.Disabled;
		_arms.ProcessMode = local ? ProcessModeEnum.Inherit : ProcessModeEnum.Disabled;
		if (local) {
			if (_camera is null) {
				_camera = new Camera3D { Name = "FirstPersonCamera", Fov = _fov, Near = 0.05f };
				GetParent().AddChild(_camera);
			}
			_camera.Current = true;
			Local = this;
		} else {
			if (_camera is not null) {
				// Only the owned camera belongs to the main viewport. Remote cameras must not
				// become current through Godot's automatic camera selection during despawn.
				_camera.GetParent().RemoveChild(_camera);
				_camera.QueueFree();
				_camera = null;
			}
			if (Local == this)
				Local = null;
		}
	}


	public override void OnEntityUpdate(EntityGID entityGid) {
		if (!entityGid.TryUnpack<ClientWorld>(out var entity)) {
			return;
		}

		ref readonly var playerInfo = ref entity.Read<PlayerInfo>();

		var local = playerInfo.InputChannel == CLNT.Channel;
		SetLocal(local);
		if (!local)
			return;
		_camera.Position = Vector3.Up * FpsControls.EyeOffset.ToFloat();
		_camera.GlobalRotation = new Vector3(FpsInput.Current.Pitch, FpsInput.Current.Yaw, 0);
		ref readonly var mover = ref entity.Read<Mover>();
		_arms.Call("set_walking", mover.Grounded && new Vector2(mover.Velocity.X.ToFloat(), mover.Velocity.Z.ToFloat()).LengthSquared() > 0.01f);
		if (_hasState && !_wasGrounded && mover.Grounded)
			_arms.Call("ground_impact");
		_wasGrounded = mover.Grounded;
		_hasState = true;
	}
}
