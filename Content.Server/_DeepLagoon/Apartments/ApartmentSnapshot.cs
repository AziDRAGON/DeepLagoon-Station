using Content.Shared._DeepLagoon.Apartments;

namespace Content.Server._DeepLagoon.Apartments;

/// <summary>The native grid save and the editor identities that accompany it. Never sent to clients.</summary>
public sealed class ApartmentSnapshot
{
    public string Grid { get; set; } = "";
    public Guid SavedRound { get; set; }
    public ApartmentDelta Layout { get; set; } = new();
    public List<ApartmentMapFurniture> MapFurniture { get; set; } = new();
    public ApartmentInventory? Inventory { get; set; }
}

/// <summary>Index only. The native grid remains the sole owner of items and their contents.</summary>
public sealed class ApartmentInventory
{
    public bool HasStored { get; set; }
    public Dictionary<string, int> Physical { get; set; } = new();
    public Dictionary<string, int> Legacy { get; set; } = new();

    public void Add(ApartmentInventory other)
    {
        HasStored |= other.HasStored;
        foreach (var (key, count) in other.Physical) Physical[key] = checked(Physical.GetValueOrDefault(key) + count);
        foreach (var (key, count) in other.Legacy) Legacy[key] = checked(Legacy.GetValueOrDefault(key) + count);
    }
}

[RegisterComponent]
public sealed partial class ApartmentFurnitureIdentityComponent : Component
{
    [DataField] public string Id = "";
    [DataField] public string Furniture = "";
    [DataField] public bool Stored;
    [DataField] public bool PlacedWithPurchase;
    [DataField] public int StoredRotation;
}

/// <summary>Contents are discarded at the round boundary, not when the apartment is unloaded.</summary>
[RegisterComponent]
public sealed partial class ApartmentTrashComponent : Component;
