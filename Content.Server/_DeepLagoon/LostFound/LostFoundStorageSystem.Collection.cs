using Stopwatch = System.Diagnostics.Stopwatch;
using System.IO;
using System.Threading.Tasks;
using Content.Server._DeepLagoon.Performance;
using Content.Server._DeepLagoon.Reconstruction;
using Content.Shared.Damage;
using Content.Shared.Power.Components;
using Content.Shared.Stacks;
using Robust.Shared.EntitySerialization;
using Robust.Shared.EntitySerialization.Systems;
using Robust.Shared.Map;
using Robust.Shared.Network;
using Robust.Shared.Serialization;
using Robust.Shared.Timing;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Content.Server._DeepLagoon.LostFound;

public sealed partial class LostFoundStorageSystem
{
    internal readonly record struct ShuttleSource(EntityUid Grid, NetUserId Owner);

    // One writer, one private probe, no lock on the live item. The bot keeps the
    // candidate in its pile until either a player takes it or the record commits.
    private sealed class Collection(EntityUid terminal, EntityUid item, EntityUid? mind, string area,
        EntityCoordinates location, GameTick revision, Func<bool> eligible, Action<bool>? finished, ShuttleSource? shuttle)
    {
        public readonly EntityUid Terminal = terminal;
        public readonly EntityUid Item = item;
        public readonly EntityUid? Mind = mind;
        public readonly string Area = area;
        public readonly EntityCoordinates Location = location;
        public readonly GameTick Revision = revision;
        public readonly Func<bool> Eligible = eligible;
        public readonly Action<bool>? Finished = finished;
        public readonly ShuttleSource? Shuttle = shuttle;
        public readonly Dictionary<EntityUid, Stamp> Stamps = new();
        public Snapshot? Data;
        public MapLoaderSystem.IncrementalEntityLoad? Load;
        public EntityUid? Stage;
        public IEnumerator<bool> Steps = default!;
        public bool Cleaning;
        public bool Cancelled;
    }

    private readonly record struct Stamp(EntityUid Parent, GameTick Tick, int Children,
        int? Stack, float? Charge, double? Damage);

    private Collection? _collection;
    internal bool IsCollecting => _collection != null;
    internal EntityUid? ProbeMap => _collection?.Load?.Root != null ? _collection.Stage : null;

    internal void BeginShuttleCollection(EntityUid grid, EntityUid item, NetUserId owner, Func<bool> eligible)
    {
        if (_busy || IsCollecting || owner.UserId == Guid.Empty || !_terminal.TryGetOperationalTerminal(out var terminal)) return;
        var area = Loc.GetString("dl-lost-found-shuttle-source", ("ship", Name(grid)));
        BeginCollection(terminal, item, null, area, eligible, null, new ShuttleSource(grid, owner));
    }

    internal void BeginCollection(EntityUid terminal, EntityUid item, EntityUid? mind, string area,
        Func<bool> eligible, Action<bool>? finished, ShuttleSource? shuttle = null)
    {
        if (_busy || IsCollecting || TerminatingOrDeleted(item)) return;
        var work = new Collection(terminal, item, mind, area, Transform(item).Coordinates,
            MetaData(item).EntityLastModifiedTick, eligible, finished, shuttle);
        work.Steps = PrepareCollection(work).GetEnumerator();
        _collection = work;
    }

    private Stamp Revision(EntityUid uid)
    {
        var x = Transform(uid);
        return new Stamp(x.ParentUid, MetaData(uid).EntityLastModifiedTick, x.ChildCount,
            CompOrNull<StackComponent>(uid)?.Count, CompOrNull<BatteryComponent>(uid)?.CurrentCharge,
            CompOrNull<DamageableComponent>(uid)?.TotalDamage.Double());
    }

    private bool StillEligible(Collection work) =>
        !TerminatingOrDeleted(work.Item) && !EntityManager.IsQueuedForDeletion(work.Item) &&
        _terminal.IsOperational(work.Terminal) && work.Eligible() &&
        Transform(work.Item).Coordinates.Equals(work.Location) &&
        MetaData(work.Item).EntityLastModifiedTick == work.Revision;

    // false yields the rest of the tick, in particular while waiting for a worker.
    private IEnumerable<bool> PrepareCollection(Collection work)
    {
        if (!CanCapture(work.Terminal, work.Item, out var graph, work.Shuttle?.Grid))
        {
            work.Cancelled = true;
            yield break;
        }
        foreach (var uid in graph)
            work.Stamps.Add(uid, Revision(uid));
        yield return false;

        foreach (var step in CaptureSteps(work.Item, graph, data => work.Data = data))
            yield return step;

        // Only a detached YAML document crosses threads. No live ECS data, store
        // references, or serializers are ever accessed from this worker.
        var data = work.Data!;
        var document = data.Document;
        var emit = Task.Run(() =>
        {
            using var writer = new StringWriter();
            new YamlStream(new YamlDocument(document.ToYaml())).Save(new YamlMappingFix(new Emitter(writer)), false);
            return writer.ToString();
        });
        _ = emit.ContinueWith(task => { _ = task.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
        while (!emit.IsCompleted) yield return false;
        var yaml = emit.GetAwaiter().GetResult();

        var stage = _maps.CreateMap(out var mapId, runMapInit: false);
        work.Stage = stage;
        _maps.SetPaused(mapId, true);
        EnsureComp<ItemStagingComponent>(stage);
        yield return true;
        var load = work.Load = _loader.BeginIncrementalEntityLoad(mapId, () => new StringReader(yaml),
            new DeserializationOptions { LogInvalidEntities = false, StoreYamlUids = true },
            maximumEntities: graph.Count);
        while (load.MoveNext())
            yield return load.Phase != GridLoadPhase.Read;
        if (load.Root is not { } root || Transform(root).ParentUid != stage)
            throw new InvalidOperationException("Lost property probe left its stage");
        foreach (var step in RestoreParts(data, root, load.Entities))
            yield return step;
        // Never retire the live item in the same tick as probe startup.
        yield return false;
    }

    private IEnumerable<bool> DiscardProbe(Collection work)
    {
        // CleanupSteps also owns partially allocated orphans outside the stage.
        if (work.Load != null)
            foreach (var step in work.Load.CleanupSteps()) yield return step;
        if (work.Stage is { } stage && !TerminatingOrDeleted(stage))
            Del(stage);
        work.Stage = null;
    }

    private void StartDiscard(Collection work)
    {
        work.Steps.Dispose();
        work.Cleaning = true;
        work.Steps = DiscardProbe(work).GetEnumerator();
    }

    private void ResetCollection()
    {
        if (_collection is not { } work) return;
        _collection = null;
        work.Steps.Dispose();
        // Round teardown cannot leave a partial loader to resume next round.
        foreach (var _ in DiscardProbe(work)) { }
    }

    private bool PublishCollection(Collection work)
    {
        if (work.Cancelled || work.Data == null || !StillEligible(work) ||
            !CanCapture(work.Terminal, work.Item, out var graph, work.Shuttle?.Grid) || graph.Count != work.Stamps.Count)
            return false;
        foreach (var uid in graph)
            if (!work.Stamps.TryGetValue(uid, out var stamp) || stamp != Revision(uid)) return false;

        // No yield between the final whole-graph check, retirement and publication.
        return StillEligible(work) && Commit(work.Item, work.Mind, work.Area, work.Data, work.Shuttle?.Owner);
    }

    private void UpdateCollection()
    {
        if (_busy || _collection is not { } work) return;
        var adaptive = EntityManager.System<AdaptiveLoadSystem>();
        using var slice = adaptive.BackgroundWork.Acquire(AdaptiveWorkKind.LostFound, .001 * adaptive.BackgroundFactor);
        // Observe an intervening pickup, outage or bot departure even on denied ticks.
        if (!work.Cancelled && !StillEligible(work)) work.Cancelled = true;
        if (!slice.Granted) return;

        Advance(_clock.RealTime);
        _busy = true;
        var success = false;
        try
        {
            if (work.Cancelled && !work.Cleaning) StartDiscard(work);
            var steps = 0;
            do
            {
                if (!work.Steps.MoveNext())
                {
                    if (!work.Cleaning)
                    {
                        StartDiscard(work);
                        continue;
                    }
                    work.Steps.Dispose();
                    success = PublishCollection(work);
                    _collection = null;
                    break;
                }
                if (!work.Steps.Current) break;
            } while (++steps < 32 && Stopwatch.GetTimestamp() < slice.Deadline);
        }
        catch (Exception ex)
        {
            work.Cancelled = true;
            Log.Warning($"Lost property probe rejected {work.Item}: {ex.Message}");
            if (!work.Cleaning)
                StartDiscard(work);
            else
                ResetCollection();
        }
        finally
        {
            _busy = false;
        }
        if (_collection == null) work.Finished?.Invoke(success);
    }
}
