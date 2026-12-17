using System.IO;
using Content.Server.Cargo.Components;
using Content.Server.Popups;
using Content.Shared.Stacks;
using Content.Shared.Tag;
using Microsoft.Data.Sqlite;
using Robust.Shared.ContentPack;
using Robust.Shared.Player;
using Robust.Shared.Prototypes;

namespace Content.Server._DeepLagoon.Economy;

public sealed class TradeMallQuotaSystem : EntitySystem
{
    [Dependency] private PopupSystem _popup = default!;
    [Dependency] private IPrototypeManager _prototypes = default!;
    [Dependency] private IResourceManager _resources = default!;
    [Dependency] private TagSystem _tags = default!;

    private const string TradeMallVendor = "VendingMachineTraderTradeMall";
    private const string TradeMallChute = "CargoChuteTradeMall";
    private static readonly ProtoId<TagPrototype> TradeCrate = "TradeCommodityCrate";
    private static readonly ProtoId<StackPrototype> Credit = "Credit";

    private TradeMallQuotaStore? _store;

    internal readonly record struct PurchaseReservation(Guid Player, int Day);

    private TradeMallQuotaStore Store => _store ??= new(_resources.UserData.RootDir is { } root
        ? Path.Combine(root, "trade-mall-quota.db")
        : ":memory:");

    public override void Shutdown()
    {
        _store?.Dispose();
        base.Shutdown();
    }

    internal bool TryReservePurchase(EntityUid vendor, EntityUid buyer, EntityPrototype prototype, out PurchaseReservation? reservation)
    {
        reservation = null;
        if (!IsLimitedTrade(vendor, TradeMallVendor, prototype))
            return true;

        if (!TryGetPlayer(buyer, out var player))
            return Unavailable(vendor, buyer);

        var day = TradeMallQuotaStore.MoscowDay(DateTimeOffset.UtcNow);
        try
        {
            if (Store.TryReservePurchase(player, day))
            {
                reservation = new PurchaseReservation(player, day);
                return true;
            }
        }
        catch (SqliteException ex)
        {
            Log.Error($"Could not reserve a Trade Mall purchase: {ex}");
            return Unavailable(vendor, buyer);
        }

        _popup.PopupEntity(Loc.GetString("trade-mall-purchase-limit", ("limit", TradeMallQuotaStore.DailyLimit)), vendor, buyer);
        return false;
    }

    internal void CancelPurchase(PurchaseReservation? reservation)
    {
        if (reservation is not { } purchase)
            return;

        try
        {
            Store.CancelPurchase(purchase.Player, purchase.Day);
        }
        catch (SqliteException ex)
        {
            Log.Error($"Could not release the Trade Mall purchase reservation for {purchase.Player}: {ex}");
        }
    }

    internal bool TrySell(EntityUid chute, EntityUid seller, EntityUid crate, EntityPrototype prototype, string cashId, out int? discountedPayout)
    {
        discountedPayout = null;
        if (!IsLimitedTrade(chute, TradeMallChute, prototype))
            return true;

        if (TerminatingOrDeleted(crate) || EntityManager.IsQueuedForDeletion(crate))
            return false;

        if (!TryGetPlayer(seller, out var player))
            return Unavailable(chute, seller);

        if (!_prototypes.TryIndex<EntityPrototype>(cashId, out var payout) ||
            !payout.TryGetComponent<StackComponent>(out var cash, EntityManager.ComponentFactory) ||
            cash.StackTypeId != Credit || cash.Count <= 0)
        {
            Log.Error($"Invalid Trade Mall cash payout prototype: {cashId}");
            return Unavailable(chute, seller);
        }

        long? saleNumber;
        try
        {
            var day = TradeMallQuotaStore.MoscowDay(DateTimeOffset.UtcNow);
            saleNumber = Store.RecordSale(player, day, HasComp<CraftedPriceComponent>(crate));
        }
        catch (SqliteException ex)
        {
            Log.Error($"Could not record a Trade Mall sale: {ex}");
            return Unavailable(chute, seller);
        }

        if (saleNumber is not { } number)
        {
            _popup.PopupEntity(Loc.GetString("trade-mall-sale-limit", ("limit", TradeMallQuotaStore.DailyLimit)), chute, seller);
            return false;
        }

        if (number > TradeMallQuotaStore.DailyLimit)
        {
            var divisor = number - TradeMallQuotaStore.DailyLimit + 1;
            discountedPayout = (int)Math.Max(1L, cash.Count / divisor);
            _popup.PopupEntity(Loc.GetString("trade-mall-discounted-sale", ("amount", discountedPayout.Value)), chute, seller);
        }

        return true;
    }

    private bool IsLimitedTrade(EntityUid machine, string machineId, EntityPrototype product) =>
        TryPrototype(machine, out var prototype) && prototype.ID == machineId &&
        product.TryGetComponent<TagComponent>(out var tags, EntityManager.ComponentFactory) &&
        _tags.HasTag(tags, TradeCrate);

    private bool TryGetPlayer(EntityUid uid, out Guid player)
    {
        if (TryComp<ActorComponent>(uid, out var actor))
        {
            player = actor.PlayerSession.UserId.UserId;
            return true;
        }

        player = default;
        return false;
    }

    private bool Unavailable(EntityUid machine, EntityUid user)
    {
        _popup.PopupEntity(Loc.GetString("trade-mall-quota-unavailable"), machine, user);
        return false;
    }
}
