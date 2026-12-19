using System.Numerics;
using Content.Shared._Mono.ShipGuns;
using Content.Shared.Interaction;
using Content.Shared.Mech.Components;
using Content.Shared.Mech.Equipment.Components;
using Content.Shared.Projectiles;
using Content.Shared.Weapons.Ranged.Systems;
using Robust.Server.GameObjects;
using Robust.Shared.Map.Components;
using Robust.Shared.Physics.Components;
using Robust.Shared.Timing;
using Robust.Shared.Utility;

namespace Content.Server._Mono.Projectiles.TargetSeeking;

/// <summary>
///     Handles the logic for target-seeking projectiles.
/// </summary>
public sealed partial class TargetSeekingSystem : EntitySystem
{
    [Dependency] private SharedTransformSystem _transform = null!;
    [Dependency] private RotateToFaceSystem _rotateToFace = null!;
    [Dependency] private PhysicsSystem _physics = null!;
    [Dependency] private IGameTiming _gameTiming = default!; // Mono
    [Dependency] private EntityLookupSystem _lookup = default!;
    private readonly HashSet<Entity<MechComponent>> _nearbyMechs = new();
    private readonly HashSet<Entity<TargetSeekingTargetComponent>> _nearbyTargets = new();

    private EntityQuery<ProjectileComponent> _projectileQuery;
    private EntityQuery<PhysicsComponent> _physicsQuery;

    public override void Initialize()
    {
        base.Initialize();

        _projectileQuery = GetEntityQuery<ProjectileComponent>();
        _physicsQuery = GetEntityQuery<PhysicsComponent>();

        SubscribeLocalEvent<TargetSeekingComponent, ProjectileHitEvent>(OnProjectileHit);
        SubscribeLocalEvent<TargetSeekingComponent, EntParentChangedMessage>(OnParentChanged);

        SubscribeLocalEvent<TargetSeekingComponent, ComponentShutdown>(OnTargetSeekingShutdown);
        SubscribeLocalEvent<MechEquipmentComponent, GunShotEvent>(OnDesignatedRadarShot);
    }

    private void OnTargetSeekingShutdown(Entity<TargetSeekingComponent> seekerEntity, ref ComponentShutdown args)
    {
        if (seekerEntity.Comp.CurrentTarget is { } oldTargetEntity)
            OnChangingSeekingTarget(seekerEntity, oldTargetEntity);
    }

    /// <summary>
    /// Called on a seeker when its <see cref="TargetSeekingComponent.CurrentTarget"/> is changed, directed at the new target.
    /// </summary>
    private void OnStartingSeeking(Entity<TargetSeekingComponent, TransformComponent?> seekerTransformEntity, EntityUid newTargetUid)
    {
        if (!Resolve(seekerTransformEntity, ref seekerTransformEntity.Comp2))
            return;

        var startedSeekingEvent = new EntityStartedBeingSeekedTargetEvent(seekerTransformEntity!, seekerTransformEntity.Comp1.ExposesTracking);
        RaiseLocalEvent(newTargetUid, ref startedSeekingEvent);
    }

    /// <summary>
    /// Called on a seeker when it either loses or changes its <see cref="TargetSeekingComponent.CurrentTarget"/>, directed at the old target.
    /// </summary>
    private void OnChangingSeekingTarget(Entity<TargetSeekingComponent, TransformComponent?> seekerTransformEntity, EntityUid oldTargetUid)
    {
        if (TerminatingOrDeleted(oldTargetUid) || !Resolve(seekerTransformEntity, ref seekerTransformEntity.Comp2))
            return;

        // because you shouldn't be calling this outside of SetSeekerTarget and OnTargetSeekingShutdown improperly
        DebugTools.AssertNotNull(seekerTransformEntity.Comp1.CurrentTarget, "When raising EntityStoppedBeingSeekedTarget, CurrentTarget was already set to null!");

        var changedSeekingEvent = new EntityStoppedBeingSeekedTargetEvent(seekerTransformEntity!, seekerTransformEntity.Comp1.ExposesTracking);
        RaiseLocalEvent(oldTargetUid, ref changedSeekingEvent);
    }

    /// <summary>
    /// Sets a target-seeking projectile's <see cref="TargetSeekingComponent.CurrentTarget"/>, and raises
    /// the appropriate events.
    /// </summary>
    // NOTE: In the future, someone could want to change this to separate whether `CurrentTarget` is null with whether the seeker is actually targeting something.
    //       If so, change this to take in whether the seeker should be targeting something, rather than whether the target exists.
    //       Then, you'd be free to set `CurrentTarget` without needing to use this function.. ideally.
    public void SetSeekerTarget(
        Entity<TargetSeekingComponent> seekerEntity,
        EntityUid? targetUid,
        TransformComponent? seekerTransform = null,
        Vector2? trackingOffset = null)
    {
        var (_, seekerComponent) = seekerEntity;

        // if the new target is different from the old target,
        if (seekerComponent.CurrentTarget != targetUid)
        {
            // and we had an old target, then raise changing-seeking
            if (seekerComponent.CurrentTarget is { } oldTargetUid)
                OnChangingSeekingTarget((seekerEntity, seekerComponent, seekerTransform), oldTargetUid);

            // and our new target isn't null, then raise starting-seeking
            if (targetUid != null)
                OnStartingSeeking((seekerEntity, seekerComponent, seekerTransform), targetUid.Value);
        }

        seekerComponent.CurrentTarget = targetUid;
        seekerComponent.TrackingOffset = trackingOffset;
    }

    /// <summary>
    /// Called when a target-seeking projectile hits something.
    /// </summary>
    private void OnProjectileHit(EntityUid uid, TargetSeekingComponent component, ref ProjectileHitEvent args)
    {
        // If we hit our actual target, we could perform additional effects here
        if (component.CurrentTarget.HasValue && component.CurrentTarget.Value == args.Target)
        {
            // Target hit successfully
        }

        // Crossing another deck is not an impact. Stop a hull lock on an actual hit there.
        if (component.TrackingOffset != null && Transform(uid).GridUid != null)
            component.SeekingDisabled = true;

        // Reset the target since we've hit something
        SetSeekerTarget((uid, component), null);
    }

    /// <summary>
    /// Called when a target-seeking projectile changes parent (e.g., enters a grid).
    /// </summary>
    private void OnParentChanged(Entity<TargetSeekingComponent> seekerEntity, ref EntParentChangedMessage args)
    {
        // Check if the projectile has entered a grid
        if (args.Transform.GridUid == null)
            return;

        // R3 keeps searching in empty grid tiles as well as open space.
        if (seekerEntity.Comp.HostileShuttlesOnly)
            return;

        // Get the shooter's grid to compare
        if (!_projectileQuery.TryGetComponent(seekerEntity.Owner, out var projectile) ||
            !TryComp(projectile.Shooter, out TransformComponent? shooterTransform))
            return;

        var shooterGridUid = shooterTransform.GridUid;
        var currentGridUid = args.Transform.GridUid;

        // A locked ship projectile may pass over a third grid on its way to the hull.
        if (seekerEntity.Comp.TrackingOffset != null && currentGridUid != seekerEntity.Comp.CurrentTarget)
            return;

        // If we've entered a different grid than the shooter's grid, disable seeking
        if (currentGridUid != shooterGridUid &&
            !(seekerEntity.Comp.SeekMechs && HasComp<MechComponent>(seekerEntity.Comp.CurrentTarget)))
            seekerEntity.Comp.SeekingDisabled = true;
    }

    // Direct and predictive tracking aim the nose along the desired course. Use the
    // existing thrust budget to correct drift first, then accelerate along that course.
    // AdvancedPredictive already computes a thrust direction from relative velocity.
    private static Vector2 SteerShipRound(Vector2 velocity, Vector2 forward, float impulse)
    {
        var along = Vector2.Dot(velocity, forward);
        var lateral = velocity - forward * along;
        var lateralSquared = lateral.LengthSquared();
        var remaining = impulse * impulse - lateralSquared;
        if (remaining < 0f)
            return velocity - lateral * (impulse / MathF.Sqrt(lateralSquared));

        return forward * (along + MathF.Sqrt(remaining));
    }

    public override void Update(float frameTime)
    {
        base.Update(frameTime);

        var query = EntityQueryEnumerator<TargetSeekingComponent, PhysicsComponent, TransformComponent>();
        while (query.MoveNext(out var uid, out var seekingComp, out var body, out var xform))
        {
            var bazooka = HasComp<BazookaFlightComponent>(uid);
            if (!bazooka)
            {
                var acceleration = seekingComp.Acceleration * frameTime;
                if (!seekingComp.Launched)
                {
                    acceleration += seekingComp.LaunchSpeed;
                    seekingComp.Launched = true;
                }

                var forward = _transform.GetWorldRotation(xform).ToWorldVec();
                // The gun compensates in map space. On a moving deck, limiting relative
                // velocity would add part of the ship's sideways motion back into the shot.
                var parentVelocity = Vector2.Zero;
                if (xform.GridUid != null && seekingComp.DetectionRange > 0f && seekingComp.ScanArc > 0f &&
                    _projectileQuery.TryGetComponent(uid, out var projectile) && HasComp<ShipGunTypeComponent>(projectile.Weapon))
                    parentVelocity = _physics.GetMapLinearVelocity(uid, body, xform) - body.LinearVelocity;

                var velocity = body.LinearVelocity + parentVelocity;
                if (!seekingComp.SeekingDisabled && seekingComp.TrackingOffset != null &&
                    seekingComp.TrackingAlgorithm is TrackingMethod.Direct or TrackingMethod.Predictive)
                    velocity = SteerShipRound(velocity, forward, acceleration);
                else
                    velocity += forward * acceleration;

                var speed = velocity.Length();
                if (speed > seekingComp.MaxSpeed)
                    velocity *= seekingComp.MaxSpeed / speed;
                _physics.SetLinearVelocity(uid, velocity - parentVelocity, body: body);
            }

            // Skip seeking behavior if disabled (e.g., after entering an enemy grid)
            if (seekingComp.SeekingDisabled)
                continue;

            // At 30 Hz, three truncated frame times leave just under one TimeSpan tick of a 0.1 s delay.
            if (seekingComp.TrackDelay > 1f / TimeSpan.TicksPerSecond)
            {
                seekingComp.TrackDelay -= frameTime;
                continue;
            }

            // If we have a target, track it using the selected algorithm
            if (seekingComp.HostileShuttlesOnly && seekingComp.CurrentTarget is { } locked &&
                !TryGetHostileShuttle(locked, GetShooter(uid), xform.MapID, out _, out _))
            {
                SetSeekerTarget((uid, seekingComp), null, xform);
                seekingComp.NextAcquisition = default;
            }

            if (bazooka && seekingComp.CurrentTarget is { } bazookaTarget && !TerminatingOrDeleted(bazookaTarget))
                continue;

            if (seekingComp.CurrentTarget is { } target && !TerminatingOrDeleted(target) &&
                _physicsQuery.TryGetComponent(target, out var targetBody) &&
                TryComp<TransformComponent>(target, out var targetXform) && targetXform.MapID == xform.MapID)
            {
                Angle wantAngle = new Angle(0);
                switch (seekingComp.TrackingAlgorithm)
                {
                    case TrackingMethod.Direct:
                        wantAngle = ApplyDirectTracking((uid, xform), (target, targetXform), frameTime, seekingComp.TrackingOffset.GetValueOrDefault()); break;
                    case TrackingMethod.Predictive:
                        wantAngle = ApplyPredictiveTracking((uid, seekingComp, body, xform), (target, targetBody, targetXform), frameTime); break;
                    case TrackingMethod.AdvancedPredictive:
                        wantAngle = ApplyAdvancedTracking((uid, seekingComp, body, xform), (target, targetBody, targetXform), frameTime); break;
                }

                _rotateToFace.TryRotateTo(
                    uid,
                    wantAngle,
                    frameTime,
                    seekingComp.Tolerance,
                    seekingComp.TurnRate?.Theta ?? MathF.PI * 2,
                    xform
                );
            }
            else
            {
                // A stale lock must not steer across maps or prevent a later acquisition.
                if (seekingComp.CurrentTarget != null)
                    SetSeekerTarget((uid, seekingComp), null, xform);

                // Try to acquire a new target
                if (seekingComp.AcquisitionInterval > 0f)
                {
                    var now = _gameTiming.CurTime;
                    // TickPeriod is truncated to whole TimeSpan ticks. Do not wait an extra physics tick for that rounding.
                    if (now + TimeSpan.FromTicks(10) < seekingComp.NextAcquisition)
                        continue;
                    seekingComp.NextAcquisition = now + TimeSpan.FromSeconds(seekingComp.AcquisitionInterval);
                }
                AcquireTarget(uid, seekingComp, xform);
            }
        }
    }

    /// <summary>
    /// Finds the closest valid target within range and tracking parameters.
    /// </summary>
    public void AcquireTarget(EntityUid uid, TargetSeekingComponent component, TransformComponent transform)
    {
        if (component.HostileShuttlesOnly)
        {
            AcquireHostileShuttle(uid, component, transform);
            return;
        }

        var closestDistance = float.MaxValue;
        EntityUid? bestTarget = null;
        var source = _transform.GetMapCoordinates(uid, transform);
        var rotation = _transform.GetWorldRotation(transform);
        var shooter = _projectileQuery.TryGetComponent(uid, out var projectile) ? projectile.Shooter : null;
        var shooterGrid = TryComp<TransformComponent>(shooter, out var shooterTransform) ? shooterTransform.GridUid : null;
        if (component.AcquisitionInterval > 0f)
        {
            _nearbyTargets.Clear();
            _lookup.GetEntitiesInRange(source, component.DetectionRange, _nearbyTargets);
            foreach (var target in _nearbyTargets)
                ConsiderShuttle(target);
            _nearbyTargets.Clear();
        }
        else
        {
            var shuttleQuery = EntityQueryEnumerator<TargetSeekingTargetComponent>();
            while (shuttleQuery.MoveNext(out var target, out _))
                ConsiderShuttle(target);
        }

        if (component.SeekMechs)
        {
            _nearbyMechs.Clear();
            _lookup.GetEntitiesInRange(source, component.DetectionRange, _nearbyMechs);
            foreach (var mech in _nearbyMechs)
            {
                if (mech.Owner != shooter && !mech.Comp.Broken && _physicsQuery.HasComp(mech))
                    Consider(mech, Transform(mech));
            }
            _nearbyMechs.Clear();
        }

        // Set our new target
        if (bestTarget is { } selected)
        {
            Vector2? trackingOffset = null;
            if (HasComp<ShipGunTypeComponent>(projectile?.Weapon) && TryComp<MapGridComponent>(selected, out var grid))
                trackingOffset = GetShipTrackingOffset(selected, grid);

            SetSeekerTarget((uid, component), selected, transform, trackingOffset);
        }

        void ConsiderShuttle(EntityUid target)
        {
            var xform = Transform(target);
            if (xform.GridUid is not { } grid || grid != shooterGrid)
                Consider(xform.GridUid ?? target, xform);
        }

        void Consider(EntityUid target, TransformComponent targetTransform)
        {
            if (targetTransform.MapID != source.MapId)
                return;

            var delta = _transform.GetWorldPosition(targetTransform) - source.Position;
            var distance = delta.Length();
            if (distance >= closestDistance || distance > component.DetectionRange ||
                Math.Abs(Angle.ShortestDistance(rotation, delta.ToWorldAngle()).Degrees) > component.ScanArc / 2)
                return;

            if (TerminatingOrDeleted(target) || !_physicsQuery.HasComp(target))
                return;

            closestDistance = distance;
            bestTarget = target;
        }
    }

    private Vector2? GetShipTrackingOffset(EntityUid target, MapGridComponent grid)
    {
        // The origin is a corner shared by four tiles. Keep it if it touches the hull.
        using var origin = _maps.GetLocalTilesIntersecting(target, grid, Box2.CenteredAround(Vector2.Zero, Vector2.One));
        if (origin.MoveNext())
            return Vector2.Zero;

        // Choose a central tile once at acquisition, independently of the detecting marker.
        var center = grid.LocalAABB.Center;
        using var middle = _maps.GetLocalTilesIntersecting(target, grid, Box2.CenteredAround(center, Vector2.One));
        if (middle.MoveNext(out var tile))
            return _maps.TileCenterToVector((target, grid), tile.GridIndices);

        // A hollow hull can surround an empty center. Probe outwards along the
        // central row and column, with a fixed budget even on very large grids.
        var start = center.Floored();
        ReadOnlySpan<Vector2i> directions = [new(-1, 0), new(1, 0), new(0, -1), new(0, 1)];
        for (var distance = 1; distance <= MapGridComponent.DefaultChunkSize; distance++)
        {
            foreach (var direction in directions)
            {
                var indices = start + direction * distance;
                if (_maps.TryGetTile(grid, indices, out var candidate) && !candidate.IsEmpty)
                    return _maps.TileCenterToVector((target, grid), indices);
            }
        }

        // For wider gaps or disconnected fragments take just the first occupied tile.
        using var occupied = _maps.GetAllTiles(target, grid);
        return occupied.MoveNext(out var first)
            ? _maps.TileCenterToVector((target, grid), first.Value.GridIndices)
            : null;
    }

    private Vector2 GetTrackingPosition(TransformComponent target, Vector2 offset)
    {
        return offset == Vector2.Zero
            ? _transform.GetWorldPosition(target)
            : Vector2.Transform(offset, _transform.GetWorldMatrix(target));
    }

    private Vector2 GetTrackingVelocity(Entity<PhysicsComponent, TransformComponent> target, Vector2? offset)
    {
        var body = target.Comp1;
        var velocity = _physics.GetMapLinearVelocity(target, body, target.Comp2);
        if (offset is not { } point || body.AngularVelocity == 0f || point == body.LocalCenter)
            return velocity;

        // Keep parent motion and replace the body's center velocity with the
        // velocity at the same local point used for tracking.
        return velocity - body.LinearVelocity + _physics.GetLinearVelocity(target, point, body, target.Comp2);
    }

    /// <summary>
    /// Advanced tracking that predicts where the target will be based on its velocity.
    /// </summary>
    public Angle ApplyPredictiveTracking(Entity<TargetSeekingComponent, PhysicsComponent, TransformComponent> ent, Entity<PhysicsComponent, TransformComponent> target, float frameTime)
    {
        // Get current positions
        var currentTargetPosition = GetTrackingPosition(target.Comp2, ent.Comp1.TrackingOffset.GetValueOrDefault());
        var sourcePosition = _transform.GetWorldPosition(ent.Comp3);

        // Calculate current distance
        var toTargetVec = currentTargetPosition - sourcePosition;
        var currentDistance = toTargetVec.Length();
        if (currentDistance == 0f || ent.Comp1.PredictionTimeLimit != null && currentDistance <= 0.001f)
            return _transform.GetWorldRotation(ent.Comp3);

        var targetVelocity = GetTrackingVelocity(target, ent.Comp1.TrackingOffset);
        var ourVelocity = _physics.GetMapLinearVelocity(ent, ent.Comp2, ent.Comp3);
        var relVel = ourVelocity - targetVelocity;

        // Calculate time to intercept (using closing rate)
        var closingRate = Vector2.Dot(relVel, toTargetVec) / currentDistance;
        var timeToIntercept = ent.Comp1.PredictionTimeLimit is { } predictionLimit
            ? MathF.Min(predictionLimit, currentDistance / MathF.Max(closingRate, ent.Comp1.MaxSpeed * 0.5f))
            : MathF.Max(currentDistance / closingRate, 0.1f);

        // A tangential pass can make the prediction infinite, even for a
        // stationary target. Keep the current rotation until the next sample.
        if (!float.IsFinite(timeToIntercept))
            return _transform.GetWorldRotation(ent.Comp3);

        // Predict where the target will be when we reach it
        var predictedPosition = currentTargetPosition + (targetVelocity * timeToIntercept);

        // Calculate angle to the predicted position
        var targetAngle = (predictedPosition - sourcePosition).ToWorldAngle();

        return targetAngle;
    }

    /// <summary>
    /// More advanced and accurate tracking.
    /// Works best for missiles with low friction and high max speed, where they spend all or most of their lifetime accelerating and being under max speed.
    /// </summary>
    // see: https://github.com/Ilya246/orbitfight/blob/master/src/entities.cpp for original
    public Angle ApplyAdvancedTracking(Entity<TargetSeekingComponent, PhysicsComponent, TransformComponent> ent, Entity<PhysicsComponent, TransformComponent> target, float frameTime)
    {
        var accel = ent.Comp1.Acceleration;

        var ownVel = _physics.GetMapLinearVelocity(ent, ent.Comp2, ent.Comp3);
        var ownPos = _transform.GetWorldPosition(ent.Comp3);
        var targetVel = GetTrackingVelocity(target, ent.Comp1.TrackingOffset);
        var targetPos = GetTrackingPosition(target.Comp2, ent.Comp1.TrackingOffset.GetValueOrDefault());
        var relVel = targetVel - ownVel;
        var relPos = targetPos - ownPos;

        var angle = CalculateAdvancedTracking(relPos, relVel, accel);
        return double.IsFinite(angle.Theta) ? angle : _transform.GetWorldRotation(ent.Comp3);
    }

    public float CalculateAdvancedTrackingTime(Vector2 relPos, Vector2 relVel, float accel)
    {
        const int guidanceIterations = 3;

        var vel = relVel.Length();
        var refVec = vel == 0f ? new Vector2(1f, 0f) : relVel / vel;
        var projX = Vector2.Dot(relPos, refVec);
        var projY = relPos.Y * refVec.X - relPos.X * refVec.Y;
        var itime = GuessInterceptTime(0f, -projX, -vel, projY, accel);
        for (var i = 0; i < guidanceIterations; i++)
            itime = GuessInterceptTime(itime, -projX, -vel, projY, accel);

        return itime;

        // the explanation for how this works would take more space than the enclosing method so it's not included here
        float GuessInterceptTime(float prev, float x0, float vel, float y0, float accel)
        {
            var x = x0 + vel * prev;
            var d = MathF.Sqrt(x * x + y0 * y0);
            var dd = vel * x / d;
            return (dd + MathF.Sqrt(dd * dd + 2f * accel * (d - dd * prev))) / (accel);
        }
    }

    public Angle CalculateAdvancedTracking(Vector2 relPos, Vector2 relVel, float accel)
    {
        var itime = CalculateAdvancedTrackingTime(relPos, relVel, accel);
        var targetRot = (relPos + relVel * itime).ToWorldAngle();

        return targetRot;
    }

    /// <summary>
    /// Basic tracking that points directly at the current target position.
    /// </summary>
    public Angle ApplyDirectTracking(Entity<TransformComponent> ent, Entity<TransformComponent> target, float frameTime, Vector2 trackingOffset = default)
    {
        // Get the angle directly toward the target
        var angleToTarget = (GetTrackingPosition(target.Comp, trackingOffset) - _transform.GetWorldPosition(ent.Comp)).ToWorldAngle();

        return angleToTarget;
    }
}
