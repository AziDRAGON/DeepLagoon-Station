using Content.Server._DeepLagoon.CrashRecovery;
using Content.Server._NF.Bank;
using Content.Server.StationEvents.Components;
using Content.Shared._NF.Shipyard.Components;
using Content.Shared.Mind;
using Content.Shared.Mind.Components;
using Content.Shared.Shuttles.Components;
using Content.Shared.Shuttles.Systems;
using Robust.Shared.Map.Components;
using Robust.Shared.Player;

namespace Content.Server._DeepLagoon.Performance;

public sealed partial class StagedMapDeletionSystem
{
    // Scratch data for one decision. Never reuse a protection decision across
    // destructive callbacks. In particular a mind can change without moving.
    private readonly HashSet<EntityUid> _retirementProtection = new();
    private readonly List<(EntityUid Uid, LinkedLifecycleGridParentComponent Links)> _retirementLinks = new();

    // Index only the potential local sources in the current large tree. A new
    // component or an incoming subtree invalidates membership. External references
    // (minds, FTL) and mutable local mind slots are read live before every branch.
    private EntityUid _indexedRoot;
    private readonly List<EntityUid> _localMindSlots = new();

    private void ClearRetirementIndex()
    {
        _indexedRoot = EntityUid.Invalid;
        _localMindSlots.Clear();
        _retirementLinks.Clear();
        _retirementProtection.Clear();
    }

    private void OnProtectionAdded(AddedComponentEventArgs args)
    {
        if (_indexedRoot.IsValid() && args.BaseArgs.Component is ActorComponent or MindContainerComponent
            or BankCharacterComponent or RecoveryBodyComponent or ShipOwnershipComponent or LinkedLifecycleGridParentComponent)
            _indexedRoot = EntityUid.Invalid;
    }

    private void OnProtectionMoved(ref EntParentChangedMessage args)
    {
        if (_roots.Count != 0 && args.Transform.GridUid is { } grid && grid != args.Entity &&
            _roots.TryGetValue(grid, out var pending) && pending.Value.AutomaticGrid &&
            !TerminatingOrDeleted(args.Entity) && !HasComp<Robust.Shared.Audio.Components.AudioComponent>(args.Entity))
            pending.Value.NewCargo = true;
        if (!_indexedRoot.IsValid() || !args.Transform.ParentUid.IsValid()) return;
        if (args.Entity == _indexedRoot || args.Transform.MapUid == _indexedRoot ||
            args.Transform.GridUid == _indexedRoot || IsRetirementDescendant(args.Transform.ParentUid, _indexedRoot, uncertain: true))
            _indexedRoot = EntityUid.Invalid;
    }

    private bool BranchProtected(EntityUid root)
    {
        if (_indexedRoot != root)
        {
            _indexedRoot = EntityUid.Invalid;
            _localMindSlots.Clear();
            if (!TryComp<TransformComponent>(root, out var transform) || !transform.Initialized ||
                (!HasComp<MapComponent>(root) && !HasComp<MapGridComponent>(root)) ||
                !LargeRetirementTree(transform) ||
                !IndexSimpleTree(root))
                return IsRetirementProtected(root);
            _indexedRoot = root;
        }

        IndexedChecks++;
        _retirementProtection.Clear();
        foreach (var uid in _localMindSlots)
            if (TryComp<MindContainerComponent>(uid, out var slot) && slot.HasMind && SourceInside(uid, root))
                return true;

        var minds = AllEntityQuery<MindComponent>();
        while (minds.MoveNext(out var mind))
        {
            if (Inside(mind.OwnedEntity) || Inside(mind.VisitingEntity) || Inside(mind.LastMob) ||
                mind.OriginalOwnedEntity is { } original && TryGetEntity(original, out var body) && Inside(body))
                return true;
        }

        var flights = AllEntityQuery<FTLComponent>();
        while (flights.MoveNext(out var uid, out var flight))
        {
            if (TerminatingOrDeleted(uid) || flight.State is not (FTLState.Starting or FTLState.Travelling or FTLState.Arriving)) continue;
            if (Inside(uid)) return true;
            var target = flight.TargetCoordinates;
            if (TerminatingOrDeleted(target.EntityId)) continue;
            if (Inside(target.EntityId) || _maps.TryFindGridAt(_transform.ToMapCoordinates(target), out var grid, out _) &&
                Inside(grid) && !WaitingForFrozenCopy(uid, flight, grid))
                return true;
        }
        return false;

        bool Inside(EntityUid? uid) => uid is { } entity && SourceInside(entity, root);
    }

    private bool WaitingForFrozenCopy(EntityUid ship, FTLComponent flight, EntityUid grid) =>
        flight.State == FTLState.Travelling && Transform(ship).MapUid is { } hyperspace &&
        HasComp<FTLMapComponent>(hyperspace) &&
        EntityManager.System<Content.Server._DeepLagoon.SpaceChunks.SpaceChunkSystem>()
            .IsFrozenCopyAt(grid, flight.TargetCoordinates);

    private bool LargeRetirementTree(TransformComponent transform)
    {
        if (transform.ChildCount >= 8) return true;
        // A private map often has exactly one child, the entire sold hull.
        var children = transform.ChildEnumerator;
        while (children.MoveNext(out var child))
            if (HasComp<MapGridComponent>(child) && TryComp<TransformComponent>(child, out var grid) &&
                grid.Initialized && grid.ChildCount >= 8) return true;
        return false;
    }

    private bool IndexSimpleTree(EntityUid root)
    {
        // A linked master may cascade outside this tree. Use the complete
        // transitive protection pass for it and for any non-trivial local guard.
        if (Contains<LinkedLifecycleGridParentComponent>() || Contains<ActorComponent>() ||
            Contains<BankCharacterComponent>() || Contains<RecoveryBodyComponent>() ||
            Contains<ShipOwnershipComponent>(exceptRoot: true))
            return false;
        var slots = AllEntityQuery<MindContainerComponent>();
        while (slots.MoveNext(out var uid, out _))
            if (SourceInside(uid, root)) _localMindSlots.Add(uid);
        return true;

        bool Contains<T>(bool exceptRoot = false) where T : Component
        {
            var query = AllEntityQuery<T>();
            while (query.MoveNext(out var uid, out _))
                if ((!exceptRoot || uid != root) && SourceInside(uid, root)) return true;
            return false;
        }
    }

    private bool SourceInside(EntityUid uid, EntityUid root)
    {
        for (var depth = 0; uid.IsValid() && !TerminatingOrDeleted(uid); depth++)
        {
            if (depth >= 512 || !TryComp<TransformComponent>(uid, out var transform))
                throw new InvalidOperationException("Cannot verify retirement ancestry");
            if (uid == root) return true;
            uid = transform.ParentUid;
        }
        return false;
    }

    private void ProtectRetirementAncestry(EntityUid? entity)
    {
        var depth = 0;
        while (entity is { } uid && uid.IsValid() && !TerminatingOrDeleted(uid))
        {
            if (++depth > 512) throw new InvalidOperationException("Protected transform ancestry exceeds 512 entities");
            if (!_retirementProtection.Add(uid)) return;
            if (!TryComp<TransformComponent>(uid, out var transform))
                throw new InvalidOperationException($"Protected entity {uid} has no transform");
            entity = transform.ParentUid;
        }
    }

    internal bool IsRetirementProtected(EntityUid root)
    {
        RefreshRetirementProtection(root);
        return _retirementProtection.Contains(root);
    }

    internal bool AnyRetirementProtected(HashSet<EntityUid> roots)
    {
        // Snapshot commits have no ownership exemption, even for the first root.
        RefreshRetirementProtection(EntityUid.Invalid);
        return _retirementProtection.Overlaps(roots);
    }

    private void RefreshRetirementProtection(EntityUid root)
    {
        ProtectionScans++;
        _retirementProtection.Clear();
        var actors = AllEntityQuery<ActorComponent>();
        while (actors.MoveNext(out var uid, out _)) ProtectRetirementAncestry(uid);
        var containers = AllEntityQuery<MindContainerComponent>();
        while (containers.MoveNext(out var uid, out var container))
            if (container.HasMind) ProtectRetirementAncestry(uid);
        var minds = AllEntityQuery<MindComponent>();
        while (minds.MoveNext(out var mind))
        {
            ProtectRetirementAncestry(mind.OwnedEntity);
            ProtectRetirementAncestry(mind.VisitingEntity);
            ProtectRetirementAncestry(mind.LastMob);
            if (mind.OriginalOwnedEntity is { } original && TryGetEntity(original, out var originalBody))
                ProtectRetirementAncestry(originalBody);
        }
        var characters = AllEntityQuery<BankCharacterComponent>();
        while (characters.MoveNext(out var uid, out _)) ProtectRetirementAncestry(uid);
        var recovery = AllEntityQuery<RecoveryBodyComponent>();
        while (recovery.MoveNext(out var uid, out var body))
            if (body.User != Guid.Empty) ProtectRetirementAncestry(uid);

        var ships = AllEntityQuery<ShipOwnershipComponent>();
        while (ships.MoveNext(out var uid, out _))
        {
            // An explicitly retired empty ship may be a sold/parked original.
            // Ownership must still protect ships inside a retiring map, and
            // ships elsewhere reached through LinkedLifecycleGrid callbacks.
            if (uid != root) ProtectRetirementAncestry(uid);
        }
        var flights = AllEntityQuery<FTLComponent>();
        while (flights.MoveNext(out var uid, out var flight))
        {
            if (TerminatingOrDeleted(uid) || flight.State is not (FTLState.Starting or FTLState.Travelling or FTLState.Arriving)) continue;
            ProtectRetirementAncestry(uid);
            var target = flight.TargetCoordinates;
            if (TerminatingOrDeleted(target.EntityId)) continue;
            ProtectRetirementAncestry(target.EntityId);
            // Map-relative destinations can land on a queued grid at that point.
            if (_maps.TryFindGridAt(_transform.ToMapCoordinates(target), out var grid, out _) &&
                !WaitingForFrozenCopy(uid, flight, grid))
                ProtectRetirementAncestry(grid);
        }

        _retirementLinks.Clear();
        var links = AllEntityQuery<LinkedLifecycleGridParentComponent>();
        while (links.MoveNext(out var uid, out var component))
            if (!TerminatingOrDeleted(uid)) _retirementLinks.Add((uid, component));
        // Deleting a master can synchronously delete a grid outside its transform
        // subtree. Propagate protection backwards through the complete cascade,
        // including linked cycles and a master nested under another branch.
        bool changed;
        do
        {
            changed = false;
            foreach (var (uid, component) in _retirementLinks)
            {
                if (_retirementProtection.Contains(uid)) continue;
                foreach (var linked in component.LinkedEntities)
                {
                    if (!_retirementProtection.Contains(linked)) continue;
                    ProtectRetirementAncestry(uid);
                    changed = true;
                    break;
                }
            }
        } while (changed);
    }

    private bool IsRetirementDescendant(EntityUid entity, EntityUid root, bool uncertain = false)
    {
        for (var depth = 0; entity.IsValid() && !TerminatingOrDeleted(entity); depth++)
        {
            if (entity == root) return true;
            if (depth >= 512 || !TryComp<TransformComponent>(entity, out var transform)) return uncertain;
            entity = transform.ParentUid;
        }
        return false;
    }

    private bool HasPendingAncestor(EntityUid entity)
    {
        for (var depth = 0; depth < 512 && !TerminatingOrDeleted(entity); depth++)
        {
            if (IsPending(entity)) return true;
            if (!TryComp<TransformComponent>(entity, out var transform) || !transform.ParentUid.IsValid()) return false;
            entity = transform.ParentUid;
        }
        return false;
    }

    private void Defer(Removal removal, string reason)
    {
        var node = _roots[removal.Root];
        node.List!.Remove(node);
        removal.RetryAt = _timing.CurTime + TimeSpan.FromSeconds(1);
        if (removal.Priority)
            _priorityRetries.Enqueue(node, removal.RetryAt);
        else
            _waiting.AddLast(node);
        // A real surface must wake for a returning crew. A private, pre-init map
        // cannot run: waking its devices creates sounds whose timers remain paused.
        if (TryComp<MapComponent>(removal.Root, out var map) && map.MapInitialized)
            _maps.SetPaused(map.MapId, false);
        if (TryComp<FTLDestinationComponent>(removal.Root, out var destination) && destination.Enabled)
        {
            destination.Enabled = false;
            Dirty(removal.Root, destination);
        }
        if (_deferredRoots.Add(removal.Root))
            Log.Warning($"Deferred map retirement: root={removal.Root} reason={reason} removed_branches={removal.Branches} pending={PendingCount} deferred={DeferredCount}");
    }
}
