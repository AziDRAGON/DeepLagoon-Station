using System.IO;
using System.Linq;
using Content.Shared._Mono.ShipRepair.Components;
using Content.Shared.Construction.Components;
using Content.Shared.Research.Components;
using Robust.Shared.Configuration;
using Robust.Shared.Prototypes;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Content.Server._DeepLagoon.Persistence;

/// <summary>Removes faction R&D equipment from snapshots restored across a round boundary.</summary>
public sealed partial class FactionServerTransferSystem : EntitySystem
{
    [Dependency] private IConfigurationManager _config = default!;
    [Dependency] private IPrototypeManager _prototypes = default!;

    private bool IsFactionServer(EntProtoId prototype) =>
        prototype.Id == "BaseRdServerFaction" ||
        _prototypes.EnumerateParents<EntityPrototype>(prototype).Any(parent => parent.ID == "BaseRdServerFaction");

    private bool IsRestricted(EntityUid uid) =>
        HasComp<ResearchServerComponent>(uid) && Prototype(uid) is { } prototype && IsFactionServer(prototype.ID) ||
        TryComp<FlatpackComponent>(uid, out var pack) && pack.Entity is { } packed && IsFactionServer(packed);

    private bool IsRestrictedPrototype(EntProtoId id)
    {
        return _prototypes.TryIndex(id, out var prototype) &&
            (prototype.HasComp<ResearchServerComponent>(EntityManager.ComponentFactory) && IsFactionServer(id) ||
             prototype.TryComp<FlatpackComponent>(out var pack, EntityManager.ComponentFactory) &&
             pack.Entity is { } packed && IsFactionServer(packed));
    }

    // The market checks unloaded offers before opening. Only the detached prototype IDs
    // are used on the database worker.
    internal Func<string, bool> CaptureSnapshotCheck()
    {
        var factory = EntityManager.ComponentFactory;
        var prototypes = _prototypes.EnumeratePrototypes<EntityPrototype>().ToArray();
        var servers = prototypes.Where(p => p.HasComp<ResearchServerComponent>(factory) && IsFactionServer(p.ID))
            .Select(p => p.ID).ToHashSet(StringComparer.Ordinal);
        var packs = prototypes.Where(p => p.TryComp<FlatpackComponent>(out var pack, factory) &&
                pack.Entity is { } packed && servers.Contains(packed.Id))
            .Select(p => p.ID).ToHashSet(StringComparer.Ordinal);
        var ids = servers.Concat(packs).ToArray();
        return snapshot =>
        {
            if (!ids.Any(id => snapshot.Contains(id, StringComparison.Ordinal)))
                return false;

            var yaml = new YamlStream();
            try
            {
                yaml.Load(new StringReader(snapshot));
            }
            catch (YamlException)
            {
                // Close this potentially affected listing, keeping its payload in the return delivery.
                return true;
            }
            if (yaml.Documents.Count != 1 || yaml.Documents[0].RootNode is not YamlMappingNode root ||
                !root.Children.TryGetValue("entities", out var node) || node is not YamlSequenceNode groups)
                return true;

            foreach (var group in groups.Children.OfType<YamlMappingNode>())
            {
                var id = group.Children.TryGetValue("proto", out var proto) ? proto.ToString() : "";
                if (servers.Contains(id))
                    return true;

                var factionPack = packs.Contains(id);
                if (!group.Children.TryGetValue("entities", out var entries) || entries is not YamlSequenceNode entities)
                    return true;
                foreach (var entity in entities.Children.OfType<YamlMappingNode>())
                {
                    if (entity.Children.TryGetValue("components", out var components) && components is YamlSequenceNode sequence)
                    {
                        var pack = sequence.Children.OfType<YamlMappingNode>().FirstOrDefault(component =>
                            component.Children.TryGetValue("type", out var type) && type.ToString() == "Flatpack");
                        if (pack != null && pack.Children.TryGetValue("entity", out var target))
                        {
                            if (servers.Contains(target.ToString()))
                                return true;
                            continue;
                        }
                    }
                    if (factionPack)
                        return true;
                }
            }
            return false;
        };
    }

    internal IEnumerable<bool> RemoveFromSnapshot(EntityUid root, Action<EntityUid>? beforeRemoval = null)
    {
        if (!_config.GetCVar(FactionServerTransferCVars.BlockCrossRoundTransfer))
            yield break;

        var pending = new Stack<EntityUid>();
        pending.Push(root);
        while (pending.TryPop(out var uid))
        {
            if (TerminatingOrDeleted(uid))
                continue;

            if (IsRestricted(uid))
            {
                beforeRemoval?.Invoke(uid);
                Del(uid);
            }
            else
            {
                var children = Transform(uid).ChildEnumerator;
                while (children.MoveNext(out var child))
                {
                    pending.Push(child);
                    yield return true;
                }
            }
            yield return true;
        }

        if (!TryComp<ShipRepairDataComponent>(root, out var repair))
            yield break;

        var restricted = new HashSet<int>();
        for (var index = 0; index < repair.EntityPalette.Count; index++)
        {
            if (IsRestrictedPrototype(repair.EntityPalette[index]))
                restricted.Add(index);
            yield return true;
        }
        if (restricted.Count == 0)
            yield break;

        foreach (var chunk in repair.Chunks.Values)
        {
            var removed = new List<int>();
            foreach (var (id, spec) in chunk.Entities)
            {
                if (restricted.Contains(spec.ProtoIndex))
                    removed.Add(id);
                yield return true;
            }
            foreach (var id in removed)
                chunk.Entities.Remove(id);
        }

        repair.SnapshotVersion = Guid.NewGuid();
        Dirty(root, repair);
    }
}
