using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Content.Server.DeviceNetwork.Systems;
using Content.Server.StationEvents.Components;
using Content.Shared.DeviceNetwork.Components;
using Content.Server.Shuttles.Components;
using Content.Server.Shuttles.Systems;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Dynamics.Joints;
using Robust.Shared.EntitySerialization.Systems;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace Content.Server._DeepLagoon.SpaceChunks;

public sealed partial class SpaceChunkSystem
{
    private static TextReader OpenRegion(Region region)
    {
        var file = new FileStream(region.File, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        try
        {
            if (Convert.ToHexString(SHA256.HashData(file)) != region.Hash)
                throw new InvalidDataException("Space snapshot checksum mismatch.");
            file.Position = 0; return new StreamReader(file);
        }
        catch { file.Dispose(); throw; }
    }

    private sealed class Load(Region region, EntityUid staging, MapLoaderSystem.IncrementalRegionLoad reader)
    {
        public readonly Region Region = region;
        public readonly EntityUid Staging = staging;
        public readonly MapLoaderSystem.IncrementalRegionLoad Reader = reader;
        public IEnumerator<bool>? Prepare;
        public readonly List<EntityUid> Resume = new();
        public bool Published;
        public bool Urgent;
        public readonly List<JointState> Joints = new();
        public readonly List<(EntityUid A, EntityUid B)> Docks = new();
    }
    private bool StartRequestedLoad()
    {
        _waitingForRetirement = false;
        return TryStartRequestedLoad(_urgentRequestQueue, urgent: true) || TryStartRequestedLoad(_requestQueue, urgent: false);
    }

    private bool TryStartRequestedLoad(LinkedList<Guid> queue, bool urgent)
    {
        var candidates = Math.Min(32, queue.Count);
        for (var attempt = 0; attempt < candidates && queue.First is { } node; attempt++)
        {
            var id = node.Value;
            queue.RemoveFirst();
            if (!_cold.TryGetValue(id, out var region)) { _requested.Remove(id); continue; }
            if (region.Retry > _clock.RealTime || !World(region.Map))
            { queue.AddLast(node); continue; }
            var waiting = false;
            foreach (var root in region.RetiringRoots)
            {
                if (!Exists(root)) continue;
                waiting = true;
                if (urgent) EntityManager.System<Performance.StagedMapDeletionSystem>().Prioritize(root);
            }
            if (waiting)
            {
                _waitingForRetirement |= urgent;
                queue.AddLast(node);
                continue;
            }
            var staging = EntityUid.Invalid;
            try
            {
                staging = _maps.CreateMap(out var mapId, runMapInit: false);
                _maps.SetPaused(mapId, true);
                _staging.Add(staging);
                var reader = _loader.BeginIncrementalRegionLoad(region.Map, staging, region.Alias, () => OpenRegion(region));
                _load = new(region, staging, reader) { Urgent = urgent };
                return true;
            }
            catch (Exception error)
            {
                region.Retry = _clock.RealTime + TimeSpan.FromSeconds(30);
                queue.AddLast(node);
                if (staging.IsValid())
                {
                    _staging.Remove(staging);
                    EntityManager.System<Performance.StagedMapDeletionSystem>().Queue(staging);
                }
                Log.Error($"Cannot start space restore; snapshot retained {region.Id}: {error}");
                return false;
            }
        }
        return false;
    }
    private IEnumerable<bool> PrepareRegion(Load work)
    {
        var source = work.Region; var reader = work.Reader;
        if (reader.Entities.Count != source.Count || reader.Roots.Count != source.Roots.Length ||
            !source.Roots.Select(reader.ResolveYaml).ToHashSet().SetEquals(reader.Roots))
            throw new InvalidDataException("Incomplete region load; durable snapshot retained.");
        var paused = source.OriginallyPaused.Select(reader.ResolveYaml).ToHashSet();
        var network = EntityManager.System<DeviceNetworkSystem>();
        var known = new HashSet<(EntityUid, EntityUid, string)>();
        foreach (var uid in reader.Entities)
        {
            if (TerminatingOrDeleted(uid)) throw new InvalidDataException("Region entity disappeared before publication.");
            if (TryComp<DeviceNetworkComponent>(uid, out var device)) network.RestoreDeviceConnection(uid, device);
            if (!paused.Contains(uid)) work.Resume.Add(uid);
            if (TryComp<JointComponent>(uid, out var joints))
                foreach (var joint in joints.GetJoints.Values)
                    if (known.Add((joint.BodyAUid, joint.BodyBUid, joint.ID))) work.Joints.Add(joint.GetState(EntityManager));
            if (TryComp<DockingComponent>(uid, out var dock) && dock.DockedWith is { } peer && uid.Id < peer.Id) work.Docks.Add((uid, peer));
            yield return true;
        }
        foreach (var link in source.Lifecycle)
        {
            var parent = reader.ResolveYaml(link.Parent); var child = reader.ResolveYaml(link.Child);
            EnsureComp<LinkedLifecycleGridParentComponent>(parent).LinkedEntities.Add(child);
            EnsureComp<LinkedLifecycleGridChildComponent>(child).LinkedUid = parent;
            yield return true;
        }
    }
    private void AdvanceLoad()
    {
        var work = _load!;
        try
        {
            if (!World(work.Region.Map)) throw new OperationCanceledException("Space map no longer exists.");
            if (work.Reader.WaitingForRead) return;
            var start = Stopwatch.GetTimestamp();
            var budget = Budget;
            for (var i = 0; i < 1024; i++)
            {
                if (work.Prepare != null)
                {
                    if (!work.Prepare.MoveNext())
                    {
                        // All components are started and validated while private and
                        // paused. Publish the connected roots in one transaction.
                        foreach (var root in work.Reader.Roots)
                        {
                            var xform = Transform(root);
                            _transform.SetCoordinates(root, new EntityCoordinates(work.Region.Map, xform.LocalPosition));
                        }
                        foreach (var owned in work.Region.Ownership)
                            _debris.RestorePersistenceOwner(work.Reader.ResolveYaml(owned.Entity), work.Region.Map, owned.Chunk, owned.Point);
                        _physicsJoints.RestoreClosedGraphJoints(work.Joints, work.Reader.Entities.ToHashSet());
                        foreach (var (a, b) in work.Docks)
                            EntityManager.System<DockingSystem>().Dock((a, Comp<DockingComponent>(a)), (b, Comp<DockingComponent>(b)), restoreSavedState: true);
                        work.Published = true;
                        // SetCoordinates can inherit the live map's pause state. Restore
                        // explicit self-pauses before any system can simulate this graph.
                        foreach (var id in work.Region.OriginallyPaused) _meta.SetEntityPaused(work.Reader.ResolveYaml(id), true);
                        foreach (var uid in work.Resume) if (MetaData(uid).EntityPaused) _wake.Enqueue(uid);
                        foreach (var root in work.Reader.Roots) Track(root);
                        ForgetRegion(work.Region);
                        work.Prepare.Dispose(); work.Reader.Dispose(); _load = null;
                        EntityManager.System<Performance.StagedMapDeletionSystem>().Queue(work.Staging); _staging.Remove(work.Staging);
                        DeleteLater(work.Region.File);
                        Log.Info($"Space region restored: id={work.Region.Id}, roots={work.Region.Roots.Length}, entities={work.Region.Count}");
                        return;
                    }
                }
                else if (!work.Reader.MoveNext()) work.Prepare = PrepareRegion(work).GetEnumerator();
                if (work.Reader.WaitingForRead || Stopwatch.GetElapsedTime(start) >= budget) return;
            }
        }
        catch (Exception error)
        {
            work.Region.Retry = _clock.RealTime + TimeSpan.FromSeconds(30);
            Log.Error($"Space region restore failed; snapshot retained {work.Region.Id}: {error}");
            CancelLoad();
        }
    }
    private void ForgetRegion(Region region)
    {
        _cold.Remove(region.Id);
        if (_requested.Remove(region.Id, out var node)) node.List?.Remove(node);
        foreach (var cell in Cells(region.Bounds))
            if (_coldCells.TryGetValue((region.Map, cell), out var ids))
            { ids.Remove(region.Id); if (ids.Count == 0) _coldCells.Remove((region.Map, cell)); }
    }
    private void CancelLoad()
    {
        if (_load is not { } work) return;
        work.Prepare?.Dispose(); work.Reader.Dispose(); _load = null;
        if (_requested.TryGetValue(work.Region.Id, out var node) && node.List == null)
            (work.Urgent ? _urgentRequestQueue : _requestQueue).AddLast(node);
        // Partial publication is rolled back to the private map before staged
        // cleanup. The durable copy remains the authority until success.
        foreach (var root in work.Reader.Roots)
            if (!TerminatingOrDeleted(root) && Transform(root).MapUid != work.Staging)
                _transform.SetCoordinates(root, new EntityCoordinates(work.Staging, Transform(root).LocalPosition));
        _garbage.Enqueue(work.Reader.Entities.GetEnumerator());
        EntityManager.System<Performance.StagedMapDeletionSystem>().Queue(work.Staging);
        _staging.Remove(work.Staging);
    }
}
