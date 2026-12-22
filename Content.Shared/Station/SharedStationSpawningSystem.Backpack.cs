using System.Linq;
using Content.Shared._DeepLagoon.Loadouts;
using Content.Shared._DeepLagoon.Modsuits;
using Content.Shared.Item;
using Content.Shared.Preferences;
using Content.Shared.Preferences.Loadouts;
using Content.Shared.Roles;
using Content.Shared.Storage;
using Robust.Shared.Containers;
using Robust.Shared.Prototypes;

namespace Content.Shared.Station;

public abstract partial class SharedStationSpawningSystem
{
    [Dependency] private SharedContainerSystem _containers = default!;

    public const string DefaultSurvivalKit = "default/survival-kit";

    public static bool IsStartingSurvivalKit(StartingGearStorageItem item) => item.Slot == "back" && item.Prototype.Id is
        "BoxSurvivalMonoOxygenExtended" or "BoxSurvivalMonoNitrogenExtended" or "BoxSurvivalMonoVaporExtended";

    public static bool SurvivalKitRemoved(HumanoidCharacterProfile profile) =>
        profile.Loadouts.TryGetValue(PersonalLoadoutSystem.Role, out var personal) &&
        personal.BackpackLayout.GetValueOrDefault(DefaultSurvivalKit).Removed;

    public static bool IsBackpackLoadout(LoadoutPrototype item, IPrototypeManager prototypes)
    {
        prototypes.TryIndex(item.StartingGear, out var gear);
        return item.Components.Count == 0 && ContainsOnlyBackpackGear(item) &&
            (gear == null || ContainsOnlyBackpackGear(gear)) &&
            (item.Storage.Count > 0 || gear?.Storage.Count > 0);
    }

    private static bool ContainsOnlyBackpackGear(IEquipmentLoadout gear) =>
        gear.Equipment.Count == 0 && gear.Inhand.Count == 0 && gear.Storage.Keys.All(slot => slot == "back");

    public static IEnumerable<StartingGearStorageItem> GetStartingGearStorageItems(
        IEquipmentLoadout gear,
        PersonalLoadoutCustomization? customization = null)
    {
        var source = gear switch
        {
            LoadoutPrototype loadout => "loadout/" + loadout.ID,
            StartingGearPrototype startingGear => "gear/" + startingGear.ID,
            _ => null,
        };
        foreach (var (slot, items) in gear.Storage)
        {
            if (items == null)
                continue;
            for (var i = 0; i < items.Count; i++)
                yield return new StartingGearStorageItem(slot, items[i], customization,
                    slot == "back" && source != null ? $"{source}/{i}/{items[i].Id}" : null);
        }
    }

    /// <summary>Find the storage available through the equipped backpack or MODsuit.</summary>
    public Entity<StorageComponent>? GetBackpackStorage(EntityUid entity, bool preview = false)
    {
        if (!InventorySystem.TryGetSlotEntity(entity, "back", out var back))
            return null;
        if (TryComp<StorageComponent>(back, out var storage))
            return (back.Value, storage);

        if (_containers.TryGetContainer(back.Value, ModSuitContainers.Modules, out var modules))
        {
            foreach (var module in modules.ContainedEntities)
                if (TryComp<StorageComponent>(module, out var internalStorage) && internalStorage.OpenOnActivate)
                    return (module, internalStorage);
        }

        if (!preview || !TryComp<ModStartingModulesComponent>(back, out var starting))
            return null;
        foreach (var module in starting.Modules)
        {
            if (!PrototypeManager.Index(module).TryGetComponent<StorageComponent>(out var internalStorage) ||
                !internalStorage.OpenOnActivate)
                continue;
            var previewModule = Spawn(module, Transform(back.Value).Coordinates);
            var container = _containers.EnsureContainer<Container>(back.Value, ModSuitContainers.Modules);
            if (_containers.Insert(previewModule, container))
                return (previewModule, Comp<StorageComponent>(previewModule));
            Del(previewModule);
        }

        return null;
    }

    /// <summary>Returns true only when the item itself was consumed and no longer needs packing.</summary>
    protected virtual bool TryUseStartingItem(EntityUid entity, EntityUid item) => false;

    public void FinishStartingGearStorage(
        EntityUid entity,
        List<StartingGearStorageItem> items,
        IReadOnlyDictionary<string, BackpackItemPlacement>? layout,
        StartingContainerContents? contents = null,
        bool preview = false,
        HumanoidCharacterProfile? profile = null)
    {
        contents ??= new StartingContainerContents();
        var trackContents = preview || layout?.Count > 0;
        if (GetBackpackStorage(entity, preview) is { } backpack)
        {
            if (trackContents)
                RegisterStartingContainer("", backpack.Owner, contents, preview);
            else
                contents.Containers[""] = backpack.Owner;
        }
        if (profile != null && contents.Containers.ContainsKey(""))
            EnsureSurvivalKit(items, profile);
        var skipKit = profile != null && (SurvivalKitRemoved(profile) || !contents.Containers.ContainsKey(""));
        var equipment = EntityManager.System<PersonalLoadoutEquipSystem>();
        var automatic = new List<EntityUid>();
        List<(string Key, EntityUid Item, BackpackItemPlacement Placement, ItemStorageLocation? Original)>? edits = null;
        foreach (var item in items)
        {
            if (item.Slot != "back")
            {
                if (!preview)
                    GiveStartingGearStorageItem(entity, item, fallback: true);
                continue;
            }

            BackpackItemPlacement? requested = item.Key != null && layout != null && layout.TryGetValue(item.Key, out var placement)
                ? placement : null;
            if (requested?.Removed == true || skipKit && IsStartingSurvivalKit(item))
                continue;

            var spawned = Spawn(item.Prototype, _xformSystem.GetMapCoordinates(entity));
            equipment.Customize(spawned, item.Customization);
            // Adding a choice through the backpack grid also records coordinates. Use them on failure.
            if (!preview && item.InstallOnSpawn && TryUseStartingItem(entity, spawned))
                continue;

            if (trackContents && item.Key != null)
            {
                contents.Items.TryAdd(item.Key, (spawned, null));
                RegisterStartingContainer(item.Key, spawned, contents, preview);
            }
            if (requested is { } position)
                (edits ??= new()).Add((item.Key!, spawned, position, null));
            else
                automatic.Add(spawned);
        }

        // Lift all edited box contents before restoring positions so that moving
        // one piece into another piece's old cells also works at round start.
        if (layout?.Count > 0)
        {
            foreach (var (key, item) in contents.Items)
            {
                if (item.Origin == null || !layout.TryGetValue(key, out var edited) ||
                    !contents.Containers.TryGetValue(item.Origin, out var source) || !TryComp<StorageComponent>(source, out var box))
                    continue;

                ItemStorageLocation? original = !edited.Removed && box.StoredItems.TryGetValue(item.Entity, out var slot)
                    ? slot : null;
                if (!_containers.Remove(item.Entity, box.Container, force: true, destination: Transform(entity).Coordinates))
                    continue;

                // The preview catalog reuses this list after packing. Keep the exact
                // child key before deleting its preview entity, including for saved removals.
                if (preview && edited.Removed && MetaData(item.Entity).EntityPrototype is { } prototype)
                    items.Add(new StartingGearStorageItem("back", prototype.ID, null, key));
                (edits ??= new()).Add((key, item.Entity, edited, original));
            }
        }

        if (edits != null)
        {
            // Parents are registered first. A move within a box keeps the item
            // attached to that box when the player removes it.
            foreach (var entry in edits)
            {
                if (entry.Placement.Removed ||
                    entry.Placement.Container is { } parent && contents.Items[entry.Key].Origin == parent &&
                    !EntityManager.EntityExists(contents.Containers[parent]))
                    Del(entry.Item);
            }

            // Reserve all explicit positions before recovering a move whose destination
            // disappeared. Its old slot may now belong to another item.
            List<(string Key, EntityUid Item, string? Origin, ItemStorageLocation? Slot)>? displaced = null;
            foreach (var (key, item, position, original) in edits)
            {
                if (position.Removed || !EntityManager.EntityExists(item))
                    continue;

                var target = position.Container ?? "";
                if (contents.Containers.TryGetValue(target, out var uid) && TryComp<StorageComponent>(uid, out var storage))
                {
                    var location = new ItemStorageLocation(Angle.FromDegrees(position.Rotation), (position.X, position.Y));
                    if (TryPlace(uid, storage, item, location))
                        continue;

                    // Re-selecting a loadout can restore a saved position already taken
                    // by another item. Keep the normal rejection for invalid coordinates.
                    if (!WithinGrid(storage, item, location))
                    {
                        Overflow(item, false);
                        continue;
                    }
                }
                else if (position.Container == null)
                {
                    Overflow(item, false);
                    continue;
                }

                (displaced ??= new()).Add((key, item, contents.Items[key].Origin, original));
            }

            if (displaced != null)
            {
                foreach (var (key, item, origin, slot) in displaced)
                {
                    var restored = origin != null && contents.Containers.TryGetValue(origin, out var uid) &&
                        TryComp<StorageComponent>(uid, out var storage) &&
                        (slot is { } location && TryPlace(uid, storage, item, location) ||
                            _storage.Insert(uid, item, out _, storageComp: storage, playSound: false, stackAutomatically: false));
                    if (!restored)
                        automatic.Add(item);
                    if (preview)
                        (contents.RecoveredContainers ??= new())[key] = restored ? origin : null;
                }
            }
        }

        foreach (var item in automatic)
        {
            if (!EntityManager.EntityExists(item))
                continue;
            if (contents.Containers.TryGetValue("", out var uid) && TryComp<StorageComponent>(uid, out var storage) &&
                _storage.Insert(uid, item, out _, storageComp: storage, playSound: false, stackAutomatically: !preview && layout?.Count is not > 0))
                continue;
            Overflow(item, true);
        }

        // Only reached after a failed placement. A collision can be on any
        // cell of the rotated item, even when its anchor cell is free.
        bool WithinGrid(StorageComponent storage, EntityUid item, ItemStorageLocation location)
        {
            if (!storage.Grid.Contains(location.Position) || !TryComp<ItemComponent>(item, out var component))
                return false;

            var shape = EntityManager.System<SharedItemSystem>().GetAdjustedItemShape((item, component), location);
            foreach (var box in shape)
            {
                for (var y = box.Bottom; y <= box.Top; y++)
                {
                    for (var x = box.Left; x <= box.Right; x++)
                    {
                        if (!storage.Grid.Contains(x, y))
                            return false;
                    }
                }
            }

            return true;
        }

        bool TryPlace(EntityUid uid, StorageComponent storage, EntityUid item, ItemStorageLocation location) =>
            _storage.CanInsert(uid, item, out _, storage, ignoreStacks: true, ignoreLocation: true) &&
            _storage.InsertAt((uid, storage), item, location, out _, playSound: false, stackAutomatically: false);

        void Overflow(EntityUid item, bool allowHands)
        {
            if (preview)
                _containers.Insert(item, _containers.EnsureContainer<Container>(entity, "loadout-preview-overflow"), force: true);
            else if (allowHands)
                _handsSystem.TryPickupAnyHand(entity, item, checkActionBlocker: false);
        }
    }

    private static void EnsureSurvivalKit(List<StartingGearStorageItem> items, HumanoidCharacterProfile profile)
    {
        var existing = items.FindIndex(IsStartingSurvivalKit);
        if (existing >= 0)
        {
            var selected = items[existing];
            items.RemoveAt(existing);
            items.Insert(0, selected);
            return;
        }

        var prototype = profile.Species.Id switch
        {
            "SlimePerson" or "Vox" => "BoxSurvivalMonoNitrogenExtended",
            "Feroxi" => "BoxSurvivalMonoVaporExtended",
            _ => "BoxSurvivalMonoOxygenExtended",
        };
        items.Insert(0, new StartingGearStorageItem("back", prototype, null, DefaultSurvivalKit));
    }

    public void RegisterStartingContainer(string key, EntityUid uid, StartingContainerContents contents, bool preview = false)
    {
        if (!TryComp<StorageComponent>(uid, out var storage) || !contents.Containers.TryAdd(key, uid))
            return;
        if (preview)
            _storage.FillLoadoutPreview((uid, storage));
        var occurrences = new Dictionary<string, int>();
        foreach (var item in storage.Container.ContainedEntities)
        {
            if (!TryComp<MetaDataComponent>(item, out var metadata) || metadata.EntityPrototype is not { } prototype)
                continue;
            var index = occurrences.GetValueOrDefault(prototype.ID);
            occurrences[prototype.ID] = index + 1;
            var itemKey = $"{key}/contents/{prototype.ID}/{index}";
            contents.Items.TryAdd(itemKey, (item, key));
            RegisterStartingContainer(itemKey, item, contents, preview);
        }
    }
}

public sealed class StartingContainerContents
{
    public readonly Dictionary<string, EntityUid> Containers = new();
    public readonly Dictionary<string, (EntityUid Entity, string? Origin)> Items = new();

    internal Dictionary<string, string?>? RecoveredContainers;

    public bool TryGetPlacement(string key, string? origin, IReadOnlyDictionary<string, BackpackItemPlacement> layout,
        out BackpackItemPlacement placement)
    {
        if (!layout.TryGetValue(key, out placement))
            return false;

        // Show the actual destination without rewriting the saved move.
        if (RecoveredContainers != null && RecoveredContainers.TryGetValue(key, out var target))
        {
            if (target == origin)
                return false;
            placement = placement with { Container = target };
        }

        return true;
    }
}
