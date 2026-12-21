using Robust.Shared.Localization;
using Robust.Shared.Prototypes;
using Robust.Shared.Serialization;

namespace Content.Shared.VendingMachines
{
    [Serializable, NetSerializable, Prototype]
    public sealed partial class VendingMachineInventoryPrototype : IPrototype
    {
        [ViewVariables]
        [IdDataField]
        public string ID { get; private set; } = default!;

        [DataField("startingInventory")]
        public Dictionary<EntProtoId, uint> StartingInventory { get; private set; } = new();

        [DataField("emaggedInventory")]
        public Dictionary<EntProtoId, uint>? EmaggedInventory { get; private set; }

        [DataField("contrabandInventory")]
        public Dictionary<EntProtoId, uint>? ContrabandInventory { get; private set; }

        // The client loads the catalogue layout from its local prototype data.
        [field: NonSerialized]
        [DataField]
        public List<VendingMachineInventoryCategory> Categories { get; private set; } = [];

        /// <summary>Returns the display order for an entry, with uncategorized entries at the end.</summary>
        public int CategoryIndex(VendingMachineInventoryEntry entry)
        {
            for (var i = 0; i < Categories.Count; i++)
            {
                var category = Categories[i];
                if (entry.Type == InventoryType.Regular ? category.Items.Contains(entry.ID) : category.Restricted)
                    return i;
            }

            return int.MaxValue;
        }
    }

    [DataDefinition]
    public sealed partial class VendingMachineInventoryCategory
    {
        [DataField(required: true)]
        public LocId Name { get; private set; }

        [DataField]
        public HashSet<EntProtoId> Items { get; private set; } = [];

        /// <summary>Groups the currently visible wire and emag inventories.</summary>
        [DataField]
        public bool Restricted { get; private set; }
    }
}
