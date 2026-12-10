using FFS.Libraries.StaticEcs;
using Fixed;
using Fixed32;
using Shenanicode.Rollback;

namespace Space.GameCore;

public abstract partial class Core<TWorld> where TWorld : struct, ISessionType, IWorldType {
	/// <summary>
	/// FPS fire uses absolute yaw/pitch, immediate release and a rollback-owned cooldown. Legacy
	/// directional attacks retain their animation delay. Only fresh input may start an attack.
	/// Reports <see cref="FxKind.AttackStarted"/> when queuing and <see cref="FxKind.ShotReleased"/> when
	/// releasing, both keyed by the attack tick.
	/// </summary>
	public struct ShootSystem : ISystem {
		public void Update() {
			W.Query().For(static (W.Entity playerEntity, ref PlayerInfo playerInfo, ref Transform transform) => {
				var input = S.GetInput<PlayerInput>(channel: playerInfo.InputChannel);
				// The attack is edge-triggered: a predicted tick carries the last input forward (Aged), so
				// reading it with LastFresh would queue a ghost shot on every predicted tick after a remote
				// player's attack arrives.
				var attackInput = input.FreshOrDefault();

				if (attackInput.FirstPerson) {
					if (!attackInput.Fire)
						return;
					foreach (var shot in W.Query<All<PendingShot, W.Link<Shooter>>>().Entities()) {
						ref readonly var pendingShot = ref shot.Read<PendingShot>();
						if (pendingShot.FirstPerson && pendingShot.CooldownUntil > S.CurrentTick
							&& shot.Read<W.Link<Shooter>>().Value == playerEntity.GID)
							return;
					}
				}
				var legacyAim = Fixed64.FVector2.NormalizeSafe(new Fixed64.FVector2(attackInput.AttackX, attackInput.AttackY));
				var aim = attackInput.FirstPerson
					? FpsControls.Aim(attackInput.ShotYaw, attackInput.ShotPitch)
					: new Fixed64.FVector3(legacyAim.X, Fixed64.FP.Zero, legacyAim.Y);
				if (Fixed64.FVector3.LengthSqr(aim) < Fixed64.FP.CalculationsEpsilonSqr) {
					return;
				}

				var delay = attackInput.FirstPerson ? Fixed64.FP.Zero : Systems.GetResource<CharacterRes>().AttackDelay;
				var queuedShot = W.NewEntity<Default>().Set(new PendingShot {
					Aim = aim,
					FirstPerson = attackInput.FirstPerson,
					CooldownUntil = attackInput.FirstPerson ? S.CurrentTick + Fixed64.FP.CeilToInt(FpsControls.FireInterval * S.TickRate) : 0,
					TimeRemaining = delay,
					AttackTick = S.CurrentTick,
				});
				queuedShot.Set(new W.Link<Shooter>(playerEntity));

				RecordFx(new FxEvent {
					Kind = FxKind.AttackStarted,
					Channel = playerInfo.InputChannel,
					KeyTick = S.CurrentTick,
					Position = transform.Position,
					Direction = aim,
				});
			});

			foreach (var queuedShot in W.Query<All<PendingShot, W.Link<Shooter>>>().Entities()) {
				ref var pending = ref queuedShot.Ref<PendingShot>();
				ref readonly var shooterLink = ref queuedShot.Read<W.Link<Shooter>>();
				if (pending.FirstPerson && pending.Released) {
					if (S.CurrentTick >= pending.CooldownUntil)
						queuedShot.Destroy();
					continue;
				}
				pending.TimeRemaining -= Const.DeltaTime;
				if (pending.TimeRemaining > Fixed64.FP.Zero) {
					continue;
				}

				if (!shooterLink.Value.TryUnpack<TWorld>(out var playerEntity)
					|| !playerEntity.Has<PlayerInfo>() || !playerEntity.Has<Transform>()) {
					queuedShot.Destroy();
					continue;
				}

				ref readonly var playerInfo = ref playerEntity.Read<PlayerInfo>();
				ref readonly var transform = ref playerEntity.Read<Transform>();
				var direction = pending.Aim;
				var res = Systems.GetResource<CharacterRes>();

				// Spawn a bit ahead of the player's own center so the muzzle isn't buried in their capsule.
				var spawnPosition = pending.FirstPerson
					? transform.Position + Fixed64.FVector3.Up * FpsControls.EyeOffset
					: transform.Position + direction * res.ProjectileSpawnOffset;
				// Sweep the projectile to the eye from the capsule center: an overhanging obstruction must not
				// let the firing origin cross geometry. No forward muzzle offset is used for FPS shots.
				var firingFilter = Filter.Default;
				firingFilter.GroupIndex = Filter.SelfGroup(playerInfo.InputChannel);
				if (pending.FirstPerson && PhysicsQueries.CastShapeClosest(W.GetResource<BroadPhase>(),
					new FWorldTransform(new FPos(transform.Position.X, transform.Position.Y, transform.Position.Z), Fixed32.FQuaternion.Identity),
					ShapeProxy.MakePoint(FVector3.Zero, FP.FromRatio(1, 20)),
					(spawnPosition - transform.Position).To32(), firingFilter, QuerySensorMode.Exclude, out _)) {
					pending.Released = true;
					continue;
				}
				var rotation = Fixed64.FQuaternion.LookRotation(direction, Fixed64.FVector3.Up);
				var worldTransform = new FWorldTransform(new FPos(spawnPosition.X, spawnPosition.Y, spawnPosition.Z), rotation.To32());

				var projectileTransform = new Transform();
				projectileTransform.SetFromWorldTransform(worldTransform);

				var projectile = W.NewEntity<Projectile>();
				projectile.Set(projectileTransform);
				projectile.Set(new W.Link<Shooter>(playerEntity));
				projectile.Set(new ProjectileRange { Remaining = pending.FirstPerson ? 60.ToFP() : res.ProjectileMaxRange.To32() });
				projectile.Set(new ProjectileOrigin { SpawnTick = S.CurrentTick, Channel = playerInfo.InputChannel });

				BodyOperations.CreateBody(projectile, BodyType.Kinematic, worldTransform);
				BodyOperations.SetBullet(projectile, true);
				BodyOperations.SetLinearVelocity(projectile, (direction * (pending.FirstPerson ? Fixed64.FP.FromRatio(60, 1) : res.ProjectileSpeed)).To32());

				var shape = Shape.MakeSphere(FVector3.Zero, pending.FirstPerson ? FP.FromRatio(1, 20) : res.ProjectileRadius.To32());
				shape.EnableContactEvents = true;
				// So this projectile never collides with its own shooter once players have a Shape too.
				shape.Filter.GroupIndex = Filter.SelfGroup(playerInfo.InputChannel);
				ShapeFactory.CreateShape(projectile, shape);

				RecordFx(new FxEvent {
					Kind = FxKind.ShotReleased,
					Channel = playerInfo.InputChannel,
					KeyTick = pending.AttackTick,
					Position = spawnPosition,
					Direction = direction,
				});
				if (pending.FirstPerson)
					pending.Released = true;
				else
					queuedShot.Destroy();
			}
		}
	}
}
