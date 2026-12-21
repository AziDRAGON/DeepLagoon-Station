using Content.Shared.Audio.Events;
using Content.Shared.Damage;
using Content.Shared.Hands.EntitySystems;
using Content.Shared.Mobs;
using Content.Shared.Mobs.Components;
using Content.Shared.Mobs.Systems;
using Content.Shared.Projectiles;
using Content.Shared.Weapons.Ranged.Components;
using Robust.Shared.Player;
using Robust.Shared.Timing;

namespace Content.Server.Audio;

public sealed partial class CombatMusicSystem : EntitySystem
{
    [Dependency] private IGameTiming _timing = default!;
    [Dependency] private SharedHandsSystem _hands = default!;

    // Bound traffic for bursts, pellets and multi-target attacks. No server update loop.
    private readonly Dictionary<EntityUid, TimeSpan> _nextCue = new();
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(250);

    public override void Initialize()
    {
        base.Initialize();
        SubscribeLocalEvent<MobStateComponent, DamageChangedEvent>(OnDamage, before: [typeof(MobThresholdSystem)]);
        SubscribeLocalEvent<PlayerDetachedEvent>(OnDetach);
    }

    private void OnDetach(PlayerDetachedEvent args) => _nextCue.Remove(args.Entity);

    private void OnDamage(EntityUid target, MobStateComponent mob, DamageChangedEvent args)
    {
        if (!args.DamageIncreased || mob.CurrentState == MobState.Dead ||
            args.OriginFlag is not (null or DamageableSystem.DamageOriginFlag.Explosion) ||
            args.Origin == target || args.DamageDelta == null || args.DamageDelta.GetTotal() <= 0)
            return;

        // Melee and projectiles supply the attacker. Hitscan reports the gun instead.
        var source = args.Origin;
        if (source is { } gun && HasComp<GunComponent>(gun) && !HasComp<MobStateComponent>(gun))
        {
            var parent = Transform(gun).ParentUid;
            if (_hands.IsHolding(parent, gun, out _))
                source = parent;
        }

        if (source == target)
            return;

        // Exclude environmental ticks and healing. Unmanned weapons can still hit a player.
        if (!HasComp<MobStateComponent>(source) && !HasComp<GunComponent>(source) &&
            !HasComp<ProjectileComponent>(args.Tool) &&
            args.OriginFlag != DamageableSystem.DamageOriginFlag.Explosion)
            return;

        Notify(target);
        if (source is { } attacker)
            Notify(attacker);
    }

    private void Notify(EntityUid uid)
    {
        if (!TryComp<ActorComponent>(uid, out var actor))
            return;

        var now = _timing.CurTime;
        if (_nextCue.TryGetValue(uid, out var next) && now < next)
            return;

        _nextCue[uid] = now + Interval;
        RaiseNetworkEvent(new CombatMusicHitEvent(GetNetEntity(uid)), actor.PlayerSession);
    }
}
