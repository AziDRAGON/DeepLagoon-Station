using System.IO;
using System.Linq;
using Content.Server.Database;
using Content.Shared.Clothing.Components;
using Content.Shared.Containers.ItemSlots;
using Content.Server._DeepLagoon.Modsuits;
using Robust.Shared.Map;
using Content.Shared.Clothing.EntitySystems;
using Content.Shared._Goobstation.Clothing.Components;
using Content.Shared._Goobstation.Clothing.Systems;
using Robust.Shared.Prototypes;
using Robust.Shared.Serialization;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Content.Server._DeepLagoon.CrashRecovery;

public sealed partial class CrashRecoverySystem
{
    private Dictionary<string, Dictionary<string, string>> SuitSpecifications(RecoveryAsset[] items, Dictionary<Guid, string> missing)
    {
        var specs = new Dictionary<string, Dictionary<string, string>>();
        foreach (var id in items.Select(a => a.Prototype).Concat(missing.Values).Distinct())
        {
            if (id.Length == 0 || !_prototypeManager.TryIndex<EntityPrototype>(id, out var prototype) ||
                !prototype.TryComp<ToggleableClothingComponent>(out var suit, EntityManager.ComponentFactory)) continue;
            var slots = suit.ClothingPrototypes.ToDictionary(p => p.Key, p => p.Value.Id);
            if (suit.ClothingPrototype is { } single && !string.IsNullOrEmpty(suit.Slot))
                slots.TryAdd(suit.Slot, single.Id);
            if (slots.Count > 0) specs.Add(id, slots);
        }
        return specs;
    }

    private void FitReplacementControl(EntityUid uid, HashSet<string>? existingSlots)
    {
        if (!HasComp<ModControlComponent>(uid) || !TryComp<ItemSlotsComponent>(uid, out var slots)) return;
        // The replacement is map-initialized to suppress automatic module and cargo spawners.
        // Only install the original prototype's essential core and power cell.
        foreach (var key in new[] { ModControlComponent.CoreSlot, "cell_slot" })
        {
            if (existingSlots?.Contains(key) == true || !EntityManager.System<ItemSlotsSystem>().TryGetSlot(uid, key, out var slot, slots) ||
                slot.HasItem || slot.StartingItem is not { } prototype ||
                slot.ContainerSlot == null) continue;
            var part = Spawn(prototype, new EntityCoordinates(RecoveryMap(), 0, 0));
            if (_containers.Insert(part, slot.ContainerSlot)) continue;
            Del(part);
            throw new InvalidDataException("Cannot fit replacement MOD control.");
        }
    }

    private void FoldRecoveredSuit(EntityUid uid)
    {
        if (!TryComp<ToggleableClothingComponent>(uid, out var suit)) return;
        var sealing = EntityManager.System<SharedSealableClothingSystem>();
        if (TryComp<SealableClothingControlComponent>(uid, out var control))
            sealing.ResetSeal((uid, control));
        var container = _containers.GetContainer(uid, suit.ContainerId);
        foreach (var part in EntityManager.System<ToggleableClothingSystem>().GetAttachedClothingsList(uid) ?? [])
        {
            if (TryComp<SealableClothingComponent>(part, out var piece) && piece.IsSealed)
                sealing.SetPartSeal((part, piece), false);
            if (!container.Contains(part) && !_containers.Insert(part, container))
                throw new InvalidDataException("Cannot retract recovered clothing.");
        }
    }
}

/// <summary>Repair both directions before the loader assigns new entity IDs. Never copy cargo from a discarded control.</summary>
public static class RecoverySuitRepair
{
    private static YamlMappingNode Parse(RecoveryAsset asset)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(asset.Data));
        return (YamlMappingNode) stream.Documents[0].RootNode;
    }

    private static YamlMappingNode? Component(YamlMappingNode node, string type, bool create = false)
    {
        if (!node.Children.TryGetValue("components", out var value)) node.Children["components"] = value = new YamlSequenceNode();
        var components = (YamlSequenceNode) value;
        foreach (var entry in components.Children.OfType<YamlMappingNode>())
            if (entry.Children.TryGetValue("type", out var name) && name.ToString() == type) return entry;
        if (!create) return null;
        var added = new YamlMappingNode { { "type", type } };
        components.Add(added);
        return added;
    }

    private static Guid? Reverse(YamlMappingNode node) =>
        Component(node, "AttachedClothing") is { } link && link.Children.TryGetValue("attachedUid", out var id)
        && id is YamlScalarNode scalar && Guid.TryParse(scalar.Value, out var target) ? target : null;

    public static Dictionary<Guid, string> MissingBases(RecoveryAsset[] assets, Func<Guid, RecoveryAsset?> find)
    {
        var present = assets.Select(a => a.Identity).ToHashSet();
        var result = new Dictionary<Guid, string>();
        foreach (var item in assets.Where(a => a.Data.Contains("AttachedClothing", StringComparison.Ordinal)))
        {
            try
            {
                if (Reverse(Parse(item)) is not { } id || present.Contains(id) || result.ContainsKey(id)) continue;
                if (find(id) is { Location: RecoveryLocation.Destroyed or RecoveryLocation.Loose, Prototype.Length: > 0 } old)
                    result[id] = old.Prototype;
            }
            catch (YamlException) { /* Report malformed data only when this owner requests it. */ }
        }
        return result;
    }

    private static Guid? SkippedPartControl(RecoveryAsset part)
    {
        try { return Reverse(Parse(part)) ?? part.Parent; }
        catch (YamlException) { return part.Parent; }
    }

    public static (RecoveryAsset[] Items, Dictionary<Guid, Guid> ReplacedControls) Rebuild(RecoveryAsset[] items,
        Dictionary<Guid, string> missing, Dictionary<string, Dictionary<string, string>> specs,
        IReadOnlyDictionary<Guid, RecoveryAsset?>? existing = null)
    {
        existing ??= new Dictionary<Guid, RecoveryAsset?>();
        var skippedParts = existing.Values.OfType<RecoveryAsset>()
            .Where(a => a.Data.Contains("AttachedClothing", StringComparison.Ordinal)).ToLookup(SkippedPartControl);
        var assets = items.ToDictionary(a => a.Identity);
        var nodes = items.Where(a => specs.ContainsKey(a.Prototype) || a.Data.Contains("AttachedClothing", StringComparison.Ordinal))
            .ToDictionary(a => a.Identity, Parse);
        var links = new Dictionary<Guid, Guid?>();
        foreach (var (id, node) in nodes)
        {
            if (Component(node, "AttachedClothing") is not { } attached) continue;
            var control = Reverse(node);
            if ((control ?? assets[id].Parent) is { } parent && existing.ContainsKey(parent))
            {
                // The recovered part must not point at or modify a control already in the world.
                ((YamlSequenceNode) node.Children["components"]).Children.Remove(attached);
                continue;
            }
            links.Add(id, control);
        }
        var assigned = new HashSet<Guid>();
        var replaced = new Dictionary<Guid, Guid>();
        RecoveryAsset NewPart(RecoveryAsset owner, string prototype) =>
            new(Guid.NewGuid(), 1, owner.User, owner.Profile, 1, prototype, RecoveryLocation.Carried, null, [],
                "uid: 1\nmapInit: true\ncomponents: []\n");

        foreach (var (old, prototype) in missing)
        {
            var part = links.FirstOrDefault(p => p.Value == old).Key;
            if (part == Guid.Empty || assets.ContainsKey(old) || existing.ContainsKey(old)) continue;
            if (!specs.ContainsKey(prototype)) throw new InvalidDataException($"Unknown suit control: {prototype}");
            var replacement = NewPart(assets[part], prototype);
            replaced[replacement.Identity] = old;
            assets.Add(replacement.Identity, replacement);
            nodes.Add(replacement.Identity, Parse(replacement));
        }

        foreach (var suit in assets.Values.Where(a => specs.ContainsKey(a.Prototype)).ToArray())
        {
            var node = nodes[suit.Identity];
            var clothing = Component(node, "ToggleableClothing", true)!;
            var original = replaced.GetValueOrDefault(suit.Identity, suit.Identity);
            var expected = specs[suit.Prototype];
            var bySlot = new Dictionary<string, Guid>();
            var skippedSlots = new HashSet<string>();
            if (clothing.Children.TryGetValue("clothingUids", out var value) && value is YamlMappingNode oldLinks)
            {
                foreach (var (key, slot) in oldLinks.Children)
                {
                    if (key is not YamlScalarNode { Value: { } reference } ||
                        !Guid.TryParse(reference.Replace("recovery-ref:", ""), out var part) || !expected.ContainsKey(slot.ToString())) continue;
                    if (existing.ContainsKey(part)) { skippedSlots.Add(slot.ToString()); continue; }
                    if (!assets.ContainsKey(part)) continue;
                    if (links.GetValueOrDefault(part) is { } other && other != original) continue;
                    bySlot.Add(slot.ToString(), part);
                }
            }
            foreach (var (id, parent) in links)
            {
                if (parent != original && !(parent == null && assets[id].Parent == original)) continue;
                if (bySlot.ContainsValue(id)) continue;
                var match = expected.Where(p => p.Value == assets[id].Prototype && !bySlot.ContainsKey(p.Key)).ToArray();
                if (match.Length == 1) bySlot.Add(match[0].Key, id);
            }
            var forward = new YamlMappingNode();
            foreach (var (slot, prototype) in expected)
            {
                if (!bySlot.TryGetValue(slot, out var part))
                {
                    // A snapshot can retain only the reverse part-to-control link. Respect it too.
                    if (skippedSlots.Contains(slot) || skippedParts[original].Any(a => a.Prototype == prototype))
                    {
                        node.Children["mapInit"] = new YamlScalarNode("true");
                        continue;
                    }
                    var replacement = NewPart(suit, prototype);
                    part = replacement.Identity;
                    assets.Add(part, replacement);
                }
                if (!assigned.Add(part)) throw new InvalidDataException("Conflicting suit ownership.");
                if (!nodes.TryGetValue(part, out var partNode)) nodes[part] = partNode = Parse(assets[part]);
                Component(partNode, "AttachedClothing", true)!.Children["attachedUid"] =
                    new YamlScalarNode(suit.Identity.ToString("N")) { Tag = "!recovery-ref" };
                forward.Add("recovery-ref:" + part.ToString("N"), slot);
            }
            clothing.Children["clothingUids"] = forward;
            clothing.Children.Remove("actionEntity");
        }
        if (links.Keys.Any(id => !assigned.Contains(id)))
            throw new InvalidDataException("Ambiguous attached clothing. Retaining claim for review.");
        foreach (var (id, node) in nodes)
        {
            using var output = new StringWriter();
            new YamlStream(new YamlDocument(node)).Save(new YamlMappingFix(new Emitter(output)), false);
            assets[id] = assets[id] with { Data = output.ToString() };
        }
        return (assets.Values.ToArray(), replaced);
    }
}
