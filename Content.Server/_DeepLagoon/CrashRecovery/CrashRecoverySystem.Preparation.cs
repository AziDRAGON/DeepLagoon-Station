using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Content.Server.Research.Disk;
using Content.Server.Database;
using Robust.Shared.EntitySerialization;
using Robust.Shared.EntitySerialization.Components;
using Robust.Shared.EntitySerialization.Systems;
using Robust.Shared.Map;
using Robust.Shared.Serialization;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Content.Server._DeepLagoon.CrashRecovery;

public sealed partial class CrashRecoverySystem
{
    private sealed class RestoreWork(Bundle bundle)
    {
        public readonly Bundle Bundle = bundle;
        public IEnumerator<bool> Steps = default!;
        public MapLoaderSystem.IncrementalEntityLoad? Load;
        public EntityUid? Map;
    }
    private RestoreWork? _restoreWork;
    private readonly Queue<IEnumerator<bool>> _restoreCleanup = new();

    private void PrepareRecovery()
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        for (var step = 0; step < 16; step++)
        {
            if (System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds >= 2) return;
            if (_restoreCleanup.TryPeek(out var cleanup))
            {
                _suppressDeletion = true;
                try { if (!cleanup.MoveNext()) { cleanup.Dispose(); _restoreCleanup.Dequeue(); } }
                finally { _suppressDeletion = false; }
                continue;
            }
            if (_restoreWork == null)
            {
                if (!_restore.TryDequeue(out var bundle)) return;
                _restoreWork = new(bundle);
                _restoreWork.Steps = PrepareBundle(_restoreWork).GetEnumerator();
            }
            var work = _restoreWork;
            try
            {
                if (work.Steps.MoveNext()) continue;
                work.Steps.Dispose();
                _restoreWork = null;
            }
            catch (Exception error)
            {
                Log.Error($"Recovery bundle deferred without consuming entitlement; incident={work.Bundle.Incident.Run.Identity} profile={work.Bundle.Profile}: {error}");
                work.Bundle.Failed = true;
                if (work.Bundle.Manual != null)
                    FinishManual(work.Bundle, "Подготовить ящик не удалось. Выдача не списана. Подробности в журнале сервера.", false);
                work.Steps.Dispose();
                _restoreCleanup.Enqueue(CleanupRestore(work, work.Bundle.Entities.Values.ToArray()).GetEnumerator());
                ReleaseFinishedPayload(work.Bundle);
                _restoreWork = null;
            }
        }
    }

    private IEnumerable<bool> PrepareBundle(RestoreWork work)
    {
        var bundle = work.Bundle;
        var missing = bundle.Assets.Where(asset => asset.Kind == "item" &&
            (asset.Prototype.Length == 0 && asset.Data.Length == 0 ||
             asset.Prototype.Length > 0 && !_prototypeManager.HasIndex<Robust.Shared.Prototypes.EntityPrototype>(asset.Prototype))).ToArray();
        if (missing.Length > 0)
        {
            if (bundle.Manual != null) throw new InvalidDataException($"Missing recovery prototypes: {string.Join(", ", missing.Select(a => a.Prototype))}");
            Log.Warning($"Recovery retains {missing.Length} incomplete item records for profile={bundle.Profile}; other items remain recoverable.");
            bundle.Assets = bundle.Assets.Except(missing).ToArray();
        }
        var items = bundle.Assets.Where(asset => asset.Kind == "item").ToArray();
        bundle.DefaultItems = items.Where(asset => asset.Data.Length == 0).Select(asset => asset.Identity).ToArray();
        if (bundle.DefaultItems.Length > 0)
        {
            Log.Warning($"Recovery uses default prototypes for {bundle.DefaultItems.Length} unsnapshotted items; profile={bundle.Profile}.");
            items = items.Select(asset => asset.Data.Length == 0 ? asset with { Data = CrashRecoveryOperations.DefaultItemSnapshot } : asset).ToArray();
        }
        if (items.Length > 8192) throw new InvalidDataException("Recovery bundle exceeds entity limit.");
        if (items.Length > 0)
        {
            Dictionary<Guid, Guid>? replacedControls = null;
            var existingSlots = bundle.Manual?.Existing.Values.OfType<RecoveryAsset>()
                .Where(a => a.Parent != null && a.BodyPath.Length != 0)
                .ToLookup(a => a.Parent!.Value, a => a.BodyPath[^1]);
            if (bundle.Manual is { } issue)
            {
                var specs = SuitSpecifications(items, bundle.MissingBases);
                var repair = Task.Run(() => RecoverySuitRepair.Rebuild(items, bundle.MissingBases, specs, issue.Existing));
                ObservePreparation(repair);
                while (!repair.IsCompleted) yield return true;
                (items, replacedControls) = repair.GetAwaiter().GetResult();
            }
            var document = Task.Run(() => BuildStagedDocument(items));
            ObservePreparation(document);
            while (!document.IsCompleted) yield return true;
            var staging = _maps.CreateMap(out var mapId, runMapInit: false);
            work.Map = staging;
            _maps.SetPaused(staging, true);
            var yaml = document.GetAwaiter().GetResult();
            var load = _loader.BeginIncrementalEntityLoad(mapId, () => new StringReader(yaml),
                new DeserializationOptions { StoreYamlUids = true, LogInvalidEntities = false }, maximumEntities: items.Length + 1);
            work.Load = load;
            var prototypes = items.Select(asset => asset.Prototype).Where(proto => proto.Length > 0).ToHashSet();
            while (!load.Completed)
            {
                _recoveryReadPrototypes = prototypes;
                try { load.MoveNext(); }
                finally { _recoveryReadPrototypes = null; }
                yield return true;
            }
            foreach (var uid in load.Entities)
            {
                if (TryComp<YamlUidComponent>(uid, out var saved) && saved.Uid > 0 && saved.Uid <= items.Length)
                {
                    var asset = items[saved.Uid - 1];
                    EnsureComp<RecoveryIdentityComponent>(uid).Identity = asset.Identity;
                    bundle.Entities.Add(asset.Identity, uid);
                }
                yield return true;
            }
            if (bundle.Entities.Count != items.Length)
                throw new InvalidDataException($"Recovery entity count mismatch: {bundle.Entities.Count}/{items.Length}.");
            if (load.Root is { } holder)
            {
                foreach (var step in EntityManager.System<Persistence.FactionServerTransferSystem>().RemoveFromSnapshot(holder))
                    yield return step;
                foreach (var step in EntityManager.System<Content.Server._Mono.ShipRepair.ShipRepairLineageSystem>().PurgeObsoleteSteps(holder))
                    yield return step;
            }
            foreach (var id in bundle.Entities.Where(pair => TerminatingOrDeleted(pair.Value)).Select(pair => pair.Key).ToArray())
                bundle.Entities.Remove(id);
            foreach (var (id, uid) in bundle.Entities)
            {
                if (TerminatingOrDeleted(uid)) { yield return true; continue; }
                RepairRecoveredEquipment(uid);
                if (bundle.Manual != null)
                {
                    if (replacedControls != null && replacedControls.TryGetValue(id, out var original))
                        FitReplacementControl(uid, existingSlots?[original].ToHashSet());
                    FoldRecoveredSuit(uid);
                }
                if (Transform(uid).ParentUid == load.Root)
                    _transform.SetCoordinates(uid, new EntityCoordinates(RecoveryMap(), 0, 0));
                yield return true;
            }
            load.Dispose(); work.Load = null;
            // All recovered graphs now live on the shared recovery map; only the synthetic holder remains.
            Del(staging); work.Map = null;
        }
        foreach (var research in bundle.Assets.Where(asset => asset.Kind == "research" && asset.Amount > 0))
        {
            var disk = Spawn("ResearchDisk", new EntityCoordinates(RecoveryMap(), 0, 0));
            bundle.Entities.Add(research.Identity, disk);
            Comp<ResearchDiskComponent>(disk).Points = research.Amount;
            EnsureComp<Content.Shared.Cargo.Components.StaticPriceComponent>(disk).Price = research.Amount / 5.0;
            EnsureComp<RecoveryIdentityComponent>(disk).Identity = research.Identity;
            EntityManager.System<MetaDataSystem>().SetEntityName(disk, $"Компенсация РнД — {research.Amount:N0} очков");
            EntityManager.System<MetaDataSystem>().SetEntityDescription(disk, "Очки исследований, восстановленные после аварийного завершения сервера.");
            yield return true;
        }
        bundle.Prepared = true;
        bundle.AssetIds = bundle.Assets.Select(asset => asset.Identity).ToArray();
        if (bundle.Manual != null)
        {
            foreach (var step in PackManualCrate(bundle)) yield return step;
            _deliveries.Enqueue(bundle);
            yield break;
        }
        ReleasePreparedPayload(bundle);
        foreach (var body in _bodies)
            if (TryComp<RecoveryBodyComponent>(body, out var owner) && owner.User == bundle.User && (owner.Profile == bundle.Profile || bundle.ReassignProfile))
                QueueDelivery(body, owner.User, owner.Profile);
    }

    private IEnumerable<bool> CleanupRestore(RestoreWork work, EntityUid[] allocated)
    {
        if (work.Load != null)
        {
            foreach (var step in work.Load.CleanupSteps()) yield return step;
            work.Load = null;
        }
        foreach (var uid in allocated)
        {
            if (!Deleted(uid)) Del(uid);
            yield return true;
        }
        if (work.Map is { } map && !Deleted(map)) Del(map);
    }

    private void CancelRecoveryPreparation()
    {
        if (_restoreWork is not { } work) return;
        work.Steps.Dispose();
        _restoreCleanup.Enqueue(CleanupRestore(work, work.Bundle.Entities.Values.ToArray()).GetEnumerator());
        _restoreWork = null;
    }

    /// <summary>Use the native single-root staged loader without changing the saved item identities.</summary>
    public static string BuildStagedDocument(RecoveryAsset[] items)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(BuildDocument(items)));
        var document = (YamlMappingNode) stream.Documents[0].RootNode;
        ((YamlMappingNode) document.Children["meta"]).Children["category"] = new YamlScalarNode("Entity");
        var roots = ((YamlSequenceNode) document.Children["orphans"]).Children.Select(node => node.ToString()).ToHashSet();
        var holder = (items.Length + 1).ToString(CultureInfo.InvariantCulture);
        var groups = (YamlSequenceNode) document.Children["entities"];
        foreach (YamlMappingNode group in groups.Children)
        foreach (YamlMappingNode entity in ((YamlSequenceNode) group.Children["entities"]).Children)
        {
            if (!roots.Contains(entity.Children["uid"].ToString())) continue;
            var components = entity.Children.TryGetValue("components", out var existing)
                ? (YamlSequenceNode) existing : new YamlSequenceNode();
            entity.Children["components"] = components;
            var transform = components.Children.OfType<YamlMappingNode>().FirstOrDefault(node => node.Children.TryGetValue("type", out var type) && type.ToString() == "Transform");
            if (transform == null) { transform = new() { { "type", "Transform" } }; components.Add(transform); }
            transform.Children["parent"] = new YamlScalarNode(holder);
        }
        var holderEntity = new YamlMappingNode
        {
            { "uid", holder }, { "components", new YamlSequenceNode(new YamlMappingNode { { "type", "Transform" }, { "parent", "invalid" } }) },
        };
        var generic = groups.Children.OfType<YamlMappingNode>().FirstOrDefault(group => group.Children["proto"].ToString() == "");
        if (generic != null) ((YamlSequenceNode) generic.Children["entities"]).Add(holderEntity);
        else groups.Add(new YamlMappingNode { { "proto", "" }, { "entities", new YamlSequenceNode(holderEntity) } });
        document.Children["orphans"] = new YamlSequenceNode(new YamlScalarNode(holder));
        using var output = new StringWriter();
        stream.Save(new YamlMappingFix(new Emitter(output)), false);
        return output.ToString();
    }
}
