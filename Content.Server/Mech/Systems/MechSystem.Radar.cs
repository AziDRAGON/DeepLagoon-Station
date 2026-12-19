using System.Numerics;
using Content.Server._DeepLagoon.Cleanup;
using Content.Server._Mono.Projectiles.TargetSeeking;
using Content.Server._Mono.Radar;
using Content.Server.Weapons.Ranged.Systems;
using Content.Shared._NF.Shipyard.Components;
using Content.Shared.CombatMode;
using Content.Shared.Interaction;
using Content.Shared.Mech;
using Content.Shared.Mech.Components;
using Content.Shared.Mech.EntitySystems;
using Content.Shared.Mobs.Systems;
using Content.Shared.Shuttles.BUIStates;
using Content.Shared.Shuttles.Components;
using Content.Shared.Weapons.Ranged.Components;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Physics.Components;
using Robust.Shared.Player;
using Robust.Shared.Prototypes;
using Robust.Shared.Timing;

namespace Content.Server.Mech.Systems;

public sealed partial class MechSystem
{
    [Dependency] private GunSystem _radarGuns = default!;
    [Dependency] private SharedCombatModeSystem _radarCombat = default!;
    [Dependency] private SharedInteractionSystem _radarInteraction = default!;
    [Dependency] private MobStateSystem _radarMobState = default!;
    [Dependency] private IGameTiming _mechTiming = default!;
    [Dependency] private MechBallisticsSystem _ballistics = default!;
    [Dependency] private TargetSeekingSystem _radarSeeking = default!;
    private static readonly EntProtoId BazookaRocket = "280mmRocket";
    private readonly HashSet<Entity<ActorComponent>> _droneOccupants = new();

    private void OnMechRadarFire(EntityUid uid, MechRadarComponent scanner, MechRadarFireMessage args)
    {
        var pilot = args.Actor;
        if (!Equals(args.UiKey, RadarConsoleUiKey.Key) ||
            !TryComp<MechComponent>(uid, out var mech) || mech.Broken ||
            mech.PilotSlot.ContainedEntity != pilot || !_radarMobState.IsAlive(pilot) ||
            !_radarCombat.IsInCombatMode(pilot) || !_actionBlocker.CanAttack(pilot) ||
            mech.Energy <= 0 || mech.IsPowerDisabled(_mechTiming.CurTime) || mech.BatterySlot.ContainedEntity == null ||
            mech.CurrentSelectedEquipment is not { } selected ||
            GetNetEntity(selected) != args.Equipment || !mech.EquipmentContainer.Contains(selected) ||
            !HasComp<GunComponent>(selected) ||
            !_radarGuns.TryGetGun(uid, out var gun) || gun.Comp.NextFire > _mechTiming.CurTime ||
            scanner.NextRadarFireAttempt > _mechTiming.CurTime)
            return;

        var transform = Transform(uid);
        // Anchor the aim to the map so a delayed input cannot move it with the mech.
        if (transform.MapUid is not { } mapUid || args.Target.NetEntity != GetNetEntity(mapUid) ||
            !float.IsFinite(args.Target.X) || !float.IsFinite(args.Target.Y))
            return;

        var coordinates = new EntityCoordinates(mapUid, args.Target.Position);
        var target = _impactTransform.ToMapCoordinates(coordinates);
        var origin = _impactTransform.GetMapCoordinates(uid);
        var cursor = target;
        var bazooka = TryComp<ProjectileBatteryAmmoProviderComponent>(gun.Owner, out var ammo) && ammo.Prototype == BazookaRocket;
        if (!bazooka && TryGetDroneAim(uid, gun, origin, target.Position, args.AimCandidate, out var assisted))
        {
            target = new MapCoordinates(assisted, origin.MapId);
            coordinates = _impactTransform.ToCoordinates(target);
        }
        var aim = target.Position - origin.Position;
        var maxRange = Math.Clamp(scanner.RadarFireRange, 0f, SharedInteractionSystem.MaxRaycastRange);
        var distanceSquared = aim.LengthSquared();
        if (!float.IsFinite(distanceSquared) || distanceSquared <= 0.01f || maxRange <= 0f)
            return;

        // Check for near obstructions while keeping the actual cursor point for the gun.
        // Projectile travel is limited by the ammunition rather than the interaction ray.
        if (distanceSquared > maxRange * maxRange)
            target = new MapCoordinates(origin.Position + Vector2.Normalize(aim) * (maxRange - 0.001f), origin.MapId);

        var forward = _impactTransform.GetWorldRotation(transform).RotateVec(-Vector2.UnitY);
        if (scanner.RadarFireArc < 360f &&
            Vector2.Dot(forward, aim / MathF.Sqrt(distanceSquared)) <
            MathF.Cos(Math.Clamp(scanner.RadarFireArc, 0f, 360f) * MathF.PI / 360f))
            return;

        // The gun checks ammunition after its shot-attempt handlers can draw power from the chassis.
        scanner.NextRadarFireAttempt = _mechTiming.CurTime + TimeSpan.FromSeconds(0.1);
        if (!_radarInteraction.InRangeUnobstructed(origin, target, maxRange, predicate: hit => hit == uid))
            return;

        if (bazooka && TryComp<RadarConsoleComponent>(uid, out var radar) &&
            _radarSeeking.GetPriorityShuttleTarget(uid, args.AimCandidate, origin, cursor, radar.MaxRange) is { } priority)
        {
            _radarSeeking.FireAtPriorityShuttle(uid, gun, coordinates, priority);
            return;
        }

        _radarGuns.AttemptShoot(uid, gun.Owner, gun.Comp, coordinates);
    }

    private bool TryGetDroneAim(EntityUid mech, Entity<GunComponent> gun, MapCoordinates origin,
        Vector2 cursor, NetEntity? candidate, out Vector2 aim)
    {
        aim = default;
        if (candidate is not { } net || !TryGetEntity(net, out var uid) || uid is not { } drone ||
            !TryComp<NpcDroneCleanupComponent>(drone, out var npc) || npc.Defeated || npc.Cores.Count == 0 ||
            !TryComp<MapGridComponent>(drone, out var grid) || !TryComp<PhysicsComponent>(drone, out var body) ||
            Transform(drone).MapID != origin.MapId || HasComp<RadarInterferenceComponent>(drone) ||
            HasComp<ShipOwnershipComponent>(drone) ||
            (TryComp<IFFComponent>(drone, out var iff) &&
             (iff.Flags & (IFFFlags.HideLabel | IFFFlags.HideLabelAlways | IFFFlags.Hide | IFFFlags.IsPlayerShuttle)) != 0))
            return false;

        var position = _ballistics.GetContactPosition(drone, body);
        if (!TryComp<RadarConsoleComponent>(mech, out var radar) ||
            Vector2.DistanceSquared(origin.Position, position) > radar.MaxRange * radar.MaxRange ||
            !_ballistics.TryGetAim(mech, gun, position, _impactPhysics.GetMapLinearVelocity(drone), out aim) ||
            !IsNearDroneAim(cursor, position, aim))
            return false;

        _droneOccupants.Clear();
        _cargoLookup.GetLocalEntitiesIntersecting(drone, grid.LocalAABB, _droneOccupants);
        var occupied = _droneOccupants.Count != 0;
        _droneOccupants.Clear();
        return !occupied;
    }

    private static bool IsNearDroneAim(Vector2 cursor, Vector2 position, Vector2 aim)
    {
        const float radiusSquared = MechBallisticsSystem.AssistRadius * MechBallisticsSystem.AssistRadius;
        return Vector2.DistanceSquared(cursor, position) <= radiusSquared || Vector2.DistanceSquared(cursor, aim) <= radiusSquared;
    }
}
