using Content.Server.Materials;
using Content.Server.Popups;
using Content.Shared.Cargo.Components;
using Content.Shared.IdentityManagement;
using Content.Shared.Materials;
using Content.Shared.Materials.OreSilo;
using Content.Shared.Timing;
using Content.Shared.Cargo.Systems;
using Robust.Shared.Audio.Systems;

namespace Content.Server.Cargo.Systems;

public sealed partial class PriceGunSystem : SharedPriceGunSystem
{
    [Dependency] private UseDelaySystem _useDelay = default!;
    [Dependency] private MaterialStorageSystem _materials = default!;
    [Dependency] private PricingSystem _pricingSystem = default!;
    [Dependency] private PopupSystem _popupSystem = default!;
    [Dependency] private CargoSystem _bountySystem = default!;
    [Dependency] private SharedAudioSystem _audio = default!;

    protected override bool GetPriceOrBounty(Entity<PriceGunComponent> entity, EntityUid target, EntityUid user)
    {
        if (!TryComp(entity.Owner, out UseDelayComponent? useDelay) || _useDelay.IsDelayed((entity.Owner, useDelay)))
            return false;
        // Check if we're scanning a bounty crate
        if (_bountySystem.IsBountyComplete(target, out _))
        {
            _popupSystem.PopupEntity(Loc.GetString("price-gun-bounty-complete"), user, user);
        }
        else // Otherwise appraise the price
        {
            var price = _pricingSystem.GetPrice(target);
            var message = Loc.GetString("price-gun-pricing-result",
                ("object", Identity.Entity(target, EntityManager)),
                ("price", $"{price:F2}"));

            if (HasComp<OreSiloComponent>(target) && TryComp<MaterialStorageComponent>(target, out var storage) &&
                !HasComp<Content.Server.Salvage.ExpeditionSalvageComponent>(target))
            {
                var value = _materials.AddLocalMaterialValue(storage, 0);
                var key = _pricingSystem.GetCraftedUnitLimit(target) == null
                    ? "dl-price-gun-silo-contents"
                    : "dl-price-gun-silo-contents-limited";
                message += "\n" + Loc.GetString(key, ("value", $"{value:F2}"));
            }

            _popupSystem.PopupEntity(message, user, user);
        }

        _audio.PlayPvs(entity.Comp.AppraisalSound, entity.Owner);
        _useDelay.TryResetDelay((entity.Owner, useDelay));
        return true;
    }
}
