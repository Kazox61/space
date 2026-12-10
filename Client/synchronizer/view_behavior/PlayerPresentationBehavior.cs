using FFS.Libraries.StaticEcs;
using Fixed32;
using Fixed64;
using Godot;
using Shenanicode.Rollback;
using Space.GameCore;
using static Space.GameCore.Core<Space.Client.ClientWorld>;

namespace Space.Client;

[GlobalClass]
public partial class PlayerPresentationBehavior : EntityBehavior {
	private static readonly StringName s_idleState = "idle";
	private static readonly StringName s_runState = "run";
	private static readonly StringName s_jumpState = "jump";
	private static readonly StringName s_fallState = "fall";

	[Export] private Node3D _visualRoot;
	[Export] private PlayerSkin _skin;
	[Export] private AudioStreamPlayer3D _footstepAudio;
	[Export] private AudioStreamPlayer3D _impactAudio;
	[Export] private PackedScene _jumpParticlesScene;
	[Export] private PackedScene _landParticlesScene;

	private bool _hasPreviousState;
	private bool _isAssigned;
	private bool _wasGrounded;
	private int _lastAttackTick = -1;
	private float _previousVerticalVelocity;
	private float _targetYaw;
	private float _tilt;
	private StringName _currentState;

	public override void _Ready() {
		_skin.Footstep += OnFootstep;
	}

	public override void OnEntityAssigned(EntityGID entityGid) {
		ResetPresentation();
		_isAssigned = true;
		UpdateFromEntity(entityGid, false);
	}

	public override void OnEntityRemoved(EntityGID entityGid) {
		_isAssigned = false;
		ResetPresentation();
	}

	public override void OnEntityUpdate(EntityGID entityGid) {
		UpdateFromEntity(entityGid, true);
	}

	private void UpdateFromEntity(EntityGID entityGid, bool playTransitions) {
		if (!entityGid.TryUnpack<ClientWorld>(out var entity) || !entity.Has<Mover>() || !entity.Has<PlayerInfo>()) {
			return;
		}

		ref readonly var mover = ref entity.Read<Mover>();
		ref readonly var playerInfo = ref entity.Read<PlayerInfo>();
		var inputState = S.GetInput<PlayerInput>(channel: playerInfo.InputChannel);
		var input = inputState.LastFresh();
		var velocity = new Vector3(
			mover.Velocity.X.ToFloat(),
			mover.Velocity.Y.ToFloat(),
			mover.Velocity.Z.ToFloat()
		);
		var movementInput = new Vector2(input.MoveX.ToFloat(), input.MoveY.ToFloat());
		var isMoving = movementInput.LengthSquared() > 0.01f;
		var isAttacking = TryFindLatestAttack(entity, out var attackAim, out var attackTick);
		var delta = (float)GetProcessDeltaTime();

		if (input.FirstPerson) {
			_targetYaw = input.LookYaw.ToFloat() + Mathf.Pi;
		} else if (isAttacking) {
			_targetYaw = -attackAim.Orthogonal().Angle() + _skin.AimYawOffsetRadians;
		} else if (isMoving) {
			_targetYaw = -movementInput.Orthogonal().Angle();
		}

		var rotation = _visualRoot.Rotation;
		rotation.Y = Mathf.LerpAngle(rotation.Y, _targetYaw, Mathf.Clamp(6.0f * delta, 0.0f, 1.0f));
		_visualRoot.Rotation = rotation;

		var angleDifference = Mathf.AngleDifference(rotation.Y, _targetYaw);
		_tilt = Mathf.MoveToward(_tilt, angleDifference, 2.0f * delta);
		_skin.SetTilt(_tilt);

		var state = mover.Grounded
			? (isMoving ? s_runState : s_idleState)
			: (velocity.Y > 0.05f ? s_jumpState : s_fallState);
		if (_currentState != state) {
			_currentState = state;
			_skin.SetState(state);
		}
		if (isAttacking && attackTick > _lastAttackTick) {
			_lastAttackTick = attackTick;
			// Visual state only: the attack sound comes from FxPlayer, deduplicated across rollbacks.
			_skin.PlayAttack();
		}

		if (playTransitions && _hasPreviousState) {
			if (_wasGrounded && !mover.Grounded && velocity.Y > 0.05f) {
				SpawnParticles(_jumpParticlesScene);
				_skin.PlaySquash(1.2f, 0.1f);
			} else if (!_wasGrounded && mover.Grounded && _previousVerticalVelocity < -0.05f) {
				PlayLandingFeedback(_previousVerticalVelocity);
			}
		}

		_wasGrounded = mover.Grounded;
		_previousVerticalVelocity = velocity.Y;
		_hasPreviousState = true;
	}

	/// <summary>
	/// The newest attack this player still has in flight. Read from the simulation's
	/// <see cref="PendingShot"/>s rather than the input: a remote player's input reaches this client
	/// ticks late, so it is never fresh at the tick being shown, but the re-simulated shot stays queued
	/// for the whole <see cref="CharacterRes.AttackDelay"/>, which is also how long the player faces its aim.
	/// </summary>
	private static bool TryFindLatestAttack(W.Entity player, out Vector2 aim, out int attackTick) {
		aim = default;
		attackTick = -1;
		var playerGid = player.GID;
		foreach (var shot in W.Query<All<PendingShot, W.Link<Shooter>>>().Entities()) {
			if (shot.Read<W.Link<Shooter>>().Value != playerGid) {
				continue;
			}

			ref readonly var pending = ref shot.Read<PendingShot>();
			if (pending.AttackTick > attackTick) {
				attackTick = pending.AttackTick;
				aim = new Vector2(pending.Aim.X.ToFloat(), pending.Aim.Z.ToFloat());
			}
		}
		return attackTick >= 0;
	}

	private void PlayLandingFeedback(float verticalVelocity) {
		var intensity = Mathf.Remap(Mathf.Clamp(Mathf.Abs(verticalVelocity), 0.0f, 12.0f), 0.0f, 12.0f, 0.5f, 1.0f);
		_impactAudio.VolumeDb = Mathf.LinearToDb(intensity);
		_impactAudio.Play();
		SpawnParticles(_landParticlesScene);
		_skin.PlaySquash(0.7f, 0.08f);
	}

	private void SpawnParticles(PackedScene scene) {
		if (scene?.Instantiate() is not GpuParticles3D particles) {
			return;
		}

		var world = _visualRoot.GetParent()?.GetParent();
		if (world is null) {
			particles.QueueFree();
			return;
		}

		world.AddChild(particles);
		particles.GlobalTransform = _visualRoot.GlobalTransform;
	}

	private void OnFootstep(float intensity) {
		if (!_isAssigned) {
			return;
		}

		_footstepAudio.VolumeDb = Mathf.LinearToDb(Mathf.Clamp(intensity, 0.01f, 1.0f));
		_footstepAudio.Play();
	}

	private void ResetPresentation() {
		_hasPreviousState = false;
		_wasGrounded = false;
		_lastAttackTick = -1;
		_previousVerticalVelocity = 0.0f;
		_targetYaw = 0.0f;
		_tilt = 0.0f;
		_currentState = default;
		_visualRoot.Rotation = Vector3.Zero;
		_footstepAudio.Stop();
		_impactAudio.Stop();
		_skin.ResetPresentation();
	}
}
