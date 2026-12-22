using System.Linq;
using Content.Shared._DeepLagoon.Loadouts;
using Content.Shared.Hands.Components;
using Content.Shared.Hands.EntitySystems;
using Content.Shared.Inventory;
using Content.Shared.Item;
using Content.Shared.NameIdentifier;
using Content.Shared.Preferences.Loadouts;
using Content.Shared.Roles;
using Content.Shared.Storage;
using Content.Shared.Storage.EntitySystems;
using Robust.Shared.Collections;
using Robust.Shared.Prototypes;
using Robust.Shared.Random;
using Robust.Shared.Utility;

namespace Content.Shared.Station;

public abstract partial class SharedStationSpawningSystem : EntitySystem
{
    [Dependency] protected IPrototypeManager PrototypeManager = default!;
    [Dependency] private IRobustRandom _random = default!;
    [Dependency] protected InventorySystem InventorySystem = default!;
    [Dependency] private SharedHandsSystem _handsSystem = default!;
    [Dependency] private MetaDataSystem _metadata = default!;
    [Dependency] private SharedStorageSystem _storage = default!;
    [Dependency] private SharedTransformSystem _xformSystem = default!;

    private EntityQuery<HandsComponent> _handsQuery;
    private EntityQuery<StorageComponent> _storageQuery;
    private EntityQuery<TransformComponent> _xformQuery;

    public override void Initialize()
    {
        base.Initialize();
        _handsQuery = GetEntityQuery<HandsComponent>();
        _storageQuery = GetEntityQuery<StorageComponent>();
        _xformQuery = GetEntityQuery<TransformComponent>();
    }

    /// <summary>
    ///     Equips the data from a `RoleLoadout` onto an entity.
    /// </summary>
    /// <remarks>
    ///     Frontier: must run on the server, requires bank access.
    ///     Frontier: currently not charging the player for this.
    /// </remarks>
    public void EquipRoleLoadout(EntityUid entity, RoleLoadout loadout, RoleLoadoutPrototype roleProto)
    {
        // Order loadout selections by the order they appear on the prototype.
        foreach (var group in loadout.SelectedLoadouts.OrderBy(x => roleProto.Groups.FindIndex(e => e == x.Key)))
        {
            List<ProtoId<LoadoutPrototype>> equippedItems = new(); //Frontier - track purchased items (list: few items)
            foreach (var items in group.Value)
            {
                if (!PrototypeManager.TryIndex(items.Prototype, out var loadoutProto))
                {
                    Log.Error($"Unable to find loadout prototype for {items.Prototype}");
                    continue;
                }

                EquipStartingGear(entity, loadoutProto, raiseEvent: false, customization: items.Customization, unequippedSlots: loadout.UnequippedSlots);
                equippedItems.Add(loadoutProto.ID); // Frontier
            }

            // If a character cannot afford their current job loadout, ensure they have fallback items for mandatory categories.
            if (PrototypeManager.TryIndex(group.Key, out var groupPrototype) &&
                equippedItems.Count < groupPrototype.MinLimit)
            {
                foreach (var fallback in groupPrototype.Fallbacks)
                {
                    // Do not duplicate items in loadout
                    if (equippedItems.Contains(fallback))
                    {
                        continue;
                    }

                    if (!PrototypeManager.TryIndex(fallback, out var loadoutProto))
                    {
                        Log.Error($"Unable to find loadout prototype for fallback {fallback}");
                        continue;
                    }

                    EquipStartingGear(entity, loadoutProto, raiseEvent: false, unequippedSlots: loadout.UnequippedSlots);
                    equippedItems.Add(fallback);
                    // Minimum number of items equipped, no need to load more prototypes.
                    if (equippedItems.Count >= groupPrototype.MinLimit)
                        break;
                }
            }
            // End Frontier
        }

        EquipRoleName(entity, loadout, roleProto);
    }

    /// <summary>
    /// Applies the role's name as applicable to the entity.
    /// </summary>
    public void EquipRoleName(EntityUid entity, RoleLoadout loadout, RoleLoadoutPrototype roleProto)
    {
        string? name = null;

        if (roleProto.CanCustomizeName)
        {
            name = loadout.EntityName;
        }

        if (string.IsNullOrEmpty(name) && PrototypeManager.TryIndex(roleProto.NameDataset, out var nameData))
        {
            name = Loc.GetString(_random.Pick(nameData.Values));
        }

        // Frontier: apply name modifiers
        if (TryComp<NameIdentifierComponent>(entity, out var nameIdentifier))
        {
            // Append our name identifier (why have a pseudonym for a role that has a complete name identifier group?)
            name = $"{name} {nameIdentifier.FullIdentifier}";
        }
        // End Frontier

        if (!string.IsNullOrEmpty(name))
        {
            _metadata.SetEntityName(entity, name);
        }
    }

    public void EquipStartingGear(EntityUid entity, LoadoutPrototype loadout, bool raiseEvent = true, PersonalLoadoutCustomization? customization = null, IReadOnlySet<string>? unequippedSlots = null, List<StartingGearStorageItem>? deferredStorage = null, List<StartingGearHandItem>? deferredInhand = null)
    {
        EquipStartingGear(entity, loadout.StartingGear, raiseEvent, customization, unequippedSlots, deferredStorage, deferredInhand);
        EquipStartingGear(entity, (IEquipmentLoadout) loadout, raiseEvent, customization, unequippedSlots, deferredStorage, deferredInhand);

        // Mono - loadout comps
        EntityManager.AddComponents(entity, loadout.Components);
    }

    /// <summary>
    /// <see cref="EquipStartingGear(Robust.Shared.GameObjects.EntityUid,System.Nullable{Robust.Shared.Prototypes.ProtoId{Content.Shared.Roles.StartingGearPrototype}},bool)"/>
    /// </summary>
    public void EquipStartingGear(EntityUid entity, ProtoId<StartingGearPrototype>? startingGear, bool raiseEvent = true, PersonalLoadoutCustomization? customization = null, IReadOnlySet<string>? unequippedSlots = null, List<StartingGearStorageItem>? deferredStorage = null, List<StartingGearHandItem>? deferredInhand = null)
    {
        PrototypeManager.TryIndex(startingGear, out var gearProto);
        EquipStartingGear(entity, gearProto, raiseEvent, customization, unequippedSlots, deferredStorage, deferredInhand);
    }

    /// <summary>
    /// <see cref="EquipStartingGear(Robust.Shared.GameObjects.EntityUid,System.Nullable{Robust.Shared.Prototypes.ProtoId{Content.Shared.Roles.StartingGearPrototype}},bool)"/>
    /// </summary>
    public void EquipStartingGear(EntityUid entity, StartingGearPrototype? startingGear, bool raiseEvent = true, PersonalLoadoutCustomization? customization = null, IReadOnlySet<string>? unequippedSlots = null, List<StartingGearStorageItem>? deferredStorage = null, List<StartingGearHandItem>? deferredInhand = null)
    {
        EquipStartingGear(entity, (IEquipmentLoadout?) startingGear, raiseEvent, customization, unequippedSlots, deferredStorage, deferredInhand);
    }

    /// <summary>
    /// Equips starting gear onto the given entity.
    /// </summary>
    /// <param name="entity">Entity to load out.</param>
    /// <param name="startingGear">Starting gear to use.</param>
    /// <param name="raiseEvent">Should we raise the event for equipped. Set to false if you will call this manually</param>
    public void EquipStartingGear(EntityUid entity, IEquipmentLoadout? startingGear, bool raiseEvent = true, PersonalLoadoutCustomization? customization = null, IReadOnlySet<string>? unequippedSlots = null, List<StartingGearStorageItem>? deferredStorage = null, List<StartingGearHandItem>? deferredInhand = null)
    {
        if (startingGear == null)
            return;

        var xform = _xformQuery.GetComponent(entity);

        if (InventorySystem.TryGetSlots(entity, out var slotDefinitions))
        {
            foreach (var slot in slotDefinitions)
            {
                if (unequippedSlots?.Contains(slot.Name) == true)
                    continue;
                var equipmentStr = startingGear.GetGear(slot.Name);
                if (!string.IsNullOrEmpty(equipmentStr))
                {
                    var equipmentEntity = Spawn(equipmentStr, xform.Coordinates);
                    EntityManager.System<PersonalLoadoutEquipSystem>().Customize(equipmentEntity, customization);
                    InventorySystem.TryEquip(entity, equipmentEntity, slot.Name, silent: true, force: true);
                }
            }
        }

        if (deferredInhand != null)
        {
            deferredInhand.AddRange(GetStartingGearHandItems(startingGear, customization));
        }
        else if (_handsQuery.TryComp(entity, out var handsComponent))
        {
            var inhand = startingGear.Inhand;
            var coords = xform.Coordinates;
            foreach (var prototype in inhand)
            {
                var inhandEntity = Spawn(prototype, coords);
                EntityManager.System<PersonalLoadoutEquipSystem>().Customize(inhandEntity, customization);

                if (_handsSystem.TryGetEmptyHand(entity, out var emptyHand, handsComponent))
                {
                    _handsSystem.TryPickup(entity, inhandEntity, emptyHand, checkActionBlocker: false, handsComp: handsComponent);
                }
            }
        }

        foreach (var item in GetStartingGearStorageItems(startingGear, customization))
        {
            if (deferredStorage != null)
                deferredStorage.Add(item);
            else
                GiveStartingGearStorageItem(entity, item, fallback: false);
        }

        if (raiseEvent)
        {
            var ev = new StartingGearEquippedEvent(entity);
            RaiseLocalEvent(entity, ref ev);
        }
    }

    protected void FinishStartingGearHands(EntityUid entity, List<StartingGearHandItem> items,
        IReadOnlyDictionary<string, string>? assignments, StartingContainerContents? containers = null)
    {
        var equipment = EntityManager.System<PersonalLoadoutEquipSystem>();
        var available = _handsSystem.EnumerateHands(entity).Where(hand => hand.IsEmpty).Select(hand => hand.Name);
        foreach (var (item, hand) in StartingGearHandItem.Plan(items, assignments, available))
        {
            var spawned = Spawn(item.Prototype, _xformSystem.GetMapCoordinates(entity));
            equipment.Customize(spawned, item.Customization);
            if (containers != null && item.Key != null)
                RegisterStartingContainer(item.Key, spawned, containers);
            // An explicitly assigned item is never picked up by the other hand.
            if (hand != null)
                _handsSystem.TryPickup(entity, spawned, hand, checkActionBlocker: false, animate: false);
        }
    }

    public static IEnumerable<StartingGearHandItem> GetStartingGearHandItems(
        IEquipmentLoadout gear, PersonalLoadoutCustomization? customization = null)
    {
        var source = gear switch
        {
            LoadoutPrototype loadout => "loadout/" + loadout.ID,
            StartingGearPrototype startingGear => "gear/" + startingGear.ID,
            _ => null,
        };
        for (var i = 0; i < gear.Inhand.Count; i++)
            yield return StartingGearHandItem.Create(source, i, gear.Inhand[i], customization);
    }

    protected void GiveStartingGearStorageItem(EntityUid entity, StartingGearStorageItem item, bool fallback)
    {
        InventorySystem.TryGetSlotEntity(entity, item.Slot, out var slot);
        var hasStorage = _storageQuery.TryComp(slot, out var storage);
        if (!hasStorage && !fallback)
            return;

        var spawned = Spawn(item.Prototype, _xformSystem.GetMapCoordinates(entity));
        EntityManager.System<PersonalLoadoutEquipSystem>().Customize(spawned, item.Customization);
        if (hasStorage && _storage.Insert(slot!.Value, spawned, out _, storageComp: storage, playSound: false))
            return;

        if (fallback)
            _handsSystem.TryPickupAnyHand(entity, spawned, checkActionBlocker: false);
    }
}

public readonly record struct StartingGearHandItem(EntProtoId Prototype, PersonalLoadoutCustomization? Customization, string? Key)
{
    public static StartingGearHandItem Create(string? source, int index, EntProtoId item, PersonalLoadoutCustomization? custom) =>
        new(item, custom, source == null ? null : $"{source}/hand/{index}/{item.Id}");

    public static IEnumerable<(StartingGearHandItem Item, string? Hand)> Plan(
        IEnumerable<StartingGearHandItem> items, IReadOnlyDictionary<string, string>? assignments, IEnumerable<string> hands)
    {
        var free = hands.ToList();
        var automatic = new List<StartingGearHandItem>();
        foreach (var item in items)
        {
            if (item.Key == null || assignments == null || !assignments.TryGetValue(item.Key, out var hand))
                automatic.Add(item);
            else if (!string.IsNullOrEmpty(hand))
                yield return (item, free.Remove(hand) ? hand : null);
        }

        foreach (var item in automatic)
        {
            var hand = free.FirstOrDefault();
            if (hand != null)
                free.RemoveAt(0);
            yield return (item, hand);
        }
    }
}

public readonly record struct StartingGearStorageItem(string Slot, EntProtoId Prototype, PersonalLoadoutCustomization? Customization, string? Key = null)
{
    // Only the server marks paid or free selections from the assigned job for installation.
    public bool InstallOnSpawn { get; init; }
}
