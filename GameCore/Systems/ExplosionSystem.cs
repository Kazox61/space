using FFS.Libraries.StaticEcs;
using Fixed;
using Fixed64;
using Shenanicode.Rollback;

namespace Space.GameCore;

public abstract partial class Core<TWorld> where TWorld : struct, ISessionType, IWorldType {
	/// <summary>
	/// Detonates <see cref="Explosive"/> entities when they die: a physics explosion pushes dynamic
	/// bodies (<see cref="PhysicsExplosion"/>), everything with <see cref="Health"/> in range takes
	/// damage that falls off with distance, and an <see cref="FxKind.Explosion"/> effect is
	/// reported. Damaged barrels go off one tick later through the usual DamageSystem path, so
	/// clusters chain-react.
	///
	/// Runs before <see cref="DeathSystem"/>, which reads <see cref="DeadEvent"/> last and destroys
	/// the barrel; the explosion is centered on the barrel's center of mass.
	/// </summary>
	public struct ExplosionSystem : ISystem {
		private EventReceiver<TWorld, DeadEvent> receiver;

		public void Init() {
			receiver = W.RegisterEventReceiver<DeadEvent>();
		}

		public void Update() {
			foreach (var e in receiver) {
				if (!e.Value.Gid.TryUnpack<TWorld>(out var entity) || !entity.Has<Explosive>() || !entity.Has<Body>()) {
					continue;
				}
				ref var explosive = ref entity.Ref<Explosive>();
				if (explosive.Detonated) {
					continue;
				}
				explosive.Detonated = true;
				Detonate(entity, explosive.Key);
			}
		}

		private static void Detonate(W.Entity barrel, ushort key) {
			var res = Systems.GetResource<ExplosiveRes>();
#pragma warning disable FFSECS0042 // Update checks Has<Body> before calling this.
			var center = barrel.Read<Body>().Center;
#pragma warning restore FFSECS0042

			var def = ExplosionDef.Default;
			def.Position = center;
			def.Radius = res.Radius.To32();
			def.Falloff = res.Falloff.To32();
			def.ImpulsePerArea = res.ImpulsePerArea.To32();
			PhysicsExplosion.Explode(W.GetResource<BroadPhase>(), def);

			// Characters have no body, so damage goes by distance to each entity's own position.
			var centerVector = new FVector3(center.X, center.Y, center.Z);
			var reach = res.Radius + res.Falloff;
			foreach (var target in W.Query<All<Health, Transform>>().Entities()) {
				if (target == barrel) {
					continue;
				}
				var distance = FVector3.Length(target.Read<Transform>().Position - centerVector);
				if (distance > reach) {
					continue;
				}
				var scale = distance <= res.Radius || res.Falloff <= FP.Zero
					? FP.One
					: (reach - distance) / res.Falloff;
				var amount = FP.CeilToInt(res.Damage * scale);
				if (amount > 0) {
					W.SendEvent(new DamageEvent { Amount = amount, Target = target.GID, Source = barrel.GID });
				}
			}

			RecordFx(new FxEvent {
				Kind = FxKind.Explosion,
				Channel = key,
				KeyTick = 0,
				Position = centerVector,
				Direction = FVector3.Up,
			});
		}
	}
}
