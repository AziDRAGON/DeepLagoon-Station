

using Content.Client.Hands;
using Content.Client.NetworkConfigurator.Systems;
using Content.Shared._Mono.NaniteOverlay;
using Content.Shared._Mono.ShipRepair.Components;
using Content.Shared.Damage;
using Content.Shared.FixedPoint;
using Content.Shared.Popups;
using Content.Shared.Repairable;
using Robust.Client.GameObjects;
using Robust.Client.Player;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Timing;
using System.Linq;
using System.Numerics;
using static Robust.Client.GameObjects.SpriteComponent;

namespace Content.Client._Mono.NaniteOverlay;

public sealed partial class NaniteOverlaySystem : EntitySystem
{
    [Dependency] private IGameTiming _timing = default!;
    [Dependency] private IPlayerManager _player = default!;
    private SharedMapSystem _mapMan => Robust.Shared.IoC.IoCManager.Resolve<Robust.Shared.GameObjects.IEntityManager>().System<SharedMapSystem>();
    private SharedMapSystem _map => Robust.Shared.IoC.IoCManager.Resolve<Robust.Shared.GameObjects.IEntityManager>().System<SharedMapSystem>();
    [Dependency] private SharedTransformSystem _transform = default!;
    [Dependency] private SpriteSystem _sprite = default!;
    [Dependency] private EntityLookupSystem _lookup = default!;

    private float _updateTimer = 0.0f;

    private Dictionary<EntityUid, Color> _modifiedEntities = new();
    private List<NetEntity> _entities = new();
    private readonly HashSet<Entity<RepairableComponent>> _candidates = new();

    public override void Initialize()
    {
        base.Initialize();

        SubscribeNetworkEvent<NaniteOverlayMessage>(OnNaniteOverlayMessage);
    }

    public override void Update(float frameTime)
    {
        base.Update(frameTime);

        if (!_timing.IsFirstTimePredicted)
            return;

        var player = _player.LocalEntity;
        if (player == null || !TryComp<NaniteOverlayEyeComponent>(player, out var eye))
        {
            ClearOverlays();
            _updateTimer = 0.0f;
            return;
        }

        if (_updateTimer > 0.0f)
        {
            _updateTimer -= frameTime;
            return;
        }

        _updateTimer = 1.0f;

        // Use the same fixture intersections for requests, cleanup and delayed replies.
        _candidates.Clear();
        _lookup.GetEntitiesInRange(Transform(player.Value).Coordinates, eye.Range, _candidates, LookupFlags.Uncontained);

        List<EntityUid> toRemove = new();
        foreach (var uid in _modifiedEntities.Keys)
        {
            if (!TryGetOverlayDamage(uid, out _))
                toRemove.Add(uid);
        }

        foreach (var uid in toRemove)
            RestoreColor(uid);

        _entities.Clear();

        foreach (var entity in _candidates)
        {
            if (!TerminatingOrDeleted(entity) && TryComp<DamageableComponent>(entity, out var damageable) && damageable.TotalDamage > 0)
            {
                _entities.Add(GetNetEntity(entity));
            }
        }

        RaiseNetworkEvent(new NaniteOverlayMessage(_entities.ToArray()));
    }

    public void OnNaniteOverlayMessage(NaniteOverlayMessage message, EntitySessionEventArgs eventArgs)
    {
        if (message.Responses == null || _player.LocalEntity is not { } player ||
            !TryComp<NaniteOverlayEyeComponent>(player, out var eye))
            return;

        var position = _transform.GetMapCoordinates(player);
        for (var i = 0; i < message.Responses.Length; i++)
        {
            // The server returns a threshold. Damage and range may have changed in transit.
            var uid = GetEntity(message.Targets[i]);
            var threshold = message.Responses[i];
            if (threshold <= 0 || !TryGetOverlayDamage(uid, out var damage) ||
                !StillInRange(uid, position, eye.Range) ||
                !TryComp<SpriteComponent>(uid, out var sprite))
            {
                RestoreColor(uid);
                continue;
            }

            _modifiedEntities.TryAdd(uid, sprite.Color);
            var health = 1.0f - (damage / threshold).Float();
            _sprite.SetColor((uid, sprite), GetColor(health));
        }
    }

    private bool TryGetOverlayDamage(EntityUid uid, out FixedPoint2 damage)
    {
        damage = default;
        if (!uid.Valid || TerminatingOrDeleted(uid) || !TryComp<DamageableComponent>(uid, out var damageable) ||
            damageable.TotalDamage <= 0 || !TryComp<RepairableComponent>(uid, out var repairable) ||
            !_candidates.Contains((uid, repairable)))
            return false;

        damage = damageable.TotalDamage;
        return true;
    }

    private bool StillInRange(EntityUid uid, MapCoordinates player, int range)
    {
        var target = _transform.GetMapCoordinates(uid);
        if (target.MapId != player.MapId)
            return false;

        // Reject movement since the query without excluding fixtures that extend into range.
        var radiusSquared = range * range;
        if (Vector2.DistanceSquared(target.Position, player.Position) <= radiusSquared)
            return true;

        var closest = _lookup.GetWorldAABB(uid).ClosestPoint(player.Position);
        return Vector2.DistanceSquared(closest, player.Position) <= radiusSquared;
    }

    private void RestoreColor(EntityUid uid)
    {
        if (_modifiedEntities.Remove(uid, out var color))
            RestoreColor(uid, color);
    }

    private void RestoreColor(EntityUid uid, Color color)
    {
        if (!TerminatingOrDeleted(uid) && TryComp<SpriteComponent>(uid, out var sprite))
            _sprite.SetColor((uid, sprite), color);
    }

    private Color GetColor(float health)
    {
        health = Math.Clamp(health, 0.0f, 1.0f);

        float hue = 0.0f;
        float sat = 1.0f;
        float val = 1.0f;

        if (health >= 0.85f) // Green to Yellow (Fast 15% window)
        {
            float t = (health - 0.85f) / 0.15f;
            hue = 0.1666f + (t * (0.2200f - 0.1666f));
            sat = 0.8000f + (t * (0.9000f - 0.8000f));
            val = 1.0000f - (t * (1.0000f - 0.9500f));
        }
        else if (health >= 0.50f) // Yellow to Gold-Orange (35% window)
        {
            float t = (health - 0.50f) / 0.35f;
            hue = 0.1000f + (t * (0.1666f - 0.1000f)); // Ends at 0.1000 hue (a rich neon gold-orange)
            sat = 1.0000f - (t * (1.0000f - 0.8000f));
            val = 1.0f;
        }
        else if (health >= 0.25f) // Gold-Orange to Red (25% window)
        {
            float t = (health - 0.25f) / 0.25f;
            hue = 0.0000f + (t * 0.1000f);
            sat = 1.0f;
            val = 1.0f;
        }
        else // Red to Near Black-Red (Only the final 25%)
        {
            float t = health / 0.25f;
            hue = 0.0f;
            sat = 1.0f;
            val = 0.08f + (t * 0.92f); // Floor dropped to 0.08f so your final square looks nearly dead
        }

        return Color.FromHsv(new Vector4(hue, sat, val, 1.0f));
    }

    private void ClearOverlays()
    {
        foreach (var (uid, color) in _modifiedEntities)
            RestoreColor(uid, color);

        _modifiedEntities.Clear();
        _candidates.Clear();
    }
}
