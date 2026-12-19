using System.Linq;
using Content.Shared.Clothing.Components;
using Content.Shared.Clothing.EntitySystems;
using Content.Shared.Inventory;
using Content.Shared.Hands.EntitySystems;
using Content.Shared.Preferences;
using Content.Shared.Preferences.Loadouts;
using Content.Shared.Station;
using Content.Shared.Storage;
using Content.Shared.Storage.EntitySystems;
using Robust.Shared.GameStates;
using Robust.Shared.Player;
using Robust.Shared.Prototypes;
using Robust.Shared.Serialization;

namespace Content.Shared._DeepLagoon.Loadouts;

[RegisterComponent, NetworkedComponent]
public sealed partial class PersonalLoadoutVisualsComponent : Component;

[Serializable, NetSerializable]
public enum PersonalLoadoutVisuals : byte { Color, Heirloom }

/// <summary>Apply the same outfit on the preview dummy and the actual character.</summary>
public sealed partial class PersonalLoadoutEquipSystem : EntitySystem
{
    [Dependency] private IPrototypeManager _prototypes = default!;
    [Dependency] private InventorySystem _inventory = default!;
    [Dependency] private PersonalLoadoutSystem _loadouts = default!;
    [Dependency] private SharedAppearanceSystem _appearance = default!;
    [Dependency] private MetaDataSystem _metadata = default!;
    [Dependency] private ToggleableClothingSystem _toggleable = default!;
    [Dependency] private SharedHandsSystem _hands = default!;
    [Dependency] private SharedStorageSystem _storage = default!;

    public void Customize(EntityUid item, PersonalLoadoutCustomization? data)
    {
        if (data?.Name != null) _metadata.SetEntityName(item, data.Name);
        if (data?.Description != null) _metadata.SetEntityDescription(item, data.Description);
        if (data?.Color != null && Color.TryFromHex(data.Color, out var color))
            PaintOutfit(item, color, new HashSet<EntityUid>());
        if (data?.Heirloom == true)
        {
            EnsureComp<PersonalLoadoutVisualsComponent>(item);
            EnsureComp<AppearanceComponent>(item);
            _appearance.SetData(item, PersonalLoadoutVisuals.Heirloom, true);
        }
    }

    private void PaintOutfit(EntityUid item, Color color, HashSet<EntityUid> painted)
    {
        if (!painted.Add(item))
            return;

        EnsureComp<PersonalLoadoutVisualsComponent>(item);
        EnsureComp<AppearanceComponent>(item);
        _appearance.SetData(item, PersonalLoadoutVisuals.Color, color);

        // Attached helmets, hoods and MOD parts are separate entities, even when deployed.
        // Follow the clothing links rather than containers, which may hold unrelated items.
        if (TryComp<ToggleableClothingComponent>(item, out var toggleable) &&
            _toggleable.GetAttachedClothingsList(item, toggleable) is { } parts)
        {
            foreach (var part in parts)
                PaintOutfit(part, color, painted);
        }
    }

    public List<EntityUid> Apply(EntityUid character, HumanoidCharacterProfile profile, string job, ICommonSession? session,
        bool preview = false, List<StartingGearStorageItem>? deferredStorage = null,
        bool handsApplied = false, StartingContainerContents? startingContainers = null)
    {
        var failed = new List<EntityUid>();
        if (!_inventory.TryGetSlots(character, out var slots))
            return failed;
        var unequipped = _loadouts.UnequippedSlots(profile, job);
        foreach (var (prototype, data) in UsableSelections(profile, job, session))
        {
            if (handsApplied && prototype.PersonalInhand)
                continue;
            for (var i = 0; i < prototype.PersonalItems.Count; i++)
            {
                var itemPrototype = prototype.PersonalItems[i];
                if (deferredStorage != null && IsBackpackItem(prototype, i))
                {
                    deferredStorage.Add(GetBackpackItem(prototype, i, data));
                    continue;
                }
                var targetSlot = data?.Slot ?? _loadouts.PersonalSlot(profile, prototype);
                var targetSlots = slots.Where(slot => targetSlot == null || slot.Name == targetSlot).ToArray();
                // A mandatory personal choice may be restored by validation.
                // Do not spawn it into another slot or drop it as a failed item.
                if (!prototype.PersonalInhand && _prototypes.Index(itemPrototype).TryGetComponent<ClothingComponent>(out var clothing) &&
                    targetSlots.Any(slot => unequipped.Contains(slot.Name) && (clothing.Slots & slot.SlotFlags) != 0))
                    continue;
                var item = Spawn(itemPrototype, Transform(character).Coordinates);
                if (!preview && prototype.PersonalPrivate && session != null)
                {
                    var issued = new PrivateLoadoutIssuedEvent(character, session.UserId, prototype.ID);
                    RaiseLocalEvent(item, ref issued);
                }
                Customize(item, data);
                if (prototype.PersonalInhand && startingContainers != null && HasComp<StorageComponent>(item))
                {
                    var key = GetPersonalHandItem(prototype, i, data).Key!;
                    EntityManager.System<SharedStationSpawningSystem>().RegisterStartingContainer(key, item, startingContainers);
                }
                var equipped = prototype.PersonalInhand && _hands.TryPickupAnyHand(character, item, checkActionBlocker: false);
                if (!prototype.PersonalInhand && HasComp<ClothingComponent>(item))
                {
                    foreach (var slot in targetSlots)
                    {
                        if (unequipped.Contains(slot.Name)) continue;
                        // Never substitute clothes into pockets or suit storage.
                        if ((slot.SlotFlags & (SlotFlags.POCKET | SlotFlags.SUITSTORAGE)) != 0)
                            continue;
                        if (!_inventory.CanEquip(character, item, slot.Name, out _))
                            continue;
                        if (_inventory.TryGetSlotEntity(character, slot.Name, out var previous))
                        {
                            if (!prototype.PersonalExclusive && data?.Slot == null)
                                continue;
                            // Preview mannequins live in nullspace. Their replaced gear has no world grid to attach to.
                            if (!_inventory.TryUnequip(character, slot.Name, silent: true, force: true, reparent: !preview))
                                continue;
                        }
                        equipped = _inventory.TryEquip(character, item, slot.Name, silent: true, force: true);
                        if (equipped)
                        {
                            if (previous is { } replaced)
                                RetireReplacedItem(replaced, item, failed, preview);
                            break;
                        }
                        if (previous is { } original)
                            _inventory.TryEquip(character, original, slot.Name, silent: true, force: true);
                    }
                }
                if (!equipped)
                {
                    if (preview)
                        Del(item);
                    else
                        failed.Add(item);
                }
            }
        }
        return failed;
    }

    public IEnumerable<(LoadoutPrototype Prototype, PersonalLoadoutCustomization? Data)> UsableSelections(
        HumanoidCharacterProfile profile, string job, ICommonSession? session)
    {
        if (!profile.Loadouts.TryGetValue(PersonalLoadoutSystem.Role, out var saved))
            yield break;
        var role = saved.Clone();
        role.EnsureValid(profile, session, IoCManager.Instance!);
        var remaining = _loadouts.GetPoints(session);
        foreach (var selected in role.SelectedLoadouts.OrderBy(x => x.Key.Id).SelectMany(x => x.Value))
        {
            if (!_prototypes.TryIndex(selected.Prototype, out var prototype) || prototype.PersonalItems.Count == 0 ||
                !_loadouts.CanUse(prototype, profile, job, session, out _))
                continue;
            var cost = Math.Max(0, prototype.PersonalCost);
            if (remaining < cost)
                continue;
            remaining -= cost;
            yield return (prototype, _loadouts.Sanitize(prototype, selected.Customization));
        }
    }

    public bool IsBackpackItem(LoadoutPrototype loadout, int index) =>
        !loadout.PersonalInhand && !_prototypes.Index(loadout.PersonalItems[index]).TryGetComponent<ClothingComponent>(out _);

    public static StartingGearStorageItem GetBackpackItem(LoadoutPrototype loadout, int index, PersonalLoadoutCustomization? customization = null) =>
        new("back", loadout.PersonalItems[index], customization, $"personal/{loadout.ID}/{index}/{loadout.PersonalItems[index].Id}");

    public static StartingGearHandItem GetPersonalHandItem(LoadoutPrototype loadout, int index, PersonalLoadoutCustomization? customization = null) =>
        StartingGearHandItem.Create("personal/" + loadout.ID, index, loadout.PersonalItems[index], customization);

    private void RetireReplacedItem(EntityUid previous, EntityUid replacement, List<EntityUid> overflow, bool preview)
    {
        if (!preview && TryComp<StorageComponent>(previous, out var oldStorage))
        {
            if (TryComp<StorageComponent>(replacement, out var newStorage))
            {
                foreach (var item in oldStorage.Container.ContainedEntities.ToArray())
                    _storage.Insert(replacement, item, out _, storageComp: newStorage, playSound: false);
            }

            // The old bag remains available when some of its contents do not fit.
            if (oldStorage.Container.ContainedEntities.Count > 0)
            {
                overflow.Add(previous);
                return;
            }
        }

        Del(previous);
    }
}
