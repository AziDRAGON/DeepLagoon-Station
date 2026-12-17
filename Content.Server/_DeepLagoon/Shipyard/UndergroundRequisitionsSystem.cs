using Content.Server.Store.Systems;
using Content.Shared.Store.Components;
using Content.Shared.Tag;
using System.Linq;

namespace Content.Server._DeepLagoon.Shipyard;

[RegisterComponent]
public sealed partial class UndergroundRequisitionsComponent : Component { }

/// <summary>Fills in missing listings on Underground vendors saved after map initialization.</summary>
public sealed partial class UndergroundRequisitionsSystem : EntitySystem
{
    [Dependency] private StoreSystem _store = default!;
    [Dependency] private TagSystem _tags = default!;

    public override void Initialize()
        => SubscribeLocalEvent<UndergroundRequisitionsComponent, ComponentStartup>(OnStartup);

    private void OnStartup(EntityUid uid, UndergroundRequisitionsComponent marker, ComponentStartup args)
    {
        // Loaded mapInit entities receive neither a new MapInitEvent nor the late-component startup path.
        // Add only the missing products. Preserve balances, discounts and purchases of other stock.
        if (!_tags.HasTag(uid, "UndergroundVoucherVendor") || !TryComp<StoreComponent>(uid, out var comp)) return;
        foreach (var listing in new[]
        {
            "UplinkUndergroundShipVoucher", "UplinkUndergroundShipVoucherHydra",
            "UplinkUndergroundShipVoucherInfiltrator", "UplinkUndergroundShipVoucherKleshorHunter",
            "UplinkUndergroundPinpointerDetector",
        })
            if (!comp.FullListingsCatalog.Any(item => item.ID == listing)) _store.TryAddListing(comp, listing);
    }
}
