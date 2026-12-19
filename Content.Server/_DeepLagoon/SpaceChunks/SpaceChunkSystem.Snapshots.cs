using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;
using Content.Server.DeviceLinking.Systems;
using Content.Server.Shuttles.Components;
using Content.Server.StationEvents.Components;
using Content.Server.Worldgen.Components.Debris;
using Content.Shared.Chemistry.Components;
using Content.Shared.Chemistry.Components.SolutionManager;
using Content.Shared.Mind.Components;
using Content.Shared.Damage;
using Content.Shared.Item;
using Content.Shared.Materials;
using Content.Shared.Stacks;
using Robust.Shared.Audio.Components;
using Robust.Shared.Containers;
using Robust.Shared.EntitySerialization;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Components;
using Robust.Shared.Player;
using Robust.Shared.Serialization;
using Robust.Shared.Serialization.Manager;
using Robust.Shared.Serialization.Markdown.Mapping;
using Robust.Shared.Timing;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace Content.Server._DeepLagoon.SpaceChunks;

public sealed partial class SpaceChunkSystem
{
    private sealed record Owned(int Entity, Vector2i Chunk, System.Numerics.Vector2 Point);
    private sealed record Link(int Parent, int Child);
    private sealed class Region
    {
        public required Guid Id;
        public required EntityUid Map;
        public required Box2 Bounds;
        public required string File, Hash;
        public required int Alias, Count;
        public required int[] Roots, OriginallyPaused;
        public required Owned[] Ownership;
        public required Link[] Lifecycle;
        public required EntityUid[] RetiringRoots;
        public bool LooseMaterialsOnly;
        public TimeSpan Retry;
    }
    private sealed class Work(EntityUid seed, EntityUid map)
    {
        public readonly EntityUid Seed = seed, Map = map;
        public readonly HashSet<EntityUid> Graph = new(), Roots = new(), PausedByUs = new();
        public readonly List<EntityUid> Linked = new();
        public readonly Dictionary<EntityUid, (GameTick Tick, int Children, EntityUid Parent)> Stamps = new();
        public IEnumerator<bool>? Steps;
        public bool Watching, Changed, Committed, Batched, LooseMaterialsOnly;
        public Box2 Bounds;
        public Task<Region>? Write;
        public Task? Preparation;
        public Region? Result;
        public RetirementBatch? Batch;
        public Task? Verification;
    }
    private readonly Queue<EntityUid> _wake = new();

    private bool IsLooseMaterialStack(EntityUid uid)
    {
        if (!HasComp<StackComponent>(uid) || !HasComp<MaterialComponent>(uid) || !HasComp<ItemComponent>(uid) ||
            HasSpaceGraphLinks(uid) || !TryComp(uid, out TransformComponent? transform) || transform.Anchored)
            return false;

        // Metal sheets store their composition in a private solution entity.
        // It travels with the stack and contributes no other world object.
        var children = transform.ChildEnumerator;
        while (children.MoveNext(out var child))
        {
            if (!TryComp(child, out TransformComponent? childTransform) || childTransform.ChildCount != 0 ||
                HasSpaceGraphLinks(child) || !HasComp<ContainedSolutionComponent>(child) ||
                !TryComp<SolutionComponent>(child, out var solution) || solution.Solution.Name is not { } name ||
                !EntityManager.System<SharedContainerSystem>().TryGetContainer(uid, $"solution@{name}", out var container) ||
                container is not ContainerSlot slot || slot.ContainedEntity != child)
                return false;
        }
        return true;
    }

    private bool HasSpaceGraphLinks(EntityUid uid) =>
        HasComp<MapGridComponent>(uid) || HasComp<JointComponent>(uid) || HasComp<DockingComponent>(uid) ||
        HasComp<LinkedLifecycleGridParentComponent>(uid) || HasComp<LinkedLifecycleGridChildComponent>(uid) ||
        HasComp<OwnedDebrisComponent>(uid);

    private EntityUid RootOf(EntityUid uid, EntityUid map)
    {
        for (var depth = 0; depth < 512; depth++)
        {
            if (TerminatingOrDeleted(uid) || !TryComp<TransformComponent>(uid, out var xform) || xform.MapUid != map)
                throw new InvalidOperationException("Connected graph leaves its space map.");
            if (xform.ParentUid == map) return uid;
            uid = xform.ParentUid;
        }
        throw new InvalidOperationException("Invalid transform hierarchy.");
    }

    private IEnumerable<bool> Capture(Work work)
    {
        var todo = new Stack<EntityUid>(); todo.Push(work.Seed); work.Bounds = Bounds(work.Seed);
        if (_roots.TryGetValue(work.Seed, out var seed) && !seed.CaptureAlone &&
            _residentCells.TryGetValue((work.Map, seed.Cell), out var members))
        {
            var added = 0;
            foreach (var root in members)
                if (root != work.Seed && EligibleRoot(root, work.Map) && _roots.TryGetValue(root, out var state) &&
                    !state.CaptureAlone &&
                    _clock.RealTime - state.Idle >= TimeSpan.FromSeconds(Math.Max(10f, _cfg.GetCVar(SpaceChunkCVars.IdleSeconds))) &&
                    IsLooseMaterialStack(root) == work.LooseMaterialsOnly)
                { work.Batched = true; todo.Push(root); if (++added >= 31) break; }
        }
        var types = new HashSet<Type>();
        while (todo.TryPop(out var uid))
        {
            if (TerminatingOrDeleted(uid)) throw new InvalidOperationException("Space graph changed.");
            if (HasComp<AudioComponent>(uid) || !work.Graph.Add(uid)) continue;
            if (work.Graph.Count > Math.Clamp(_cfg.GetCVar(SpaceChunkCVars.MaximumEntities), 1, 200000))
                throw new InvalidOperationException("Space graph exceeds the snapshot limit.");
            if (HasComp<ActorComponent>(uid) || HasComp<Content.Server._NF.Bank.BankCharacterComponent>(uid) ||
                TryComp<MindContainerComponent>(uid, out var mind) && mind.HasMind || HasComp<Content.Shared.Shuttles.Components.FTLComponent>(uid))
                throw new InvalidOperationException("Space graph is occupied.");
            // Running production and moving bodies remain in the simulation. Never
            // approximate their offline income, fuel consumption or collisions.
            if (TryComp<PhysicsComponent>(uid, out var body) && (body.LinearVelocity.LengthSquared() > .0001f || Math.Abs(body.AngularVelocity) > .001f))
                throw new InvalidOperationException("Moving space graph stays resident.");
            foreach (var component in AllComps(uid))
            {
                types.Add(component.GetType());
                if (component.GetType().Name.Contains("Crypto", StringComparison.Ordinal) || component.GetType().Name == "DataFarmComponent" ||
                    component is Content.Shared._DeepLagoon.Mining.LaserDrillComponent ||
                    component is Content.Shared.Atmos.Components.GasMinerComponent { MinerState: not Content.Shared.Atmos.Components.GasMinerState.Disabled } ||
                    component is Content.Shared._NF.Atmos.Components.GasDepositExtractorComponent { Enabled: true } ||
                    component is Content.Shared.Lathe.LatheComponent { Queue.Count: > 0 })
                    throw new InvalidOperationException("Production keeps this space graph active.");
            }
            var xform = Transform(uid);
            work.Stamps[uid] = (MetaData(uid).EntityLastModifiedTick, xform.ChildCount, xform.ParentUid);
            if (xform.ParentUid == work.Map)
            {
                if (!EligibleRoot(uid, work.Map)) throw new InvalidOperationException("Protected space root.");
                work.Roots.Add(uid); work.Bounds = Box2.Union(work.Bounds, Bounds(uid));
            }
            var children = xform.ChildEnumerator;
            while (children.MoveNext(out var child)) todo.Push(child);
            void Include(EntityUid other) { if (!work.Graph.Contains(other)) todo.Push(RootOf(other, work.Map)); }
            if (TryComp<JointComponent>(uid, out var joints))
            {
                if (joints.Relay is { } relay) Include(relay);
                foreach (var joint in joints.GetJoints.Values) { Include(joint.BodyAUid); Include(joint.BodyBUid); }
            }
            if (TryComp<DockingComponent>(uid, out var dock) && dock.DockedWith is { } otherDock) Include(otherDock);
            if (TryComp<LinkedLifecycleGridParentComponent>(uid, out var parent)) foreach (var linked in parent.LinkedEntities) Include(linked);
            if (TryComp<LinkedLifecycleGridChildComponent>(uid, out var childLink)) Include(childLink.LinkedUid);
            yield return true;
        }
        work.LooseMaterialsOnly = work.LooseMaterialsOnly && work.Roots.All(IsLooseMaterialStack);
        if (Demanded(work.Map, work.Bounds)) throw new OperationCanceledException("Space graph became visible.");
        if (work.Roots.Count > 64 || Cells(work.Bounds).Take(4097).Count() > 4096)
            throw new InvalidOperationException("Space graph exceeds the bounded publication footprint.");
        // The same closure must be frozen before any data is read. Nothing moves
        // to another map while saving, and no live substitutions survive a yield.
        foreach (var uid in work.Graph)
        {
            var before = work.Stamps[uid];
            if (TerminatingOrDeleted(uid) || MetaData(uid).EntityLastModifiedTick != before.Tick || Transform(uid).ChildCount != before.Children || Transform(uid).ParentUid != before.Parent)
                throw new InvalidOperationException("Space hierarchy changed while collecting its closure.");
            if (!MetaData(uid).EntityPaused) { work.PausedByUs.Add(uid); _meta.SetEntityPaused(uid, true); }
            work.Stamps[uid] = (MetaData(uid).EntityLastModifiedTick, Transform(uid).ChildCount, Transform(uid).ParentUid);
            yield return true;
        }
        work.Watching = true;
        var serialization = _dependencies.Resolve<ISerializationManager>();
        var preparation = work.Preparation = ((SerializationManager)serialization).PrepareWritersAsync(types); Observe(preparation);
        while (!preparation.IsCompleted) yield return true;
        preparation.GetAwaiter().GetResult();
        var writer = new EntitySerializer(_dependencies, new SerializationOptions
        { Category = FileCategory.Save, MissingEntityBehaviour = MissingEntityBehaviour.Ignore, RejectExternalReferences = true });
        var alias = writer.ReserveExternalMap(work.Map);
        writer.OnIsSerializeable += (Entity<MetaDataComponent> entity, ref bool allowed) => allowed &= work.Graph.Contains(entity.Owner);
        foreach (var uid in work.Graph) { writer.ReserveYamlIds([uid]); yield return true; }
        var ownership = new List<Owned>(); var lifecycle = new List<Link>();
        var inspected = 0;
        foreach (var uid in work.Graph)
        {
            if (++inspected % 16 == 0) yield return true;
            if (HasComp<MapGridComponent>(uid)) foreach (var _ in writer.PrepareGridComponentSteps(uid)) yield return true;
            if (TryComp<DamageableComponent>(uid, out var damaged) && damaged.Damage.DamageDict.Values.Any(value => value != 0))
                foreach (var _ in writer.PrepareComponentSteps(uid, "Damageable",
                             context => Performance.RuntimeSnapshotDamage.Prepare(damaged, serialization, context))) yield return true;
            if (HasComp<OwnedDebrisComponent>(uid))
            {
                var owned = _debris.ReadPersistenceOwner(uid);
                ownership.Add(new(writer.YamlUidMap[uid], owned.Chunk, owned.Point));
                foreach (var _ in writer.PrepareComponentSteps(uid, "OwnedDebris", context => _debris.PreparePersistenceOwner(uid, context))) yield return true;
            }
            if (HasComp<LinkedLifecycleGridParentComponent>(uid) || HasComp<LinkedLifecycleGridChildComponent>(uid))
                work.Linked.Add(uid);
            if (TryComp<LinkedLifecycleGridParentComponent>(uid, out var links))
                foreach (var child in links.LinkedEntities) lifecycle.Add(new(writer.YamlUidMap[uid], writer.YamlUidMap[child]));
            if (TryComp<LinkedLifecycleGridChildComponent>(uid, out var childLink)) lifecycle.Add(new(writer.YamlUidMap[childLink.LinkedUid], writer.YamlUidMap[uid]));
        }
        foreach (var uid in work.Graph)
        {
            // External device links are rejected by the closed serializer rather
            // than silently severed when a region sleeps.
            if (MetaData(uid).EntityPrototype is { MapSavable: false }) writer.SerializeRuntimeEntity(uid, work.Graph);
            else writer.SerializeEntity(uid);
            yield return true;
        }
        if (writer.ErroringEntities.Count != 0 || writer.EntityData.Count != work.Graph.Count) throw new InvalidDataException("Incomplete space snapshot.");
        var id = Guid.NewGuid();
        var directory = Path.Combine(_resources.UserData.RootDir ?? throw new InvalidOperationException("Space storage unavailable."), "space-chunks", _run.ToString("N"), _epoch.ToString());
        var file = Path.Combine(directory, id.ToString("N") + ".yml");
        var metadata = writer.WriteMetadata(); var palette = writer.WriteTileMap();
        var grids = writer.WriteIds(writer.Grids); var maps = writer.WriteIds(writer.Maps);
        var orphans = writer.WriteIds(writer.Orphans); var nullspace = writer.WriteIds(writer.Nullspace);
        var descriptor = new Region
        {
            Id = id, Map = work.Map, Bounds = work.Bounds, File = file, Hash = "", Alias = alias, Count = work.Graph.Count,
            Roots = work.Roots.Select(uid => writer.YamlUidMap[uid]).ToArray(), RetiringRoots = work.Roots.ToArray(),
            OriginallyPaused = work.Graph.Where(uid => !work.PausedByUs.Contains(uid)).Select(uid => writer.YamlUidMap[uid]).ToArray(),
            Ownership = ownership.ToArray(), Lifecycle = lifecycle.ToArray(), LooseMaterialsOnly = work.LooseMaterialsOnly,
        };
        var write = work.Write = Task.Run(() =>
        {
            Directory.CreateDirectory(directory);
            try
            {
                var data = new MappingDataNode { { "meta", metadata }, { "maps", maps }, { "grids", grids },
                    { "orphans", orphans }, { "nullspace", nullspace }, { "tilemap", palette }, { "entities", writer.WriteEntitySection() } };
                using (var stream = new FileStream(file + ".tmp", FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    using (var text = new StreamWriter(stream, leaveOpen: true))
                    { new YamlStream { new YamlDocument(data.ToYaml()) }.Save(new YamlMappingFix(new Emitter(text)), false); text.Flush(); }
                    stream.Flush(true);
                }
                using (var check = File.OpenRead(file + ".tmp")) descriptor.Hash = Convert.ToHexString(SHA256.HashData(check));
                File.Move(file + ".tmp", file);
                using (var stream = new FileStream(file + ".json.tmp", FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    JsonSerializer.Serialize(stream, descriptor, new JsonSerializerOptions { IncludeFields = true }); stream.Flush(true);
                }
                File.Move(file + ".json.tmp", file + ".json");
                return descriptor;
            }
            catch { DeleteFiles(file); throw; }
        });
        Observe(write); while (!write.IsCompleted) yield return true;
        var saved = write.GetAwaiter().GetResult();
        foreach (var (uid, stamp) in work.Stamps)
        {
            if (TerminatingOrDeleted(uid) || MetaData(uid).EntityLastModifiedTick != stamp.Tick || Transform(uid).ChildCount != stamp.Children || Transform(uid).ParentUid != stamp.Parent)
                throw new InvalidOperationException("Space graph changed after capture.");
            yield return true;
        }
        work.Result = saved;
    }

    private void AdvanceCapture()
    {
        var work = _work!;
        var budget = Budget;
        try
        {
            if (work.Committed)
            {
                var retireStart = Stopwatch.GetTimestamp();
                for (var i = 0; i < WorkStepLimit; i++)
                {
                    if (!work.Steps!.MoveNext()) { work.Steps.Dispose(); _work = null; return; }
                    if (Stopwatch.GetElapsedTime(retireStart) >= budget) return;
                }
                return;
            }
            if (!Enabled || work.Changed || Demanded(work.Map, work.Bounds)) throw new OperationCanceledException("Space graph became active.");
            if (work.Batch is { } registered)
            {
                // Keep watching until the independent read-back completes. A
                // change here can still be rolled back without touching links.
                if (work.Verification == null)
                {
                    var region = registered.Region;
                    work.Verification = Task.Run(() => Performance.RuntimeSnapshotFiles.VerifyAndBackUp(region.File, region.Hash));
                    Observe(work.Verification);
                    return;
                }
                if (!work.Verification.IsCompleted) return;
                work.Verification.GetAwaiter().GetResult();
                if (work.Roots.Any(root => !CanFreezeRoot(root, work.Map) || !MetaData(root).EntityPaused) ||
                    EntityManager.System<Performance.StagedMapDeletionSystem>().AnyRetirementProtected(work.Roots))
                    throw new OperationCanceledException("Space graph became protected before retirement.");
                work.Watching = false;
                // Isolate in the same update as the last ownership check. No
                // lifecycle link or queue entry changes until all roots move.
                IsolateOriginals(work, registered);
                registered.Ready = true;
                work.Committed = true;
                work.Steps = RetireGraph(work).GetEnumerator();
                Log.Info($"Space region sleeping: id={registered.Region.Id}, roots={work.Roots.Count}, entities={registered.Region.Count}, hash={registered.Region.Hash}");
                return;
            }
            if (work.Preparation is { IsCompleted: false } || work.Write is { IsCompleted: false }) return;
            var start = Stopwatch.GetTimestamp();
            for (var i = 0; i < WorkStepLimit; i++)
            {
                if (!work.Steps!.MoveNext())
                {
                    var region = work.Result ?? throw new InvalidDataException("No space snapshot.");
                    // A mind or a flight can acquire an external reference without
                    // changing a single entity in the graph while its file is written.
                    if (work.Roots.Any(root => !EligibleRoot(root, work.Map)) ||
                        EntityManager.System<Performance.StagedMapDeletionSystem>().AnyRetirementProtected(work.Roots))
                        throw new OperationCanceledException("Space graph became protected before commit.");
                    _cold.Add(region.Id, region);
                    foreach (var cell in Cells(region.Bounds))
                    {
                        if (!_coldCells.TryGetValue((region.Map, cell), out var ids)) _coldCells[(region.Map, cell)] = ids = new();
                        ids.Add(region.Id);
                    }
                    var batch = work.Batch = new RetirementBatch(region, work.Graph);
                    _retiringEntities += region.Count;
                    foreach (var root in work.Roots)
                    {
                        _retiring.Add(root);
                        _retiringBatches[root] = batch;
                        RemoveResidentRoot(root);
                    }
                    work.Steps.Dispose();
                    work.Steps = null;
                    return;
                }
                if (work.Preparation is { IsCompleted: false } || work.Write is { IsCompleted: false } ||
                    Stopwatch.GetElapsedTime(start) >= budget) return;
            }
        }
        catch (Exception error)
        {
            if (work.Committed)
            {
                work.Steps?.Dispose(); work.Steps = RetireGraph(work).GetEnumerator();
                Log.Error($"Space graph retirement retry {work.Seed}: {error}"); return;
            }
            // A bad neighbour must not indefinitely veto every independent
            // object in its cell. Retry the seed alone, keeping mandatory links.
            if (_roots.TryGetValue(work.Seed, out var entry))
            {
                if (work.Batched) entry.CaptureAlone = true;
                else entry.Idle = _clock.RealTime + TimeSpan.FromMinutes(5);
            }
            if (error is not OperationCanceledException) Log.Debug($"Space snapshot retained resident graph {work.Seed}: {error.Message}");
            CancelCapture();
        }
    }
    private void IsolateOriginals(Work work, RetirementBatch batch)
    {
        // A live grid can take a paused item as it crosses the item's position.
        // Move every verified original off the live map before queued deletion.
        batch.Staging = _maps.CreateMap(out var id, runMapInit: false);
        _staging.Add(batch.Staging);
        _maps.SetPaused(id, true);
        foreach (var root in work.Roots)
        {
            if (TerminatingOrDeleted(root) || Transform(root).ParentUid != work.Map ||
                !MetaData(root).EntityPaused || ProtectedOriginal(root))
                throw new InvalidOperationException($"Original {root} no longer belongs to the frozen graph.");
            _transform.SetCoordinates(root, new EntityCoordinates(batch.Staging, Transform(root).LocalPosition));
        }
        foreach (var root in work.Roots)
            if (TerminatingOrDeleted(root) || Transform(root).ParentUid != batch.Staging ||
                !MetaData(root).EntityPaused || ProtectedOriginal(root))
                throw new InvalidOperationException($"Could not isolate original {root}.");
    }

    private void UndoIsolation(Work work, RetirementBatch batch)
    {
        foreach (var root in work.Roots)
        {
            if (TerminatingOrDeleted(root))
                throw new InvalidOperationException($"Original {root} disappeared during isolation.");
            if (Transform(root).ParentUid == batch.Staging)
                _transform.SetCoordinates(root, new EntityCoordinates(work.Map, Transform(root).LocalPosition));
        }
        // Moving back to a running map may release an explicit pause.
        foreach (var uid in work.Graph)
            if (!work.PausedByUs.Contains(uid) && !TerminatingOrDeleted(uid) && !MetaData(uid).EntityPaused)
                _meta.SetEntityPaused(uid, true);
        if (!TerminatingOrDeleted(batch.Staging) && Transform(batch.Staging).ChildCount == 0)
            EntityManager.System<Performance.StagedMapDeletionSystem>().Queue(batch.Staging);
    }

    private IEnumerable<bool> RetireGraph(Work work)
    {
        foreach (var uid in work.Linked)
        {
            if (!TerminatingOrDeleted(uid)) { RemComp<LinkedLifecycleGridParentComponent>(uid); RemComp<LinkedLifecycleGridChildComponent>(uid); }
            yield return true;
        }
        foreach (var root in work.Roots)
        { EntityManager.System<Performance.StagedMapDeletionSystem>().Queue(root); yield return true; }
    }
    private void CancelCapture()
    {
        if (_work is not { } work) return;
        work.Watching = false; work.Steps?.Dispose(); _work = null;
        if (!work.Committed)
        {
            if (work.Batch is { } batch)
            {
                if (batch.Staging.IsValid())
                {
                    try { UndoIsolation(work, batch); }
                    catch (Exception ex)
                    {
                        // Keep both copies and block publication of this region.
                        // Other ships must still be able to request their loads.
                        Log.Error($"Space retirement rollback failed. Retained {batch.Region.Id} and staging {batch.Staging}: {ex}");
                        return;
                    }
                }
                ForgetRegion(batch.Region);
                foreach (var root in work.Roots)
                {
                    _retiring.Remove(root);
                    if (_retiringBatches.Remove(root) && --batch.Remaining == 0)
                        _retiringEntities -= batch.Region.Count;
                    Track(root);
                }
            }
            foreach (var uid in work.PausedByUs) _wake.Enqueue(uid);
            if (work.Write is { } write) Observe((work.Verification ?? write).ContinueWith(_ =>
            { if (write.Status == TaskStatus.RanToCompletion) DeleteFiles(write.GetAwaiter().GetResult().File); }, TaskScheduler.Default));
        }
    }
    private static void Observe(Task task) => _ = task.ContinueWith(t => { _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
    private static void DeleteFiles(string file) => Performance.RuntimeSnapshotFiles.Delete(file);
    private static void DeleteLater(string file) => Observe(Task.Run(() => DeleteFiles(file)));
}
