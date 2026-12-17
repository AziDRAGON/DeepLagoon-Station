using Stopwatch = System.Diagnostics.Stopwatch;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;
using Content.Server._DeepLagoon.Performance;
using Content.Server._DeepLagoon.Salvage;
using Content.Server.DeviceLinking.Systems;
using Content.Server.DeviceNetwork.Systems;
using Content.Server.Salvage.Expeditions;
using Content.Server.Shuttles.Components;
using Content.Shared.Damage;
using Content.Shared.DeviceNetwork.Components;
using Content.Shared.Mind.Components;
using Content.Shared._Mono.VendingMachine;
using Content.Shared.Salvage.Expeditions;
using Content.Shared.Shuttles.Components;
using Content.Shared.Weapons.Ranged.Components;
using Content.Shared.Weapons.Ranged.Systems;
using Robust.Shared.Audio;
using Robust.Shared.Audio.Components;
using Robust.Shared.ContentPack;
using Robust.Shared.EntitySerialization;
using Robust.Shared.EntitySerialization.Systems;
using Robust.Shared.IoC;
using Robust.Shared.Map.Components;
using Robust.Shared.Map.Events;
using Robust.Shared.Player;
using Robust.Shared.Serialization;
using Robust.Shared.Serialization.Manager;
using Robust.Shared.Serialization.Markdown.Mapping;
using Robust.Shared.Timing;
using Robust.Shared.Utility;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Content.Server._DeepLagoon.Voyages;

public sealed partial class SectorExpeditionSystem
{
    [Dependency] private IDependencyCollection _planetDependencies = default!;
    private readonly Dictionary<(string Sector, int Planet), SleepingPlanet> _sleepingPlanets = new();
    private readonly Dictionary<EntityUid, TimeSpan> _planetIdleSince = new();
    private readonly HashSet<EntityUid> _unloadingPlanets = new();
    private readonly Queue<IEnumerator<EntityUid>> _planetGarbage = new();
    private PlanetCapture? _planetCapture;
    private PlanetRestore? _planetRestore;
    private uint _planetEpoch;
    private static readonly TimeSpan PlanetWorkBudget = TimeSpan.FromMilliseconds(.5);

    private sealed record PlanetSong(string? Path, string? Collection, int Index)
    {
        public static PlanetSong? Capture(ResolvedSoundSpecifier? song) => song switch
        {
            null => null,
            ResolvedPathSpecifier path => new(path.Path.ToString(), null, 0),
            ResolvedCollectionSpecifier { Collection: { } collection } songCollection => new(null, collection.Id, songCollection.Index),
            _ => throw new InvalidDataException("Unsupported resolved expedition song; original planet retained."),
        };

        public ResolvedSoundSpecifier Restore() => Path != null
            ? new ResolvedPathSpecifier(Path)
            : new ResolvedCollectionSpecifier(Collection ?? throw new InvalidDataException("Missing expedition sound collection."), Index);
    }
    private sealed record PlanetMission(SalvageMissionParams Parameters, bool Completed, int ObjectivesTotal,
        int ObjectivesCompleted, int RewardAmount, bool DispatchedFromOutpost, TimeSpan Duration, bool Settled, PlanetSong? Song);
    private sealed record SleepingPlanet(string File, string Hash, int Count, Vector2 Origin, PlanetMission Mission,
        Visit[] Visits, Guid[] WorkProof, bool Finished, EntityUid RetiringMap, EntityUid[] PurchaseGrids);
    private sealed class PlanetCapture((string Sector, int Planet) key, EntityUid map)
    {
        public readonly (string Sector, int Planet) Key = key;
        public readonly EntityUid Map = map;
        public IEnumerator<bool>? Steps;
        public SleepingPlanet? Result;
        public Task<SleepingPlanet>? Write;
        public Task? Preparation;
        public bool Changed;
        public readonly HashSet<EntityUid> Graph = new();
    }
    private sealed class PlanetRestore((string Sector, int Planet) key, SleepingPlanet snapshot)
    {
        public readonly (string Sector, int Planet) Key = key;
        public readonly SleepingPlanet Snapshot = snapshot;
        public MapLoaderSystem.IncrementalMapLoad? Load;
        public IEnumerator<bool>? Equipment;
        public readonly TaskCompletionSource<EntityUid> Completion = new();
    }

    // Shutdown of a saved surface must not finish/pay a mission or forget its saved state.
    public bool IsUnloadingSectorPlanet(EntityUid map) => _unloadingPlanets.Contains(map) ||
        _planetRestore?.Load?.Entities.Contains(map) == true;

    public bool IsIdleRetainedPlanet(EntityUid map) => _retainedPlanets.Contains(map) &&
        !TerminatingOrDeleted(map) && MetaData(map).EntityPaused && !HasPendingSectorLanding(map);

    public bool SuspendPlanetStreaming(EntityUid grid)
    {
        var map = Transform(grid).MapUid ?? grid;
        return IsIdleRetainedPlanet(map) || _unloadingPlanets.Contains(map) ||
               _planetRestore?.Load?.AllocatedMaps.Any(allocated => allocated.Owner == map) == true;
    }

    private bool PlanetCanSleep(EntityUid map)
    {
        if (TerminatingOrDeleted(map) || !MetaData(map).EntityPaused || !_retainedPlanets.Contains(map) ||
            EntityManager.System<Content.Server._DeepLagoon.Cleanup.AgeCleanupSystem>().IsKeptGrid(map) ||
            EntityManager.System<StagedMapDeletionSystem>().IsPending(map) || _completions.ContainsKey(map) || _settling.Contains(map) ||
            HasPendingSectorLanding(map) || !TryComp<SalvageExpeditionComponent>(map, out var mission) || mission.MissionParams == null ||
            !_landingOrigins.ContainsKey(map) || mission.Stage != ExpeditionStage.Running) return false;
        if (!EntityManager.System<Content.Server.Parallax.BiomeSystem>().CanPersistRuntimeBiome(map)) return false;
        if (_trips.Values.Any(t => t.PlanetMap == map && t.Phase is Phase.Planet or Phase.GeneratingPlanet or Phase.LeavingPlanet)) return false;
        foreach (var session in _players.Sessions)
            if (session.AttachedEntity is { } actor && Exists(actor) && Transform(actor).MapUid == map) return false;
        // Include ships not registered with the expedition system, and FTL arrivals
        // which still physically occupy hyperspace rather than this map.
        var jumps = AllEntityQuery<FTLComponent>();
        while (jumps.MoveNext(out var jump))
            if (Exists(jump.TargetCoordinates.EntityId) && _transform.GetMap(jump.TargetCoordinates) == map) return false;
        return true;
    }

    private void QueueIdlePlanetSnapshots()
    {
        // Keep all idle clocks moving even while the single writer is busy. A failed
        // early entry must never take precedence over a later, longer-waiting map.
        var now = _timing.RealTime;
        var oldest = TimeSpan.MaxValue;
        PlanetCapture? next = null;
        foreach (var (key, map) in _planetMaps)
        {
            if (!_retainedPlanets.Contains(map) || TerminatingOrDeleted(map) ||
                !MetaData(map).EntityPaused || _planetLaunching.Contains(key))
            {
                _planetIdleSince.Remove(map);
                continue;
            }
            if (!_planetIdleSince.TryGetValue(map, out var since))
            {
                _planetIdleSince[map] = now;
                continue;
            }
            if (_planetCapture != null || _planetRestore != null || since >= oldest ||
                now - since < TimeSpan.FromSeconds(30))
                continue;
            if (!PlanetCanSleep(map))
            {
                _planetIdleSince[map] = now;
                continue;
            }
            oldest = since;
            next = new PlanetCapture(key, map);
        }
        if (next == null) return;
        _planetCapture = next;
        EntityManager.EntityDirtied += OnPlanetCaptureChanged;
        EntityManager.EntityInitialized += OnPlanetCaptureChanged;
        EntityManager.EntityDeleted += OnPlanetCaptureChanged;
        next.Steps = CapturePlanet(next).GetEnumerator();
    }

    private IEnumerable<EntityUid> PlanetGraph(EntityUid map)
    {
        var stack = new Stack<EntityUid>(); stack.Push(map);
        while (stack.TryPop(out var uid))
        {
            if (TerminatingOrDeleted(uid)) throw new InvalidOperationException("Planet graph changed during persistence.");
            if (HasComp<AudioComponent>(uid)) continue;
            if (HasComp<ActorComponent>(uid) || HasComp<ShuttleComponent>(uid) ||
                TryComp<MindContainerComponent>(uid, out var mind) && mind.HasMind ||
                HasComp<Content.Server._NF.Bank.BankCharacterComponent>(uid))
                throw new InvalidOperationException($"Occupied planet cannot be unloaded: {uid}.");
            yield return uid;
            var children = Transform(uid).ChildEnumerator;
            while (children.MoveNext(out var child)) stack.Push(child);
        }
    }

    private IEnumerable<bool> CapturePlanet(PlanetCapture work)
    {
        var graph = work.Graph;
        var purchaseGrids = new List<EntityUid>();
        var purchaseSlots = new Dictionary<EntityUid, int>();
        var resume = new Dictionary<EntityUid, List<Vector2i>>();
        var stamps = new Dictionary<EntityUid, (GameTick Tick, int Children)>();
        var writerTypes = new HashSet<Type>();
        foreach (var uid in PlanetGraph(work.Map))
        {
            graph.Add(uid); stamps.Add(uid, (MetaData(uid).EntityLastModifiedTick, Transform(uid).ChildCount));
            foreach (var component in AllComps(uid)) writerTypes.Add(component.GetType());
            yield return true;
        }
        var serialization = _planetDependencies.Resolve<ISerializationManager>();
        var prepare = work.Preparation = ((SerializationManager)serialization).PrepareWritersAsync(writerTypes);
        ObservePlanetTask(prepare);
        while (!prepare.IsCompleted) yield return true;
        prepare.GetAwaiter().GetResult();
        var mission = Comp<SalvageExpeditionComponent>(work.Map);
        var state = new PlanetMission(mission.MissionParams with { }, mission.Completed, mission.ObjectivesTotal,
            mission.ObjectivesCompleted, mission.RewardAmount, mission.DispatchedFromOutpost, mission.MissionDuration,
            _salvage.IsSettledSectorSurface(work.Map), PlanetSong.Capture(mission.SelectedSong));
        HashSet<EntityUid> roots = [work.Map];
        RaiseLocalEvent(new BeforeSerializationEvent(roots, [Transform(work.Map).MapID], FileCategory.Map));
        var serializer = new EntitySerializer(_planetDependencies, new SerializationOptions
        {
            Category = FileCategory.Map, MissingEntityBehaviour = MissingEntityBehaviour.Ignore,
            RejectExternalReferences = true, EntityExceptionBehaviour = EntityExceptionBehaviour.Rethrow,
        });
        serializer.OnIsSerializeable += (Entity<MetaDataComponent> entity, ref bool allowed) => allowed &= graph.Contains(entity.Owner);
        foreach (var uid in graph) { serializer.ReserveYamlIds([uid]); yield return true; }
        var inspected = 0;
        foreach (var uid in graph)
        {
            if (++inspected % 16 == 0) yield return true;
            var biomes = EntityManager.System<Content.Server.Parallax.BiomeSystem>();
            if (!biomes.CanPersistRuntimeBiome(uid))
                throw new InvalidOperationException("Planet biome streaming is still active.");
            // Some NPC actions own a disposable helper outside the map hierarchy.
            // Keep the action (including its cooldown) and recreate just the helper.
            // References to other maps must still fail closed.
            if (TryComp<ActionGunComponent>(uid, out var action) && action.Gun is { } helper &&
                TryComp<TransformComponent>(helper, out var transform) && transform.MapUid == null &&
                !transform.ParentUid.IsValid())
            {
                foreach (var _ in serializer.PrepareComponentSteps(uid, "ActionGun",
                             context => SaveAction(context, action)))
                    yield return true;
            }
            if (TryComp<VendingMachinePurchaseComponent>(uid, out var purchase) &&
                purchase.PurchaseGrid.IsValid() && !graph.Contains(purchase.PurchaseGrid))
            {
                purchaseSlots.Add(uid, purchaseGrids.Count);
                purchaseGrids.Add(purchase.PurchaseGrid);
                foreach (var _ in serializer.PrepareComponentSteps(uid, "VendingMachinePurchase",
                             context => ForeignPurchase(context, purchase)))
                    yield return true;
            }
            if (HasComp<MapGridComponent>(uid))
                foreach (var _ in serializer.PrepareGridComponentSteps(uid)) yield return true;
            if (TryComp<DamageableComponent>(uid, out var damaged) && damaged.Damage.DamageDict.Values.Any(value => value != 0))
                foreach (var _ in serializer.PrepareComponentSteps(uid, "Damageable",
                             context => RuntimeSnapshotDamage.Prepare(damaged, serialization, context))) yield return true;
            if (HasComp<Content.Shared.Parallax.Biomes.BiomeComponent>(uid))
            {
                var chunks = biomes.CaptureResumingChunks(uid);
                if (chunks.Count != 0) resume.Add(uid, chunks);
                foreach (var _ in serializer.PrepareComponentSteps(uid, "Biome", context => biomes.PrepareRuntimeBiome(uid, graph, context))) yield return true;
            }
        }
        IEnumerable<MappingDataNode?> SaveAction(EntitySerializer context, ActionGunComponent action)
        {
            yield return serialization.WriteValueAs<MappingDataNode>(typeof(ActionGunComponent),
                ActionGunSystem.SnapshotWithoutRuntimeEntity(action), alwaysWrite: true, context: context);
        }
        IEnumerable<MappingDataNode?> ForeignPurchase(EntitySerializer context, VendingMachinePurchaseComponent source)
        {
            var saved = new VendingMachinePurchaseComponent
            {
                OriginalPurchasePrice = source.OriginalPurchasePrice,
                PurchaseGrid = EntityUid.Invalid,
            };
            yield return serialization.WriteValueAs<MappingDataNode>(typeof(VendingMachinePurchaseComponent), saved, alwaysWrite: true, context: context);
        }
        // The departed captain and music stream are not part of the surface. Never
        // temporarily mutate a live component across a yielded serialization step.
        foreach (var _ in serializer.PrepareComponentSteps(work.Map, "SalvageExpedition", context => Header(context))) yield return true;
        IEnumerable<MappingDataNode?> Header(EntitySerializer context)
        {
            // ResolvedSoundSpecifier is a network-only type, not a YAML data definition.
            // Keep the exact selected collection/index (or path) in the state manifest;
            // do not resolve a new random song or alter the paused live component.
            var header = new SalvageExpeditionComponent
            {
                Stage = mission.Stage,
                DungeonLocation = mission.DungeonLocation,
                EndTime = mission.EndTime,
                Station = EntityUid.Invalid,
                Stream = null,
                Sound = mission.Sound,
                SelectedSong = null!,
                Difficulty = mission.Difficulty,
                Rewards = [.. mission.Rewards],
                SnapshotPurchaseGrids = purchaseSlots.Count == 0 ? null : purchaseSlots,
                SnapshotResumingChunks = resume.Count == 0 ? null : resume,
            };
            yield return serialization.WriteValueAs<MappingDataNode>(typeof(SalvageExpeditionComponent), header, alwaysWrite: true, context: context);
        }
        var links = EntityManager.System<DeviceLinkSystem>();
        foreach (var uid in graph)
        {
            if (TryComp<ExpeditionLootOriginComponent>(uid, out var lootOrigin) &&
                lootOrigin.Expedition.IsValid() && !graph.Contains(lootOrigin.Expedition) &&
                (!TryComp<ExpeditionRareDropComponent>(uid, out var rareDrop) || rareDrop.Processed))
            {
                // Imported loot retains its difficulty and tier. A foreign map
                // is outside this save; only a pending rare roll needs its budget.
                foreach (var _ in serializer.PrepareComponentSteps(uid, "ExpeditionLootOrigin",
                             context => ForeignLootOrigin(context, lootOrigin)))
                    yield return true;
            }
            links.SerializeInternalLinks(graph, () =>
            {
                if (MetaData(uid).EntityPrototype is { MapSavable: false }) serializer.SerializeRuntimeEntity(uid, graph);
                else serializer.SerializeEntity(uid);
            }, [uid]);
            yield return true;
        }
        IEnumerable<MappingDataNode?> ForeignLootOrigin(EntitySerializer context, ExpeditionLootOriginComponent origin)
        {
            var snapshotOrigin = new ExpeditionLootOriginComponent
            {
                Expedition = EntityUid.Invalid,
                Difficulty = origin.Difficulty,
                MaximumTier = origin.MaximumTier,
                FaunaSource = origin.FaunaSource,
            };
            yield return serialization.WriteValueAs<MappingDataNode>(typeof(ExpeditionLootOriginComponent),
                snapshotOrigin, alwaysWrite: true, context: context);
        }
        if (serializer.ErroringEntities.Count != 0 || serializer.EntityData.Count != graph.Count)
            throw new InvalidDataException("Planet snapshot is incomplete; original map retained.");
        var metadata = serializer.WriteMetadata(); var tilemap = serializer.WriteTileMap();
        var maps = serializer.WriteIds(serializer.Maps); var grids = serializer.WriteIds(serializer.Grids);
        var orphans = serializer.WriteIds(serializer.Orphans); var nullspace = serializer.WriteIds(serializer.Nullspace);
        var directory = Path.Combine(_resources.UserData.RootDir ?? throw new InvalidOperationException("Planet storage unavailable."),
            "sector-planets", _run.ToString("N"), _planetEpoch.ToString());
        var file = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".yml");
        var origin = _landingOrigins[work.Map];
        var visits = _visits.GetValueOrDefault(work.Map)?.ToArray() ?? [];
        var proof = _workProof.Where(p => p.Map == work.Map).Select(p => p.Trip).ToArray();
        var finished = _finishedPlanets.Contains(work.Map);
        var cycle = _voyages.WorldSnapshot.Cycle;
        var count = graph.Count;
        // Only owned data nodes reach the worker. No ECS/prototype calls there.
        var write = work.Write = Task.Run(() =>
        {
            var data = new MappingDataNode
            {
                { "meta", metadata }, { "maps", maps }, { "grids", grids }, { "orphans", orphans },
                { "nullspace", nullspace }, { "tilemap", tilemap }, { "entities", serializer.WriteEntitySection() },
            };
            Directory.CreateDirectory(directory);
            var temporary = file + ".tmp";
            try
            {
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    using (var writer = new StreamWriter(stream, leaveOpen: true))
                    { new YamlStream { new YamlDocument(data.ToYaml()) }.Save(new YamlMappingFix(new Emitter(writer)), false); writer.Flush(); }
                    stream.Flush(flushToDisk: true);
                }
                using var check = File.OpenRead(temporary);
                var hash = Convert.ToHexString(SHA256.HashData(check)); check.Close();
                File.Move(temporary, file);
                RuntimeSnapshotFiles.VerifyAndBackUp(file, hash);
                // A small state manifest accompanies the native map document. It
                // contains mission/reward state and no duplicate YAML string.
                File.WriteAllText(file + ".json.tmp", JsonSerializer.Serialize(new
                {
                    Cycle = cycle, work.Key.Sector, work.Key.Planet, Hash = hash,
                    Count = count, Origin = origin, Mission = state, Visits = visits, WorkProof = proof, Finished = finished,
                }, new JsonSerializerOptions { IncludeFields = true }));
                File.Move(file + ".json.tmp", file + ".json");
                return new SleepingPlanet(file, hash, count, origin, state, visits, proof, finished, work.Map, purchaseGrids.ToArray());
            }
            catch
            {
                RuntimeSnapshotFiles.Delete(file);
                throw;
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        });
        ObservePlanetTask(write);
        while (!write.IsCompleted) yield return true;
        var snapshot = write.GetAwaiter().GetResult();
        foreach (var (uid, stamp) in stamps)
        {
            if (TerminatingOrDeleted(uid) || MetaData(uid).EntityLastModifiedTick != stamp.Tick || Transform(uid).ChildCount != stamp.Children)
                throw new InvalidOperationException("Planet changed after snapshot; original retained.");
            yield return true;
        }
        if (work.Changed || !PlanetCanSleep(work.Map) || _planetLaunching.Contains(work.Key)) throw new OperationCanceledException("Planet became active or changed.");
        // A disconnected player's last body or an externally linked ship may have
        // no local actor/mind marker. Never detach a surface that cannot retire.
        if (EntityManager.System<StagedMapDeletionSystem>().IsRetirementProtected(work.Map))
            throw new InvalidOperationException("Protected planet cannot be unloaded.");
        work.Result = snapshot;
    }

    private void UpdatePlanetPersistence()
    {
        var started = Stopwatch.GetTimestamp();
        for (var i = 0; i < 16 && _planetGarbage.TryPeek(out var garbage); i++)
        {
            if (!garbage.MoveNext()) { garbage.Dispose(); _planetGarbage.Dequeue(); continue; }
            var uid = garbage.Current;
            if (HasComp<SalvageExpeditionComponent>(uid)) _unloadingPlanets.Add(uid);
            EntityManager.System<StagedMapDeletionSystem>().Queue(uid);
            if (Stopwatch.GetElapsedTime(started) >= PlanetWorkBudget) return;
        }
        _unloadingPlanets.RemoveWhere(uid => !Exists(uid));
        if (_planetRestore is { } restore) { UpdatePlanetRestore(restore); return; }
        if (_planetCapture is not { } work) return;
        try
        {
            if (work.Changed || !PlanetCanSleep(work.Map) || _planetLaunching.Contains(work.Key)) throw new OperationCanceledException("Planet became active or changed.");
            // Cheap bookkeeping can advance several hundred times within the same
            // half-millisecond budget. Never spin on a pending disk write.
            if (work.Preparation is { IsCompleted: false } || work.Write is { IsCompleted: false }) return;
            for (var i = 0; i < 256; i++)
            {
                if (!work.Steps!.MoveNext())
                {
                    var snapshot = work.Result ?? throw new InvalidDataException("Planet capture produced no snapshot.");
                    _sleepingPlanets.Add(work.Key, snapshot);
                    _unloadingPlanets.Add(work.Map);
                    ForgetRetainedPlanet(work.Map);
                    EntityManager.System<StagedMapDeletionSystem>().Queue(work.Map);
                    FinishPlanetCapture(keepSnapshot: true);
                    Log.Info($"Sector planet unloaded: sector={work.Key.Sector}, planet={work.Key.Planet}, entities={snapshot.Count}, sha256={snapshot.Hash}.");
                    return;
                }
                if (work.Preparation is { IsCompleted: false } || work.Write is { IsCompleted: false } ||
                    Stopwatch.GetElapsedTime(started) >= PlanetWorkBudget) return;
            }
        }
        catch (Exception error)
        {
            FinishPlanetCapture();
            _planetIdleSince[work.Map] = _timing.RealTime + TimeSpan.FromMinutes(5);
            Log.Warning($"Planet unload deferred; original retained: {work.Key}: {error.Message}");
        }
    }

    private async Task RestoreSleepingPlanet((string Sector, int Planet) key)
    {
        if (!_sleepingPlanets.TryGetValue(key, out var snapshot)) return;
        if (_planetRestore != null) throw new InvalidOperationException("Загружается другая планета. Повторите посадку через несколько секунд");
        // A landing cannot restore the snapshot until its old surface is gone.
        // Use the same guarded priority lane as a ship waiting for a space chunk.
        EntityManager.System<StagedMapDeletionSystem>().Prioritize(snapshot.RetiringMap);
        var work = _planetRestore = new PlanetRestore(key, snapshot);
        await work.Completion.Task;
    }

    private void UpdatePlanetRestore(PlanetRestore work)
    {
        try
        {
            // Staged removal must finish before the same state can be restored.
            if (Exists(work.Snapshot.RetiringMap)) return;
            work.Load ??= _loader.BeginIncrementalMapLoad(() =>
                RuntimeSnapshotFiles.Open(work.Snapshot.File, work.Snapshot.Hash));
            if (work.Load.IsReading) return;
            var started = Stopwatch.GetTimestamp();
            for (var i = 0; i < 256; i++)
            {
                if (work.Equipment != null)
                {
                    if (!work.Equipment.MoveNext())
                    {
                        var map = work.Load.Map!.Value.Owner;
                        _planetMaps[work.Key] = map; _retainedPlanets.Add(map); _createdPlanets.Add(work.Key);
                        _landingOrigins[map] = work.Snapshot.Origin; _visits[map] = work.Snapshot.Visits.ToList();
                        if (work.Snapshot.Finished) _finishedPlanets.Add(map);
                        foreach (var trip in work.Snapshot.WorkProof) _workProof.Add((map, trip));
                        _sleepingPlanets.Remove(work.Key);
                        work.Equipment.Dispose(); work.Load.Dispose(); _planetRestore = null;
                        DeletePlanetSnapshotLater(work.Snapshot);
                        work.Completion.TrySetResult(map); return;
                    }
                }
                else if (!work.Load.MoveNext())
                {
                    if (work.Load.Map is not { } map || work.Load.Entities.Count != work.Snapshot.Count)
                        throw new InvalidDataException("Planet restore is incomplete; snapshot retained.");
                    work.Equipment = RestorePlanetState(work, map.Owner).GetEnumerator();
                }
                if (work.Load.IsReading || Stopwatch.GetElapsedTime(started) >= PlanetWorkBudget) return;
            }
        }
        catch (Exception error)
        {
            work.Equipment?.Dispose(); work.Load?.Dispose();
            QueueFailedPlanetRestore(work);
            _planetRestore = null; work.Completion.TrySetException(error);
            Log.Error($"Saved planet restore failed; durable snapshot retained: {work.Key}: {error}");
        }
    }

    private IEnumerable<bool> RestorePlanetState(PlanetRestore work, EntityUid map)
    {
        var mission = Comp<SalvageExpeditionComponent>(map); var state = work.Snapshot.Mission;
        mission.MissionParams = state.Parameters with { }; mission.Completed = state.Completed;
        mission.ObjectivesTotal = state.ObjectivesTotal; mission.ObjectivesCompleted = state.ObjectivesCompleted;
        mission.RewardAmount = state.RewardAmount; mission.DispatchedFromOutpost = state.DispatchedFromOutpost;
        mission.MissionDuration = state.Duration; mission.Station = EntityUid.Invalid; mission.Stream = null;
        mission.SelectedSong = state.Song?.Restore()!;
        mission.ReturnLocations.Clear(); mission.DispatchConsole = null; mission.DispatchDisk = null; mission.DispatchExpiresAt = null;
        if (mission.SnapshotPurchaseGrids is { } slots)
        {
            foreach (var (uid, slot) in slots)
            {
                var grid = work.Snapshot.PurchaseGrids[slot];
                var purchase = Comp<VendingMachinePurchaseComponent>(uid);
                purchase.PurchaseGrid = !TerminatingOrDeleted(grid) && HasComp<MapGridComponent>(grid)
                    ? grid : EntityUid.Invalid;
                Dirty(uid, purchase);
                yield return true;
            }
            mission.SnapshotPurchaseGrids = null;
        }
        if (mission.SnapshotResumingChunks is { } resume)
        {
            var biomes = EntityManager.System<Content.Server.Parallax.BiomeSystem>();
            foreach (var (uid, chunks) in resume)
            {
                biomes.RestoreResumingChunks(uid, chunks);
                yield return true;
            }
            mission.SnapshotResumingChunks = null;
        }
        _salvage.RestoreSettledSectorSurface(map, state.Settled);
        var network = EntityManager.System<DeviceNetworkSystem>();
        foreach (var uid in work.Load!.Entities)
        {
            if (TerminatingOrDeleted(uid)) throw new InvalidDataException("Restored planet entity disappeared before publication.");
            if (TryComp<ActionGunComponent>(uid, out var action) && Exists(action.ActionEntity))
                EntityManager.System<ActionGunSystem>().EnsureRuntimeEntity(action);
            if (TryComp<DeviceNetworkComponent>(uid, out var device)) network.RestoreDeviceConnection(uid, device);
            foreach (var _ in EntityManager.System<Content.Server.Parallax.BiomeSystem>().RestoreRuntimeBiomeTracking(uid)) yield return true;
            yield return true;
        }
        Dirty(map, mission);
    }

    private static void ObservePlanetTask(Task task) => _ = task.ContinueWith(t => { _ = t.Exception; },
        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);

    private void OnPlanetCaptureChanged(Entity<MetaDataComponent> entity)
    {
        if (_planetCapture is not { } work) return;
        if (work.Graph.Contains(entity.Owner) || TryComp<TransformComponent>(entity, out var transform) && transform.MapUid == work.Map)
            work.Changed = true;
    }

    private void FinishPlanetCapture(bool keepSnapshot = false)
    {
        EntityManager.EntityDirtied -= OnPlanetCaptureChanged;
        EntityManager.EntityInitialized -= OnPlanetCaptureChanged;
        EntityManager.EntityDeleted -= OnPlanetCaptureChanged;
        var work = _planetCapture;
        work?.Steps?.Dispose(); _planetCapture = null;
        if (!keepSnapshot && work?.Write is { } write)
            ObservePlanetTask(write.ContinueWith(task =>
            {
                if (task.Status == TaskStatus.RanToCompletion) DeletePlanetSnapshot(task.GetAwaiter().GetResult());
            }, TaskScheduler.Default));
    }

    private static void DeletePlanetSnapshot(SleepingPlanet snapshot) => RuntimeSnapshotFiles.Delete(snapshot.File);

    private static void DeletePlanetSnapshotLater(SleepingPlanet snapshot) => ObservePlanetTask(Task.Run(() => DeletePlanetSnapshot(snapshot)));

    private void QueueFailedPlanetRestore(PlanetRestore work)
    {
        if (work.Load == null) return;
        foreach (var map in work.Load.AllocatedMaps) _unloadingPlanets.Add(map.Owner);
        _planetGarbage.Enqueue(work.Load.Entities.GetEnumerator());
    }

    private void StopPlanetPersistence()
    {
        _planetEpoch++;
        FinishPlanetCapture();
        if (_planetRestore is { } work)
        {
            work.Equipment?.Dispose(); work.Load?.Dispose();
            QueueFailedPlanetRestore(work);
            work.Completion.TrySetCanceled(); _planetRestore = null;
        }
        foreach (var snapshot in _sleepingPlanets.Values) DeletePlanetSnapshotLater(snapshot);
        _sleepingPlanets.Clear(); _planetIdleSince.Clear();
    }

    public override void Shutdown()
    {
        StopPlanetPersistence();
        foreach (var garbage in _planetGarbage) garbage.Dispose();
        _planetGarbage.Clear();
        base.Shutdown();
    }
}
