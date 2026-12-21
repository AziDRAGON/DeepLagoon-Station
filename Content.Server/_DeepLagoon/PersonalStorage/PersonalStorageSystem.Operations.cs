using System.IO;
using System.Linq;
using Content.Server._DeepLagoon.CrashRecovery;
using Content.Server.Database;
using Robust.Shared.EntitySerialization;
using Robust.Shared.Map;
using Robust.Shared.Timing;

namespace Content.Server._DeepLagoon.PersonalStorage;

public sealed partial class PersonalStorageSystem
{
    private EntityUid Stage(Work work)
    {
        if (work.Staging is { } existing) return existing;
        var map = _maps.CreateMap(out var id, runMapInit: false); _maps.SetPaused(id, true);
        work.Staging = map;
        return map;
    }

    private EntityUid StageGrid(Work work)
    {
        if (work.StagingGrid is { } existing) return existing;
        var map = Stage(work);
        var grid = _maps.CreateGridEntity(Transform(map).MapID);
        work.StagingGrid = grid;
        var tile = new Tile(_tiles["Plating"].TileId);
        for (var x = -2; x <= 2; x++)
            for (var y = -2; y <= 2; y++) _maps.SetTile(grid.Owner, grid.Comp, new Vector2i(x, y), tile);
        return grid;
    }

    private IEnumerable<bool> Deposit(Work work, EntityUid root)
    {
        work.IsDeposit = true;
        RequireTransporterAccess(work.Context);
        if (root == work.Context.Console || !DepositCanReach(work.Context, root) || !_reserved.Add(root))
            throw new InvalidOperationException("storage_invalid_item");
        work.Reservations.Add(root);
        work.Source = root;
        work.Original = Transform(root).Coordinates;
        if (_containers.TryGetContainingContainer(root, out var originalContainer))
        { work.OriginalContainerOwner = originalContainer.Owner; work.OriginalContainerId = originalContainer.ID; }
        if (InAnotherActorsInventory(root, work.Context.Actor)) throw new InvalidOperationException("storage_graph_changed");
        var capture = new PersonalStorageCapture(EntityManager, _dependencies);
        foreach (var step in capture.Discover(root, work.Graph)) yield return step;
        // Once the live graph is deleted, blueprint references cannot recover a missing lineage.
        foreach (var step in EntityManager.System<Content.Server._Mono.ShipRepair.ShipRepairLineageSystem>()
                     .BindStorageOriginsSteps(work.Graph)) yield return step;
        RequireTransporterAccess(work.Context);
        var contained = _containers.TryGetContainingContainer(root, out var currentContainer);
        if (!StillValid(work.Context) || !DepositCanReach(work.Context, root) ||
            Transform(root).ParentUid != work.Original.EntityId ||
            contained != (work.OriginalContainerOwner != null) ||
            contained && (currentContainer!.Owner != work.OriginalContainerOwner || currentContainer.ID != work.OriginalContainerId) ||
            InAnotherActorsInventory(root, work.Context.Actor)) throw new InvalidOperationException("storage_graph_changed");
        // Reserve the complete manifest in one main-thread transition, before making it inaccessible.
        foreach (var uid in work.Graph)
            if (uid != root)
            {
                if (!_reserved.Add(uid)) throw new InvalidOperationException("storage_item_busy");
                work.Reservations.Add(uid);
            }
        if (Transform(root).Anchored) throw new InvalidOperationException("storage_unanchor_first");
        var staging = StageGrid(work);
        _containers.TryRemoveFromContainer(root, force: true);
        _transform.SetCoordinates(root, new EntityCoordinates(staging, 0, 0));
        work.SourceHeld = true;
        yield return true;
        foreach (var uid in work.Graph)
        {
            EnsureComp<PersonalStorageReservedComponent>(uid);
            _ui.CloseUis(uid);
            yield return true;
        }
        var verified = new List<EntityUid>();
        foreach (var step in capture.Discover(root, verified)) yield return step;
        if (!verified.ToHashSet().SetEquals(work.Graph)) throw new InvalidOperationException("storage_graph_changed");
        // Identity retirement shares the SQL commit with the snapshot, fencing stale gear snapshots/refunds.
        var removal = _recovery.ConsumedItems(work.Graph) ?? throw new InvalidOperationException("storage_run_closed");
        var manifest = new Dictionary<EntityUid, (EntityUid Parent, GameTick Tick)>();
        foreach (var uid in work.Graph)
        {
            SaveMechState(uid);
            manifest.Add(uid, (Transform(uid).ParentUid, MetaData(uid).EntityLastModifiedTick));
            yield return true;
        }
        PersonalStorageSnapshot? snapshot = null;
        foreach (var step in capture.Capture(root, work.Graph, value => snapshot = value, work.Request)) yield return step;
        if (snapshot == null) throw new InvalidOperationException("storage_serialization_failed");
        snapshot = snapshot with { SavedRun = work.Context.Run };
        // No entity mutation can be acknowledged between the final paused-manifest check and this commit.
        verified.Clear();
        foreach (var step in capture.Discover(root, verified)) yield return step;
        if (!verified.ToHashSet().SetEquals(work.Graph)) throw new InvalidOperationException("storage_graph_changed");
        foreach (var (uid, before) in manifest)
        {
            if (TerminatingOrDeleted(uid) || Transform(uid).ParentUid != before.Parent || MetaData(uid).EntityLastModifiedTick != before.Tick)
                throw new InvalidOperationException("storage_graph_changed");
            yield return true;
        }
        // Check before the first commit only: a lost acknowledgement must still retry the
        // same durable request, even if the transporter subsequently leaves the terminal.
        RequireTransporterAccess(work.Context);
        while (!work.Committed)
        {
            if (work.CancelRequested || !Available || _recovery.RunIdentity != work.Context.Run) throw new InvalidOperationException("storage_run_closed");
            var commit = _db.DepositPersonalStorageAsync(work.Context.Scope, work.Context.Run, work.Context.User, snapshot, removal);
            work.Waiting = commit; yield return true;
            Exception? failure = null;
            try { commit.GetAwaiter().GetResult(); work.Committed = true; }
            catch (Exception error) { failure = error; }
            if (failure is InvalidOperationException invalid && invalid.Message.StartsWith("storage_")) throw invalid;
            if (failure != null)
            {
                // A lost commit acknowledgement is ambiguous. Keep the source reserved and retry the
                // same durable operation ID; never restore a source whose snapshot may already exist.
                Log.Warning($"Storage deposit {work.Request} waiting for durable acknowledgement: {failure.Message}");
                var retry = _timing.RealTime + TimeSpan.FromSeconds(2);
                while (_timing.RealTime < retry) yield return true;
            }
        }
        _recovery.Persisted(work.Graph);
        for (var index = work.Graph.Count - 1; index >= 0; index--)
        {
            var uid = work.Graph[index];
            if (!TerminatingOrDeleted(uid)) Del(uid);
            yield return true;
        }
        work.Released = true;
    }

    private IEnumerable<bool> Withdraw(Work work, Guid item)
    {
#if DEEPLAGOON_ENGINE_INCREMENTAL_ENTITY_LOAD
        work.ClaimedItem = item;
        work.Original = Transform(work.Context.Console).Coordinates;
        var claim = _db.BeginPersonalStorageWithdrawalAsync(work.Context.Scope, work.Context.Run, work.Context.User, item, work.Request);
        work.Waiting = claim; yield return true;
        var snapshot = claim.GetAwaiter().GetResult();
        // Bound transient ECS/native-loader memory globally, independently of the stored graph's
        // trusted entity count. Deposits can still retire their existing world graphs concurrently.
        while (_activeLoadUser != null)
        {
            if (work.CancelRequested || !StillValid(work.Context)) throw new InvalidOperationException("storage_graph_changed");
            yield return true;
        }
        _activeLoadUser = work.Context.User;
        if (!StillValid(work.Context)) throw new InvalidOperationException("storage_graph_changed");
        var stagingGrid = StageGrid(work);
        var mapId = Transform(work.Staging!.Value).MapID;
        work.Load = _loader.BeginIncrementalEntityLoad(mapId, () => new StringReader(snapshot.Data),
            new DeserializationOptions { LogInvalidEntities = false }, maximumEntities: snapshot.Item.Entities, stagingParent: stagingGrid);
        while (work.Load.MoveNext())
        {
            if (work.CancelRequested) throw new InvalidOperationException("storage_run_closed");
            yield return true;
        }
        if (work.Load.Root is not { } root) throw new InvalidOperationException("storage_invalid_snapshot");
        work.Source = root;
        var capture = new PersonalStorageCapture(EntityManager, _dependencies);
        foreach (var step in capture.Discover(root, work.Graph)) yield return step;
        if (work.Graph.Count != snapshot.Item.Entities) throw new InvalidOperationException("storage_graph_changed");
        var repairAudit = new Content.Server._Mono.ShipRepair.ShipRepairAuditContext("personal-storage", work.Context.Actor,
            work.Context.Console, work.Context.User, $"stored_item={item} withdrawal={work.Request} storage_root={root}");
        foreach (var step in EntityManager.System<Content.Server._Mono.ShipRepair.ShipRepairLineageSystem>()
                     .PurgeObsoleteSteps(root, auditContext: repairAudit))
            yield return step;
        work.Graph.RemoveAll(uid => TerminatingOrDeleted(uid));
        if (snapshot.SavedRun != work.Context.Run && !TerminatingOrDeleted(root))
        {
            var before = work.Graph.Count;
            foreach (var step in EntityManager.System<Persistence.FactionServerTransferSystem>().RemoveFromSnapshot(root))
                yield return step;
            work.Graph.RemoveAll(uid => TerminatingOrDeleted(uid));
            work.FactionEquipmentRemoved = work.Graph.Count < before;
        }
        work.InvalidatedEntities = snapshot.Item.Entities - work.Graph.Count;
        // Post-mapinit snapshots preserve the entity's lifecycle, so Gun's MapInit
        // handler does not run again. Rebuild its unsaved derived values only after
        // the complete graph (including attachments and contained guns) is ready.
        var guns = EntityManager.System<Content.Server.Weapons.Ranged.Systems.GunSystem>();
        foreach (var uid in work.Graph)
        {
            if (TryComp<Content.Shared.Weapons.Ranged.Components.GunComponent>(uid, out var gun))
                guns.RefreshModifiers((uid, gun));
            yield return true;
        }
        RecoveryExternal? delivery = null;
        if (work.Graph.Count > 0)
            foreach (var step in _recovery.CaptureExternalDeliverySteps(work.Context.User, work.Context.Profile, work.Graph, value => delivery = value))
                yield return step;
        if (delivery == null && work.Graph.Count > 0 || work.CancelRequested || !StillValid(work.Context))
            throw new InvalidOperationException("storage_graph_changed");
        work.Delivery = delivery;
        while (!work.Committed)
        {
            if (work.CancelRequested || !Available || _recovery.RunIdentity != work.Context.Run)
                throw new InvalidOperationException("storage_run_closed");
            var commit = _db.CompletePersonalStorageWithdrawalAsync(work.Context.Scope, work.Context.Run, work.Context.User,
                item, work.Request, work.Context.Profile, delivery, invalidatedEntities: work.InvalidatedEntities);
            work.Waiting = commit; yield return true;
            Exception? failure = null;
            try { commit.GetAwaiter().GetResult(); work.Committed = true; }
            catch (Exception error) { failure = error; }
            if (failure is InvalidOperationException invalid && invalid.Message.StartsWith("storage_")) throw invalid;
            if (failure != null)
            {
                Log.Warning($"Storage withdrawal {work.Request} acknowledgement pending: {failure.Message}");
                var retry = _timing.RealTime + TimeSpan.FromSeconds(2);
                while (_timing.RealTime < retry) yield return true;
            }
        }
        if (work.InvalidatedEntities > 0)
            EntityManager.System<Content.Server._Mono.ShipRepair.ShipRepairAuditSystem>().Write("storage-cleaned", null, null,
                $"invalidated_entities={work.InvalidatedEntities} snapshot_consumed=true", repairAudit);
        if (work.CancelRequested) yield break;
        if (delivery != null) _recovery.AcceptExternalDelivery(delivery, work.Graph);
        work.BridgeAccepted = true;
        if (work.Graph.Count == 0) work.Released = true;
        else ReleaseWithdrawal(work);
        foreach (var uid in work.Graph)
        { RemComp<PersonalStorageMechStateComponent>(uid); _recovery.ExternalDeliveryPublished(uid); yield return true; }
#else
        throw new InvalidOperationException("storage_unavailable");
#pragma warning disable CS0162
        yield break;
#pragma warning restore CS0162
#endif
    }

    private void ReleaseWithdrawal(Work work)
    {
        if (work.Source is not { } root || TerminatingOrDeleted(root)) return;
        if (!TerminatingOrDeleted(work.Context.Console)) _transform.DropNextTo(root, work.Context.Console);
        else if (Exists(work.Original.EntityId)) _transform.SetCoordinates(root, work.Original);
        else if (!TerminatingOrDeleted(work.Context.Actor)) _transform.DropNextTo(root, work.Context.Actor);
        else throw new InvalidOperationException("storage_delivery_unavailable");
        work.Released = true;
    }

    private IEnumerable<bool> Retire(Work work)
    {
        if (work.Waiting is { IsCompleted: false }) { yield return true; }
        if (work.IsDeposit && work.SourceHeld && !work.Committed && work.Source is { } source && !TerminatingOrDeleted(source))
        {
            foreach (var uid in work.Graph)
            {
                if (!TerminatingOrDeleted(uid))
                { RemComp<PersonalStorageReservedComponent>(uid); RemComp<PersonalStorageMechStateComponent>(uid); }
                yield return true;
            }
            var inserted = work.OriginalContainerOwner is { } owner && !TerminatingOrDeleted(owner) &&
                !InAnotherActorsInventory(owner, work.Context.Actor) &&
                _containers.TryGetContainer(owner, work.OriginalContainerId!, out var container) && _containers.Insert(source, container);
            if (!inserted)
            {
                if (work.OriginalContainerOwner == null && Exists(work.Original.EntityId) &&
                    !HasComp<Robust.Shared.Player.ActorComponent>(work.Original.EntityId)) _transform.SetCoordinates(source, work.Original);
                else if (!TerminatingOrDeleted(work.Context.Actor)) _transform.DropNextTo(source, work.Context.Actor);
                else if (!TerminatingOrDeleted(work.Context.Console)) _transform.DropNextTo(source, work.Context.Console);
                else throw new InvalidOperationException("storage_delivery_unavailable");
            }
            work.Released = true;
            yield return true;
        }
        if (!work.IsDeposit && work.Committed && !work.CancelRequested)
        {
            if (!work.BridgeAccepted && work.Delivery != null)
            { _recovery.AcceptExternalDelivery(work.Delivery, work.Graph); work.BridgeAccepted = true; }
            if (!work.Released) ReleaseWithdrawal(work);
            foreach (var uid in work.Graph)
            {
                if (!TerminatingOrDeleted(uid)) RemComp<PersonalStorageMechStateComponent>(uid);
                _recovery.ExternalDeliveryPublished(uid); yield return true;
            }
        }
        if (!work.IsDeposit && !work.Committed && work.ClaimedItem != Guid.Empty && _recovery.RunIdentity == work.Context.Run)
        {
            var cancel = _db.CancelPersonalStorageWithdrawalAsync(work.Context.Scope, work.Context.Run, work.Context.User, work.ClaimedItem, work.Request);
            work.Waiting = cancel; yield return true;
            try { cancel.GetAwaiter().GetResult(); } catch (Exception error) { Log.Warning($"Withdrawal reservation cleanup pending: {error.Message}"); }
        }
#if DEEPLAGOON_ENGINE_INCREMENTAL_ENTITY_LOAD
        if (work.Load != null)
        {
            if (!work.Released)
                foreach (var step in work.Load.CleanupSteps()) yield return step;
            work.Load.Dispose();
        }
#endif
        if (work.IsDeposit && work.Committed && !work.Released)
        {
            for (var i = work.Graph.Count - 1; i >= 0; i--)
            {
                if (!TerminatingOrDeleted(work.Graph[i])) Del(work.Graph[i]);
                yield return true;
            }
        }
        if (work.Staging is { } map && !TerminatingOrDeleted(map)) Del(map);
    }

    private bool InAnotherActorsInventory(EntityUid entity, EntityUid actor)
    {
        var parent = entity;
        for (var depth = 0; depth < 64 && !TerminatingOrDeleted(parent); depth++)
        {
            if (HasComp<Robust.Shared.Player.ActorComponent>(parent)) return parent != actor;
            var next = Transform(parent).ParentUid;
            if (!next.IsValid()) return false;
            parent = next;
        }
        return true;
    }
}
