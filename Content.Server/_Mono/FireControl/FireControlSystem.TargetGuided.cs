using Content.Server._Mono.Projectiles.TargetGuided;
using Content.Shared._Mono.FireControl;
using Content.Shared.Projectiles;
using Content.Shared.Weapons.Ranged.Components;
using Content.Shared.Weapons.Ranged.Events;
using Content.Shared.Shuttles.Components;
using EntityCoordinates = Robust.Shared.Map.EntityCoordinates;

namespace Content.Server._Mono.FireControl;

public sealed partial class FireControlSystem
{
    [Dependency] private TargetGuidedSystem _targetGuided = null!;

    /// <summary>
    /// List of active guided missiles that need cursor position updates
    /// </summary>
    private readonly HashSet<EntityUid> _activeMissiles = new();

    /// <summary>
    /// Two operators using the same console must not steer each other's projectiles.
    /// </summary>
    private readonly Dictionary<ConsoleFireSource, EntityCoordinates> _consoleMousePositions = new();
    private readonly HashSet<ConsoleFireSource> _activeFireSources = new();

    // Exodus-begin fire-control cursor optimization
    private readonly HashSet<EntityUid> _consoleFiringWeapons = new();
    private readonly List<EntityUid> _finishedConsoleFiringWeapons = new();
    // Exodus-end

    /// <summary>
    /// Registers handlers for events related to target guided projectiles.
    /// </summary>
    private void InitializeTargetGuided()
    {
        SubscribeLocalEvent<GunComponent, AmmoShotEvent>(OnTargetGuidedShot);
        SubscribeLocalEvent<TargetGuidedComponent, ComponentShutdown>(OnGuidedMissileShutdown);
    }

    /// <summary>
    /// Track cursor updates during a fire request and while guided projectiles are in flight.
    /// </summary>
    private void TrackConsoleCursor(ConsoleFireSource source, EntityCoordinates coordinates)
    {
        if (_consoleMousePositions.ContainsKey(source))
            _consoleMousePositions[source] = coordinates;
    }

    /// <summary>
    /// Subscribed to AmmoShotEvent to check for and configure guided projectiles.
    /// </summary>
    private void OnTargetGuidedShot(EntityUid uid, GunComponent component, AmmoShotEvent args)
    {
        // We need to get the target coordinates from the gun component
        var targetCoords = component.ShootCoordinates;
        if (!targetCoords.HasValue || !targetCoords.Value.IsValid(EntityManager))
            return;

        // Find the controlling console for position updates if this is a fire controllable
        ConsoleFireSource? controllingSource = null;
        if (TryComp<FireControllableComponent>(uid, out var fireControllable) &&
            fireControllable.ControllingServer is { } controllingServer)
        {
            // Exodus-begin fire-control cursor optimization
            if (fireControllable.ActiveFireSource is { } source
                && _gun.DeferredShot is { } shot && shot.Gun == uid
                && _autoShootQuery.TryComp(uid, out var request)
                && request.RequestId == fireControllable.ConsoleRequestId
                && fireControllable.ConsoleFireCoordinates == targetCoords
                && TryComp<FireControlConsoleComponent>(source.Console, out var firingConsoleComponent)
                && firingConsoleComponent.ConnectedServer == controllingServer
                && TryComp<FireControlServerComponent>(controllingServer, out var server)
                && server.Consoles.Contains(source.Console))
            {
                // The magazine can change mid-burst. Follow the latest valid console
                // request until the first cursor-guided round commits its operator.
                if (!shot.BurstContinuation ||
                    fireControllable.BurstFireSource is { } previous && (!fireControllable.GuidedBurst || previous == source))
                    controllingSource = source;

                if (!shot.BurstContinuation || !component.BurstActivated)
                    fireControllable.GuidedBurst = false;
                fireControllable.BurstFireSource = component.BurstActivated ? controllingSource : null;
            }
            else if (fireControllable.ActiveFireSource != null)
            {
                // A shot from another source must not inherit an earlier console's cursor.
                ClearConsoleFireSource(uid, fireControllable);
            }
            // Exodus-end
        }

        if (args.FiredProjectiles.Count == 0)
            return;

        var shooter = CompOrNull<ProjectileComponent>(args.FiredProjectiles[0])?.Shooter;
        foreach (var projectileUid in args.FiredProjectiles)
        {
            if (!TryComp<TargetGuidedComponent>(projectileUid, out var guidedComp))
                continue;

            // If firing ship is in FTL, missile won't have guidance
            if (TryComp<TransformComponent>(shooter, out var shooterTransform) && shooterTransform.GridUid is { } shipGrid)
            {
                if (TryComp<FTLComponent>(shipGrid, out _))
                {
                    // Skip guidance setup if ship is in FTL
                    continue;
                }
            }

            // Set up initial target for guided missile
            guidedComp.TargetPosition = targetCoords.Value;

            guidedComp.FireSource = controllingSource;
            if (controllingSource is { } owner)
            {
                // Plain bursts keep their normal retargeting behavior.
                if (component.BurstActivated && fireControllable != null)
                    fireControllable.GuidedBurst = true;
                _activeMissiles.Add(projectileUid);
                if (_consoleMousePositions.TryGetValue(owner, out var latest))
                    guidedComp.TargetPosition = latest;
            }
        }
    }

    /// <summary>
    /// Cleanup guided missiles when they're destroyed
    /// </summary>
    private void OnGuidedMissileShutdown(EntityUid uid, TargetGuidedComponent component, ComponentShutdown args)
    {
        _activeMissiles.Remove(uid);
    }

    public override void Update(float frameTime)
    {
        base.Update(frameTime);

        // Update target positions for active missiles based on the current cursor position
        _activeFireSources.Clear();
        foreach (var missileUid in _activeMissiles)
        {
            if (!TryComp<TargetGuidedComponent>(missileUid, out var guidedComp) ||
                guidedComp.FireSource is not { } source)
                continue;

            _activeFireSources.Add(source);
            if (!_consoleMousePositions.TryGetValue(source, out var mousePosition))
                continue;

            // Don't update position if the missile's ship is in FTL
            if (TryComp<ProjectileComponent>(missileUid, out var projectileComp) &&
                TryComp<TransformComponent>(projectileComp.Shooter, out var shooterTransform) &&
                shooterTransform.GridUid is { } shipGrid &&
                TryComp<FTLComponent>(shipGrid, out _))
            {
                continue;
            }

            // Update the missile's target to the console's current mouse position
            _targetGuided.SetTargetPosition(missileUid, mousePosition, guidedComp);
        }

        CleanupConsolePositions();
        ProcessPendingUiUpdates(); // Exodus fire-control event-driven UI updates
    }

    // Exodus-begin fire-control cursor optimization
    private void CleanupConsoleFireSources()
    {
        if (_consoleFiringWeapons.Count == 0)
            return;

        _finishedConsoleFiringWeapons.Clear();
        foreach (var weapon in _consoleFiringWeapons)
        {
            if (!TryComp<FireControllableComponent>(weapon, out var controllable))
            {
                _finishedConsoleFiringWeapons.Add(weapon);
                continue;
            }

            if (!_gunQuery.TryComp(weapon, out var gun)
                || !_autoShootQuery.TryComp(weapon, out var autoShoot)
                || autoShoot.RequestId != controllable.ConsoleRequestId
                || autoShoot.RemainingTime <= TimeSpan.Zero && !gun.BurstActivated)
            {
                ResetConsoleFireSource(controllable);
                _finishedConsoleFiringWeapons.Add(weapon);
            }
            else if (controllable.ActiveFireSource is { } source)
            {
                _activeFireSources.Add(source);
            }
        }

        foreach (var weapon in _finishedConsoleFiringWeapons)
            _consoleFiringWeapons.Remove(weapon);
    }
    // Exodus-end

    /// <summary>
    /// Release cursor positions after both the fire request and guidance have ended.
    /// </summary>
    private void CleanupConsolePositions()
    {
        CleanupConsoleFireSources();
        foreach (var source in _consoleMousePositions.Keys)
        {
            if (!_activeFireSources.Contains(source) || !Exists(source.Console) || !Exists(source.Operator))
                _consoleMousePositions.Remove(source);
        }
    }
}
