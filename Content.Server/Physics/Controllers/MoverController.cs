using Content.Shared.Body.Components;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using Content.Server.Body.Components;
using Content.Server.Shuttles.Components;
using Content.Server.Shuttles.Systems;
using Content.Shared.Mind.Components;
using Content.Shared.Movement.Components;
using Content.Shared.Movement.Systems;
using Content.Shared.Shuttles.Components;
using Content.Shared.Shuttles.Systems;
using Content.Shared.Ghost; // Frontier
using Prometheus;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Events;
using Robust.Shared.Player;
using DependencyAttribute = Robust.Shared.IoC.DependencyAttribute;
using Robust.Shared.Map.Components;

using DroneConsoleComponent = Content.Server.Shuttles.DroneConsoleComponent;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace Content.Server.Physics.Controllers;

public sealed partial class MoverController : SharedMoverController
{
    // Same numeric order as the cardinal values in Enum.GetValues(DirectionFlag).
    // Avoid cloning the enum array and boxing its entries for every moving shuttle/substep.
    private static readonly DirectionFlag[] ThrustDirections =
        [DirectionFlag.South, DirectionFlag.East, DirectionFlag.North, DirectionFlag.West];

    private static readonly Gauge ActiveMoverGauge = Metrics.CreateGauge(
        "physics_active_mover_count",
        "Amount of ActiveInputMovers being processed by MoverController");

    [Dependency] private SharedTransformSystem _transform = default!;
    [Dependency] private ThrusterSystem _thruster = default!;

    private readonly List<(EntityUid Shuttle, EntityUid Pilot)> _pilotRegistrations = new();
    private readonly List<ShuttleInput> _shuttleInputBuffer = new();
    private readonly List<EntityUid> _invalidShuttleSourceBuffer = new();
    private bool _shuttleInputBuffersInUse;

    [Dependency] private EntityQuery<ActiveInputMoverComponent> _activeQuery = default!;
    [Dependency] private EntityQuery<DroneConsoleComponent> _droneQuery = default!;
    [Dependency] private EntityQuery<ShuttleComponent> _shuttleQuery = default!;
    [Dependency] private EntityQuery<GhostComponent> _ghostQuery = default!;
    [Dependency] private EntityQuery<BrainComponent> _brainQuery = default!;
    [Dependency] private EntityQuery<ActorComponent> _actorQuery = default!;
    [Dependency] private EntityQuery<MindContainerComponent> _mindQuery = default!;
    [Dependency] private EntityQuery<Content.Shared.NPC.ActiveNPCComponent> _activeNpcQuery = default!;

    // Not needed for persistence; just used to save an alloc
    private readonly HashSet<EntityUid> _seenMovers = [];
    private readonly HashSet<EntityUid> _seenRelayMovers = [];
    private readonly List<Entity<InputMoverComponent>> _moversToUpdate = [];

    public override void Initialize()
    {
        base.Initialize();
        InitializeMovementDiagnostics();
        EntityManager.ComponentAdded += OnSleepComponentAdded;
        EntityManager.ComponentRemoved += OnSleepComponentRemoved;

        SubscribeLocalEvent<ActiveInputMoverComponent, EntityPausedEvent>(OnEntityPaused);
        SubscribeLocalEvent<InputMoverComponent, EntityUnpausedEvent>(OnEntityUnpaused);
        SubscribeLocalEvent<InputMoverComponent, GhostMovementChangedEvent>(OnGhostMovementChanged);

        SubscribeLocalEvent<RelayInputMoverComponent, PlayerAttachedEvent>(OnRelayPlayerAttached);
        SubscribeLocalEvent<RelayInputMoverComponent, PlayerDetachedEvent>(OnRelayPlayerDetached);
        SubscribeLocalEvent<InputMoverComponent, PlayerAttachedEvent>(OnPlayerAttached);
        SubscribeLocalEvent<InputMoverComponent, PlayerDetachedEvent>(OnPlayerDetached);
        SubscribeLocalEvent<PilotComponent, GetShuttleInputsEvent>(OnPilotGetInputs); // Mono

        SubscribeLocalEvent<PilotedShuttleComponent, StartCollideEvent>(PilotedShuttleRelayEvent<StartCollideEvent>); // Mono
    }

    public override void Shutdown()
    {
        EntityManager.ComponentAdded -= OnSleepComponentAdded;
        EntityManager.ComponentRemoved -= OnSleepComponentRemoved;
        _sleepingMovers.Clear();
        base.Shutdown();
    }

    private void OnEntityPaused(Entity<ActiveInputMoverComponent> ent, ref EntityPausedEvent args)
    {
        // Become unactive [sic] if we don't have PhysicsComp.IgnorePaused
        if (PhysicsQuery.TryComp(ent, out var phys) && phys.IgnorePaused)
            return;
        RemCompDeferred<ActiveInputMoverComponent>(ent);
    }

    private void OnGhostMovementChanged(Entity<InputMoverComponent> ent, ref GhostMovementChangedEvent args)
    {
        UpdateMoverStatus((ent, ent.Comp));
    }

    private void OnEntityUnpaused(Entity<InputMoverComponent> ent, ref EntityUnpausedEvent args)
    {
        UpdateMoverStatus((ent, ent.Comp));
    }

    protected override void OnMoverStartup(Entity<InputMoverComponent> ent, ref ComponentStartup args)
    {
        base.OnMoverStartup(ent, ref args);
        UpdateMoverStatus((ent, ent.Comp));
    }

    protected override void OnTargetRelayShutdown(Entity<MovementRelayTargetComponent> ent, ref ComponentShutdown args)
    {
        base.OnTargetRelayShutdown(ent, ref args);
        UpdateMoverStatus((ent, null, ent.Comp));
    }

    protected override void UpdateMoverStatus(Entity<InputMoverComponent?, MovementRelayTargetComponent?> ent)
    {
        // Track that we aren't in a loop of movement relayers
        _seenMovers.Clear();
        while (true)
        {
            if (!MoverQuery.Resolve(ent, ref ent.Comp1, logMissing: false))
            {
                RemCompDeferred<ActiveInputMoverComponent>(ent);
                break;
            }

            var meta = MetaData(ent);
            if (Terminating(ent, meta))
                break;

            ActiveInputMoverComponent? activeMover = null;
            if (!meta.EntityPaused
                || PhysicsQuery.TryComp(ent, out var phys) && phys.IgnorePaused)
                activeMover = EnsureComp<ActiveInputMoverComponent>(ent);
            else
                RemCompDeferred<ActiveInputMoverComponent>(ent);

            // If we're a relay target, make sure our drivers are InputMovers
            if (RelayTargetQuery.Resolve(ent, ref ent.Comp2, logMissing: false)
                // In case we're called from ComponentShutdown:
                && ent.Comp2.LifeStage <= ComponentLifeStage.Running
                && Exists(ent.Comp2.Source)
                && !_seenMovers.Contains(ent.Comp2.Source))
            {
                if (ent.Comp2.Source == ent.Owner)
                {
                    Log.Error($"Entity {ToPrettyString(ent)} is attempting to relay movement to itself!");
                    break;
                }

                if (activeMover is not null)
                    activeMover.RelayedFrom = ent.Comp2.Source;

                ent = ent.Comp2.Source;
                _seenMovers.Add(ent);
                continue;
            }

            // No longer a well-defined relay target
            if (activeMover is not null)
                activeMover.RelayedFrom = null;

            break;
        }
    }

    private void OnRelayPlayerAttached(Entity<RelayInputMoverComponent> entity, ref PlayerAttachedEvent args)
    {
        if (MoverQuery.TryGetComponent(entity.Comp.RelayEntity, out var inputMover))
            SetMoveInput((entity.Comp.RelayEntity, inputMover), MoveButtons.None);
    }

    private void OnRelayPlayerDetached(Entity<RelayInputMoverComponent> entity, ref PlayerDetachedEvent args)
    {
        if (MoverQuery.TryGetComponent(entity.Comp.RelayEntity, out var inputMover))
            SetMoveInput((entity.Comp.RelayEntity, inputMover), MoveButtons.None);
    }

    private void OnPlayerAttached(Entity<InputMoverComponent> entity, ref PlayerAttachedEvent args)
    {
        SetMoveInput(entity, MoveButtons.None);
    }

    private void OnPlayerDetached(Entity<InputMoverComponent> entity, ref PlayerDetachedEvent args)
    {
        SetMoveInput(entity, MoveButtons.None);
    }

    private void OnPilotGetInputs(Entity<PilotComponent> entity, ref GetShuttleInputsEvent args)
    {
        args.GotInput = true;

        if (Paused(args.ShuttleUid) || !CanPilot(args.ShuttleUid) || !HasComp<PhysicsComponent>(args.ShuttleUid))
            return;

        var input = GetPilotVelocityInput(entity.Comp);
        // don't slow down the ship if we're just looking at the console with zero input
        if (input.Brakes == 0f && input.Rotation == 0f && input.Strafe.LengthSquared() == 0f)
            return;

        args.Input = input;
        args.SetMaxVelocity = entity.Comp.SetMaxVelocity;
    }

    private void PilotedShuttleRelayEvent<TEvent>(Entity<PilotedShuttleComponent> entity, ref TEvent args)
    {
        foreach (var pilot in entity.Comp.InputSources)
        {
            var relayEv = new PilotedShuttleRelayedEvent<TEvent>(args);
            RaiseLocalEvent(pilot, ref relayEv);
        }
    }

    protected override bool CanSound()
    {
        return true;
    }

    public override void UpdateBeforeSolve(bool prediction, float frameTime)
    {
        var measure = BeginMovementTiming();
        var started = measure ? Stopwatch.GetTimestamp() : 0;
        base.UpdateBeforeSolve(prediction, frameTime);

        // We use _seenMovers here as well as in UpdateMoverStatusвЂ”this means we
        // cannot have any events get fired while we use it in this while loop.
        _seenMovers.Clear();
        _moversToUpdate.Clear();

        // Don't use EntityQueryEnumerator because admin ghosts have to move on
        // paused maps. Pausing movers is handled via ActiveInputMoverComponent.
        var inputQueryEnumerator = AllEntityQuery<ActiveInputMoverComponent, InputMoverComponent, MetaDataComponent>();
        while (inputQueryEnumerator.MoveNext(out var uid, out var activeComp, out var moverComp, out var meta))
        {
            if (meta.EntityLifeStage >= EntityLifeStage.Terminating || EntityManager.IsQueuedForDeletion(uid))
                continue;

            if (meta.EntityPaused && !_ghostQuery.HasComp(uid)) // Frontier: Skip processing paused entities. Ghosts are excepted for mapping reasons
                continue; // Frontier

            // Brains can gain a mind or a movement relay during play. Keep the mover and recheck it on every pass.
            if (!moverComp.CanMove && _brainQuery.HasComp(uid) &&
                moverComp.HeldMoveButtons == MoveButtons.None && !moverComp.SpeedBoostActive &&
                moverComp.GridVelocityRotation == null && activeComp.RelayedFrom == null &&
                !_actorQuery.HasComp(uid) &&
                !(_mindQuery.TryComp(uid, out var mind) && mind.HasMind) &&
                !RelayQuery.HasComp(uid) && !RelayTargetQuery.HasComp(uid))
                continue;

            if (activeComp.RelayedFrom is {} source)
            {
                _seenRelayMovers.Clear();
                QueueRelaySources(source);
            }

            // If it's already inserted, that's fineвЂ”that means it'll still be
            // handled before its child movers
            AddMover((uid, moverComp));
        }

        ActiveMoverGauge.Set(_moversToUpdate.Count);
        var collected = measure ? Stopwatch.GetTimestamp() : 0;

        BeginParallelMovement(_moversToUpdate.Count);
        var previousCapture = CaptureMoverBranches;
        var previousBranches = MoverBranches;
        var captureBranches = measure && _movementBranchDiagnostics;
        MoverBranchCounts branchCounts = default;
        CaptureMoverBranches = captureBranches;
        if (captureBranches) MoverBranches = default;
        try
        {
            foreach (var ent in _moversToUpdate)
            {
                if (!CanRemainSleeping(ent))
                {
                    HandleMobMovement(ent, frameTime);
                    continue;
                }

                // Tile friction and conveyors consult this for the current substep.
                UsedMobMovement[ent] = true;
                if (captureBranches)
                {
                    MoverBranches.Entered++;
                    MoverBranches.SleepingIdle++;
                    _fastSleepingSamples++;
                }
            }
            if (captureBranches) branchCounts = MoverBranches;
        }
        finally
        {
            CaptureMoverBranches = previousCapture;
            MoverBranches = previousBranches;
        }

        var prepared = measure ? Stopwatch.GetTimestamp() : 0;
        var parallelCount = _movementSteps.Count >= ParallelMovementThreshold ? _movementSteps.Count : 0;
        CompleteParallelMovement(measure, out var calculateTicks, out var applyTicks);
        var moved = measure ? Stopwatch.GetTimestamp() : 0;
        HandleShuttlePilot(frameTime);
        var pilots = measure ? Stopwatch.GetTimestamp() : 0;

        HandleShuttleMovement(frameTime, measure, out var shuttleTiming);
        if (measure)
            RecordMovementTiming(started, collected, prepared, moved, pilots, Stopwatch.GetTimestamp(),
                calculateTicks, applyTicks, _moversToUpdate.Count, parallelCount, shuttleTiming, branchCounts, captureBranches);
        return;

        // When we insert a chain of relay sources we have to flip its ordering
        // It's going to be extremely uncommon for a relay chain to be more than
        // one entity so we just recurse as needed.
        void QueueRelaySources(EntityUid? next)
        {
            // We only care if it's still a mover
            if (!_activeQuery.TryComp(next, out var nextActive)
                || !MoverQuery.TryComp(next, out var nextMover)
                || !_seenRelayMovers.Add(next.Value))
                return;

            Debug.Assert(next.Value != nextActive.RelayedFrom);

            // While it is (as of writing) currently true that this recursion
            // should always terminate due to RelayedFrom always being written
            // in a way that tracks if it's made a loop, we still take the extra
            // memory (and small time cost) of making sure via _seenRelayMovers.
            QueueRelaySources(nextActive.RelayedFrom);
            AddMover((next.Value, nextMover));
        }

        // Track inserts so we have ~ O(1) inserts without duplicates. Hopefully
        // it doesn't matter that both _seenMovers and _moversToUpdate are never
        // trimmed? They should be pretty memory light anyway, and in general
        // it'll be rare for there to be a decrease in movers.
        void AddMover(Entity<InputMoverComponent> entity)
        {
            if (!_seenMovers.Add(entity))
                return;

            _moversToUpdate.Add(entity);
        }
    }

    protected override void CountPreparedMover(in MobMovementStep step, bool queued)
    {
        base.CountPreparedMover(in step, queued);
        if (_actorQuery.HasComp(step.Uid)) MoverBranches.Actors++;
        if (_activeNpcQuery.HasComp(step.Uid)) MoverBranches.ActiveNpcs++;
        if (_brainQuery.HasComp(step.Uid)) MoverBranches.Brains++;
    }

    // Mono: make ShuttleInput
    public ShuttleInput GetPilotVelocityInput(PilotComponent component)
    {
        if (!Timing.InSimulation)
        {
            // Outside of simulation we'll be running client predicted movement per-frame.
            // So return a full-length vector as if it's a full tick.
            // Physics system will have the correct time step anyways.
            ResetSubtick(component);
            ApplyTick(component, 1f);
            return new ShuttleInput(component.CurTickStrafeMovement, component.CurTickRotationMovement, component.CurTickBraking);
        }

        float remainingFraction;

        if (Timing.CurTick > component.LastInputTick)
        {
            component.CurTickStrafeMovement = Vector2.Zero;
            component.CurTickRotationMovement = 0f;
            component.CurTickBraking = 0f;
            remainingFraction = 1;
        }
        else
        {
            remainingFraction = (ushort.MaxValue - component.LastInputSubTick) / (float)ushort.MaxValue;
        }

        ApplyTick(component, remainingFraction);

        // Logger.Info($"{curDir}{walk}{sprint}");
        return new ShuttleInput(component.CurTickStrafeMovement, component.CurTickRotationMovement, component.CurTickBraking);
    }

    private void ResetSubtick(PilotComponent component)
    {
        if (Timing.CurTick <= component.LastInputTick) return;

        component.CurTickStrafeMovement = Vector2.Zero;
        component.CurTickRotationMovement = 0f;
        component.CurTickBraking = 0f;
        component.LastInputTick = Timing.CurTick;
        component.LastInputSubTick = 0;
    }

    protected override void HandleShuttleInput(EntityUid uid, ShuttleButtons button, ushort subTick, bool state)
    {
        if (TryHandleMechFlightInput(uid, button, state))
            return;

        if (!PilotQuery.TryComp(uid, out var pilot) || pilot.Console == null)
            return;

        ResetSubtick(pilot);

        if (subTick >= pilot.LastInputSubTick)
        {
            var fraction = (subTick - pilot.LastInputSubTick) / (float)ushort.MaxValue;

            ApplyTick(pilot, fraction);
            pilot.LastInputSubTick = subTick;
        }

        var buttons = pilot.HeldButtons;

        if (state)
        {
            buttons |= button;
        }
        else
        {
            buttons &= ~button;
        }

        pilot.HeldButtons = buttons;
    }

    private static void ApplyTick(PilotComponent component, float fraction)
    {
        var x = 0;
        var y = 0;
        var rot = 0;
        int brake;

        if ((component.HeldButtons & ShuttleButtons.StrafeLeft) != 0x0)
        {
            x -= 1;
        }

        if ((component.HeldButtons & ShuttleButtons.StrafeRight) != 0x0)
        {
            x += 1;
        }

        component.CurTickStrafeMovement.X += x * fraction;

        if ((component.HeldButtons & ShuttleButtons.StrafeUp) != 0x0)
        {
            y += 1;
        }

        if ((component.HeldButtons & ShuttleButtons.StrafeDown) != 0x0)
        {
            y -= 1;
        }

        component.CurTickStrafeMovement.Y += y * fraction;

        if ((component.HeldButtons & ShuttleButtons.RotateLeft) != 0x0)
        {
            rot -= 1;
        }

        if ((component.HeldButtons & ShuttleButtons.RotateRight) != 0x0)
        {
            rot += 1;
        }

        component.CurTickRotationMovement += rot * fraction;

        if ((component.HeldButtons & ShuttleButtons.Brake) != 0x0)
        {
            brake = 1;
        }
        else
        {
            brake = 0;
        }

        component.CurTickBraking += brake * fraction;
    }

    #region mono
    //
    // Mono: all below code handling shuttle movement has been heavily modified by Monolith
    //

    /// <summary>
    /// Get a shuttle's torque.
    /// </summary>
    public float GetTorque(ShuttleComponent shuttle)
    {
        return shuttle.AngularThrust * shuttle.AngularMultiplier;
    }

    /// <summary>
    /// Get a shuttle's angular acceleration.
    /// </summary>
    public float GetAngularAcceleration(ShuttleComponent shuttle, PhysicsComponent body)
    {
        return GetTorque(shuttle) * body.InvI;
    }

    /// <summary>
    /// Get shuttle thrust force in a given direction.
    /// Takes local direction.
    /// </summary>
    public Vector2 GetDirectionThrust(Vector2 dir, ShuttleComponent shuttle, PhysicsComponent body, TransformComponent xform, bool braking = false)
    {
        if (dir.Length() == 0f)
            return Vector2.Zero;

        dir.Normalize();

        var horizIndex = dir.X > 0 ? 1 : 3; // east else west
        var vertIndex = dir.Y > 0 ? 2 : 0; // north else south
        var profileWeight = braking ? 0f : ShuttleFlightLimits.AccelerationProfileWeight(body.Mass);
        var horizThrust = float.Lerp(shuttle.LinearThrust[horizIndex], shuttle.AccelerationLinearThrust[horizIndex], profileWeight);
        var vertThrust = float.Lerp(shuttle.LinearThrust[vertIndex], shuttle.AccelerationLinearThrust[vertIndex], profileWeight);

        var horizScale = MathF.Abs(horizThrust / dir.X);
        var vertScale = MathF.Abs(vertThrust / dir.Y);
        // prevent NaNs
        dir *= dir.X == 0 ? vertScale : dir.Y == 0 ? horizScale : MathF.Min(horizScale, vertScale);

        var tier = ShuttleFlightLimits.DirectionTier(shuttle, dir, profileWeight);
        return ShuttleFlightLimits.GetFlightThrust(dir * shuttle.AccelerationMultiplier, body.Mass, tier, body.LinearVelocity.Length(), braking);
    }

    /// <summary>
    /// Get shuttle acceleration in a given direction.
    /// Takes local direction.
    /// </summary>
    public Vector2 GetDirectionAccel(Vector2 dir, ShuttleComponent shuttle, PhysicsComponent body, TransformComponent xform, bool braking = false)
    {
        return GetDirectionThrust(dir, shuttle, body, xform, braking) * body.InvMass;
    }

    /// <summary>
    /// Get shuttle thrust force in a given world direction.
    /// </summary>
    public Vector2 GetWorldDirectionThrust(Vector2 dir, ShuttleComponent shuttle, PhysicsComponent body, TransformComponent xform)
    {
        return xform.LocalRotation.RotateVec(GetDirectionThrust((-xform.LocalRotation).RotateVec(dir), shuttle, body, xform));
    }

    /// <summary>
    /// Get shuttle acceleration in a given world direction.
    /// </summary>
    public Vector2 GetWorldDirectionAccel(Vector2 dir, ShuttleComponent shuttle, PhysicsComponent body, TransformComponent xform)
    {
        return GetWorldDirectionThrust(dir, shuttle, body, xform) * body.InvMass;
    }

    private void HandleShuttleMovement(float frameTime, bool measure, out ShuttleMovementTiming timing)
    {
        timing = default;
        // Input callbacks can re-enter content. Keep each invocation's collected
        // inputs/removals separate and release every scratch entry even on failure.
        var reuse = !_shuttleInputBuffersInUse;
        var inputs = reuse ? _shuttleInputBuffer : new List<ShuttleInput>();
        var toRemove = reuse ? _invalidShuttleSourceBuffer : new List<EntityUid>();
        if (reuse)
            _shuttleInputBuffersInUse = true;
        try
        {
            var shuttleQuery = EntityQueryEnumerator<ShuttleComponent, PilotedShuttleComponent, PhysicsComponent>();
            while (shuttleQuery.MoveNext(out var uid, out var shuttle, out var piloted, out var body))
            {
                inputs.Clear();
                // query all our pilots for input
                toRemove.Clear();
                if (measure)
                    timing.Shuttles++;

                var angularMul = 0f;
                var accelMul = 0f;
                var setMaxVel = (float?)0f;
                var autopilotInputs = 0;
                // Keep input sources registered, but leave transit motion to the FTL system.
                var inTransit = FTLQuery.TryComp(uid, out var ftl) &&
                                ftl.State is FTLState.Travelling or FTLState.Arriving;
                foreach (var pilot in piloted.InputSources)
                {
                    var inputsEv = new GetShuttleInputsEvent(frameTime, uid);
                    var handlerStarted = measure ? Stopwatch.GetTimestamp() : 0;
                    RaiseLocalEvent(pilot, ref inputsEv);
                    if (measure)
                    {
                        timing.InputHandlers += Stopwatch.GetTimestamp() - handlerStarted;
                        timing.Sources++;
                    }

                    if (!inputsEv.GotInput)
                        toRemove.Add(pilot);
                    else if (!inTransit && inputsEv.Input != null)
                    {
                        inputs.Add(inputsEv.Input.Value);
                        if (inputsEv.Autopilot)
                            autopilotInputs++;

                        angularMul += inputsEv.AngularMul;
                        accelMul += inputsEv.AccelMul;
                        if (setMaxVel != null && inputsEv.SetMaxVelocity != null)
                            setMaxVel += inputsEv.SetMaxVelocity;
                        else
                            setMaxVel = null;
                    }
                }

                var applyStarted = measure ? Stopwatch.GetTimestamp() : 0;
                foreach (var remUid in toRemove)
                {
                    piloted.InputSources.Remove(remUid);
                }

                shuttle.LastThrust = Vector2.Zero;

                var count = inputs.Count;
                piloted.ActiveSources = count;
                if (autopilotInputs > 0 && autopilotInputs == count)
                    EnsureComp<ShuttleAutopilotActiveComponent>(uid);
                else
                    RemComp<ShuttleAutopilotActiveComponent>(uid);

                if (count == 0)
                {
                    // Clear pilot thrust in transit, but keep the braking effect set by FTL on arrival.
                    if (ftl?.State != FTLState.Arriving)
                        _thruster.DisableLinearThrusters(shuttle);
                    PhysicsSystem.SetSleepingAllowed(uid, body, true);
                    shuttle.AngularMultiplier = shuttle.AccelerationMultiplier = 1f;
                    if (measure)
                        timing.Apply += Stopwatch.GetTimestamp() - applyStarted;
                    continue;
                }
                if (measure)
                {
                    timing.ActiveShuttles++;
                    timing.ActiveSources += count;
                }
                // get the averaged input from all controllers
                var linearInput = Vector2.Zero;
                var angularInput = 0f;
                var brakeInput = 0f;
                foreach (var inp in inputs)
                {
                    linearInput += inp.Strafe.LengthSquared() > 1 ? inp.Strafe.Normalized() : inp.Strafe;
                    angularInput += MathHelper.Clamp(inp.Rotation, -1f, 1f);
                    brakeInput += MathF.Min(inp.Brakes, 1f);
                }
                linearInput /= count;
                angularInput /= count;
                brakeInput /= count;

                // A registered pilot does not by itself require an awake ship.
                // Keep polling its input even while asleep; force/torque wake it normally.
                var requiresSimulation = linearInput != Vector2.Zero || angularInput != 0f ||
                    brakeInput > 0f && (body.LinearVelocity != Vector2.Zero || body.AngularVelocity != 0f);
                PhysicsSystem.SetSleepingAllowed(uid, body, !requiresSimulation);

                angularMul /= count;
                accelMul /= count;
                if (setMaxVel != null)
                    setMaxVel /= count;
                shuttle.AngularMultiplier = angularMul;
                shuttle.AccelerationMultiplier = accelMul;

                var shuttleNorthAngle = _transform.GetWorldRotation(uid);

                var xform = Transform(uid);

                // handle movement: brake
                if (brakeInput > 0f)
                {
                    if (body.LinearVelocity.Length() > 0f)
                    {
                        // Minimum brake velocity for a direction to show its thrust appearance.
                        const float appearanceThreshold = 0.1f;

                        // Get velocity relative to the shuttle so we know which thrusters to fire
                        var shuttleVelocity = (-shuttleNorthAngle).RotateVec(body.LinearVelocity);
                        var force = GetDirectionThrust(-shuttleVelocity, shuttle, body, xform, braking: true);

                        if (force.X < 0f)
                        {
                            _thruster.DisableLinearThrustDirection(shuttle, DirectionFlag.West);
                            if (shuttleVelocity.X < -appearanceThreshold)
                                _thruster.EnableLinearThrustDirection(shuttle, DirectionFlag.East);
                        }
                        else if (force.X > 0f)
                        {
                            _thruster.DisableLinearThrustDirection(shuttle, DirectionFlag.East);
                            if (shuttleVelocity.X > appearanceThreshold)
                                _thruster.EnableLinearThrustDirection(shuttle, DirectionFlag.West);
                        }

                        if (shuttleVelocity.Y < 0f)
                        {
                            _thruster.DisableLinearThrustDirection(shuttle, DirectionFlag.South);
                            if (shuttleVelocity.Y < -appearanceThreshold)
                                _thruster.EnableLinearThrustDirection(shuttle, DirectionFlag.North);
                        }
                        else if (shuttleVelocity.Y > 0f)
                        {
                            _thruster.DisableLinearThrustDirection(shuttle, DirectionFlag.North);
                            if (shuttleVelocity.Y > appearanceThreshold)
                                _thruster.EnableLinearThrustDirection(shuttle, DirectionFlag.South);

                        }

                        var impulse = force * brakeInput * ShuttleComponent.BrakeCoefficient;
                        impulse = shuttleNorthAngle.RotateVec(impulse);
                        var maxForce = body.LinearVelocity.Length() * body.Mass / frameTime;

                        if (maxForce == 0f)
                            impulse = Vector2.Zero;
                        // Don't overshoot
                        else if (impulse.Length() > maxForce)
                            impulse = impulse.Normalized() * maxForce;

                        shuttle.LastThrust += impulse / body.FixturesMass;
                        if (impulse != Vector2.Zero)
                            PhysicsSystem.ApplyForce(uid, impulse, body: body);
                    }
                    else
                    {
                        _thruster.DisableLinearThrusters(shuttle);
                    }

                    if (body.AngularVelocity != 0f)
                    {
                        var torque = shuttle.AngularThrust * brakeInput * (body.AngularVelocity > 0f ? -1f : 1f) * ShuttleComponent.BrakeCoefficient;
                        var torqueMul = body.InvI * frameTime;

                        if (body.AngularVelocity > 0f)
                        {
                            torque = MathF.Max(-body.AngularVelocity / torqueMul, torque);
                        }
                        else
                        {
                            torque = MathF.Min(-body.AngularVelocity / torqueMul, torque);
                        }

                        if (!torque.Equals(0f))
                        {
                            PhysicsSystem.ApplyTorque(uid, torque, body: body);
                            _thruster.SetAngularThrust(shuttle, true);
                        }
                    }
                    else
                    {
                        _thruster.SetAngularThrust(shuttle, false);
                    }
                }

                if (linearInput.Length().Equals(0f))
                {
                    if (brakeInput.Equals(0f))
                        _thruster.DisableLinearThrusters(shuttle);
                }
                else
                {
                    var angle = linearInput.ToWorldAngle();
                    var linearDir = angle.GetDir();
                    var dockFlag = linearDir.AsFlag();

                    var totalForce = GetDirectionThrust(linearInput, shuttle, body, xform);

                    // Won't just do cardinal directions.
                    foreach (var dir in ThrustDirections)
                    {
                        if ((dir & dockFlag) == 0x0)
                            _thruster.DisableLinearThrustDirection(shuttle, dir);
                        else
                            _thruster.EnableLinearThrustDirection(shuttle, dir);
                    }

                    var localVel = (-shuttleNorthAngle).RotateVec(body.LinearVelocity);
                    var speedLimit = ShuttleFlightLimits.MaxSpeed(ShuttleFlightLimits.DirectionTier(shuttle, linearInput), body.FixturesMass);
                    if (setMaxVel is { } speed && float.IsFinite(speed))
                        speedLimit = MathF.Min(speedLimit, MathF.Max(0f, speed));
                    totalForce = ShuttleFlightLimits.LimitThrust(localVel, totalForce, body.Mass, frameTime, speedLimit);

                    totalForce = shuttleNorthAngle.RotateVec(totalForce);

                    shuttle.LastThrust += totalForce / body.FixturesMass;
                    if (totalForce.Length() > 0f)
                        PhysicsSystem.ApplyForce(uid, totalForce, body: body);
                }

                if (MathHelper.CloseTo(angularInput, 0f))
                {
                    if (brakeInput <= 0f)
                        _thruster.SetAngularThrust(shuttle, false);
                }
                else
                {
                    var torque = GetTorque(shuttle) * -angularInput;

                    // Need to cap the velocity if 1 tick of input brings us over cap so we don't continuously
                    // edge onto the cap over and over.
                    var torqueMul = body.InvI * frameTime;

                    torque = Math.Clamp(torque,
                        (-ShuttleComponent.MaxAngularVelocity - body.AngularVelocity) / torqueMul,
                        (ShuttleComponent.MaxAngularVelocity - body.AngularVelocity) / torqueMul);

                    if (!torque.Equals(0f))
                    {
                        PhysicsSystem.ApplyTorque(uid, torque, body: body);
                        _thruster.SetAngularThrust(shuttle, true);
                    }
                }
                if (measure)
                    timing.Apply += Stopwatch.GetTimestamp() - applyStarted;
            }
        }
        finally
        {
            inputs.Clear();
            toRemove.Clear();
            if (reuse)
                _shuttleInputBuffersInUse = false;
        }
    }

    private void HandleShuttlePilot(float frameTime)
    {
        _pilotRegistrations.Clear();

        // We just mark off their movement and the shuttle itself does its own movement
        var activePilotQuery = EntityQueryEnumerator<PilotComponent, InputMoverComponent>();
        while (activePilotQuery.MoveNext(out var uid, out var pilot, out _))
        {
            var consoleEnt = pilot.Console;

            // TODO: This is terrible. Just make a new mover and also make it remote piloting + device networks
            if (_droneQuery.TryComp(consoleEnt, out var cargoConsole))
                consoleEnt = cargoConsole.Entity;

            if (!XformQuery.TryComp(consoleEnt, out var xform))
                continue;

            var gridId = xform.GridUid;
            // This tries to see if the grid is a shuttle and if the console should work.
            if (!MapGridQuery.HasComp(gridId) ||
                !_shuttleQuery.TryGetComponent(gridId, out var shuttleComponent) ||
                !shuttleComponent.Enabled)
                continue;

            _pilotRegistrations.Add((gridId.Value, uid));
        }

        foreach (var (shuttle, pilot) in _pilotRegistrations)
            AddPilot(shuttle, pilot);
    }

    /// <summary>
    /// Registers an entity as an input source for a shuttle.
    /// </summary>
    public void AddPilot(EntityUid shuttleUid, EntityUid pilot)
    {
        var shuttle = EnsureComp<PilotedShuttleComponent>(shuttleUid);
        shuttle.InputSources.Add(pilot);
    }

    #endregion

    // .NET 8 seem to miscompile usage of Vector2.Dot above. This manual outline fixes it pending an upstream fix.
    // See PR #24008
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static float Vector2Dot(Vector2 value1, Vector2 value2)
    {
        return Vector2.Dot(value1, value2);
    }

    private bool CanPilot(EntityUid shuttleUid)
    {
        return !HasComp<PreventPilotComponent>(shuttleUid);
    }

}
