using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Content.Server._DeepLagoon.CrashRecovery;
using Content.Server._DeepLagoon.PersonalStorage;
using Content.Server._DeepLagoon.ShuttleParking;
using Content.Server._DeepLagoon.Performance;
using Content.Server.Database;
using Content.Server.Preferences.Managers;
using Content.Shared._NF.Shipyard.Components;
using Content.Shared._NF.Shipyard.Events;
using Content.Shared._Mono.Traits.Physical;
using Content.Shared.Mobs.Components;
using Content.Shared.Ghost;
using Robust.Shared.IoC;
using Robust.Shared.Map;
using Robust.Shared.Player;
using PreparationClock = System.Diagnostics.Stopwatch;

namespace Content.Server._NF.Shipyard.Systems;

public sealed partial class ShipyardSystem
{
    [Dependency] private IServerDbManager _crashDb = default!;
    [Dependency] private CrashRecoverySystem _crashRecovery = default!;
    private readonly Dictionary<EntityUid, CrashSale> _crashSales = new();

    private sealed class CrashSale(EntityUid grid, EntityCoordinates original, Guid run)
    {
        public readonly EntityUid Grid = grid;
        public readonly EntityCoordinates Original = original;
        public readonly Guid Run = run;
        public EntityUid? Map;
        public bool Committed, Cleaning;
        public EntityCoordinates ReturnAt;
        public readonly List<EntityUid> Marked = new(), Preserved = new();
        public int PreservedNext;
        public Task? Waiting;
        public IEnumerator<bool> Steps = default!;
        public long RetryAt;
    }

    private void QueueCrashSafeSale(EntityUid console, ShipyardConsoleComponent terminal, ShipyardConsoleSellMessage message,
        EntityUid station, EntityUid grid, EntityUid card)
    {
        if (_crashSales.ContainsKey(grid) || _crashSales.Count >= 4 ||
            !TryComp<RecoveryBodyComponent>(message.Actor, out var body) ||
            !TryComp<RecoveryShipIdentityComponent>(grid, out var identity) || identity.InFlight ||
            !TryComp<ActorComponent>(message.Actor, out var actor) || identity.Account != body.User ||
            !TryComp<ParkingShuttleComponent>(grid, out var parked) || parked.Parked ||
            TrySellShuttle(station, grid, console, out _, validateOnly: true).Error != ShipyardSaleError.Success)
        { ConsolePopup(message.Actor, Loc.GetString("shipyard-console-sale-invalid-ship")); return; }
        var work = new CrashSale(grid, Transform(grid).Coordinates, _crashRecovery.RunIdentity);
        identity.InFlight = true;
        work.Steps = CrashSaleSteps(work, console, terminal, message.Actor, actor.PlayerSession, body, card, identity, parked,
            (Content.Shared._NF.Shipyard.ShipyardConsoleUiKey)message.UiKey).GetEnumerator();
        _crashSales.Add(grid, work);
    }

    private IEnumerable<bool> CrashSaleSteps(CrashSale work, EntityUid console, ShipyardConsoleComponent terminal,
        EntityUid player, ICommonSession session, RecoveryBodyComponent body, EntityUid card,
        RecoveryShipIdentityComponent identity, ParkingShuttleComponent parked, Content.Shared._NF.Shipyard.ShipyardConsoleUiKey uiKey)
    {
        var scope = _configManager.GetCVar(RecoveryCVars.Scope); var operation = Guid.NewGuid();
        var returnAt = Transform(console).GridUid is { } returnGrid
            ? new EntityCoordinates(returnGrid, Vector2.Transform(_transform.GetWorldPosition(console), _transform.GetInvWorldMatrix(returnGrid)))
            : Transform(console).Coordinates;
        work.ReturnAt = returnAt;
        var voucherUsed = Comp<ShuttleDeedComponent>(card).PurchasedWithVoucher;
        if (!_crashRecovery.ExternalDeliveriesReady) throw new InvalidOperationException("storage_run_closed");
        // Source reservation is one game-thread transition. Children keep their native grid parent.
        var privateMap = _map.CreateMap(out var mapId, runMapInit: false); _map.SetPaused(mapId, true); work.Map = privateMap;
        _docking.UndockDocks(work.Grid);
        _transform.SetCoordinates(work.Grid, new EntityCoordinates(privateMap, Vector2.Zero));
        yield return true;
        var preserve = work.Preserved; var pending = new Stack<EntityUid>(); pending.Push(work.Grid);
        while (pending.TryPop(out var uid))
        {
            if (uid != work.Grid && TryComp<ShipyardSellConditionComponent>(uid, out var condition) && condition.PreserveOnSale)
            { preserve.Add(uid); yield return true; continue; }
            if (!HasComp<GhostComponent>(uid) && (HasComp<ActorComponent>(uid) ||
                _mind.TryGetMind(uid, out _, out var mind) && !_mind.IsCharacterDeadPhysically(mind)))
                throw new InvalidOperationException("storage_occupied_ship");
            EnsureComp<PersonalStorageReservedComponent>(uid); _ui.CloseUis(uid);
            work.Marked.Add(uid);
            var children = Transform(uid).ChildEnumerator; var snapshot = new List<EntityUid>();
            while (children.MoveNext(out var child)) snapshot.Add(child);
            foreach (var child in snapshot) pending.Push(child);
            yield return true;
        }
        var appraisal = 0.0;
        foreach (var step in _pricing.AppraiseGridSteps(work.Grid, value => appraisal = value, LacksPreserveOnSaleComp)) yield return step;
        var bill = voucherUsed ? 0 : LimitEconomicCapitalResale(work.Grid, (int)appraisal);
        if (!terminal.IgnoreBaseSaleRate) bill = (int)(bill * _baseSaleRate);
        var original = bill;
        var taxes = terminal.TaxAccounts.Select(pair => (pair.Key, Amount: CalculateSalesTax(original, pair.Value))).ToArray();
        foreach (var tax in taxes) bill -= tax.Amount;
        bill = Math.Max(0, bill);
        if (session.AttachedEntity != player || TerminatingOrDeleted(player) || TerminatingOrDeleted(card) ||
            terminal.TargetIdSlot.ContainerSlot?.ContainedEntity != card || Comp<ShuttleDeedComponent>(card).ShuttleUid != work.Grid ||
            !_crashRecovery.ExternalDeliveriesReady || _crashRecovery.RunIdentity != work.Run)
            throw new InvalidOperationException("storage_graph_changed");
        // Register the current identity before the atomic bank-credit/revoke, including a purchase
        // whose metadata write is still queued. Revisions fence that older queued registration.
        var model = new RecoveryShipModel(identity.Identity, identity.Account, identity.Profile, parked.Vessel,
            Name(work.Grid), parked.OriginFaction, parked.PurchasedWithVoucher, parked.Identity, work.Run,
            Revision: ++identity.Revision, OriginalPrice: parked.OriginalPrice);
        var register = _crashDb.RegisterCrashShipAsync(scope, work.Run, model); work.Waiting = register; yield return true;
        register.GetAwaiter().GetResult();
        while (!work.Committed)
        {
            var commit = _crashDb.SellCrashShipAsync(scope, work.Run, body.User, body.Profile, identity.Identity,
                identity.Account, bill, operation, HasComp<IronmanComponent>(player));
            work.Waiting = commit; yield return true;
            Exception? failure = null;
            try { commit.GetAwaiter().GetResult(); work.Committed = true; }
            catch (Exception error) { failure = error; }
            if (failure is InvalidOperationException business && business.Message.StartsWith("storage_")) throw business;
            if (failure != null)
            {
                Log.Warning($"Ship sale acknowledgement pending: {failure.Message}");
                work.RetryAt = PreparationClock.GetTimestamp();
                while (PreparationClock.GetElapsedTime(work.RetryAt).TotalSeconds < 2) yield return true;
            }
        }
        // Taxes retain the existing secondary-sector accounting. Main payout and voucher revocation
        // already committed together, so replay cannot pay the owner twice.
        foreach (var tax in taxes)
            if (tax.Amount > 0) _bank.TrySectorDeposit(tax.Key, tax.Amount, Content.Shared._NF.Bank.BUI.LedgerEntryType.ShipyardTax);
        foreach (var step in ReturnSalePreserved(work)) yield return step;
        if (!TerminatingOrDeleted(card)) RemComp<ShuttleDeedComponent>(card);
        if (_station.GetOwningStation(work.Grid) is { } ownStation) _station.DeleteStation(ownStation);
        RetireSaleMap(work);
        if (!HasComp<IronmanComponent>(player))
        {
            var refresh = _prefManager.RefreshPreferencesAsync(session, default); work.Waiting = refresh; yield return true;
            refresh.GetAwaiter().GetResult();
            if (_bank.TryGetCharacter(session, out _, out var character, out _)) _bank.SetConfirmedBankBalance(player, character.BankBalance);
        }
        else EntityManager.System<CrashShipRecoverySystem>().RequestPendingCash(player, body.User);
        if (!TerminatingOrDeleted(console)) RefreshState(console, Comp<Content.Shared._NF.Bank.Components.BankAccountComponent>(player).Balance,
            _cash.GetCashBalance(console), true, null, 0, card, uiKey, voucherUsed);
        ConsolePopup(player, Loc.GetString("dl-storage-ship-sold"));
    }

    private void UpdateCrashSales()
    {
        var started = PreparationClock.GetTimestamp();
        foreach (var (grid, work) in _crashSales.ToArray())
        {
            if (work.Waiting is { IsCompleted: false }) continue;
            try
            {
                for (var step = 0; step < 32 && PreparationClock.GetElapsedTime(started).TotalMilliseconds < 1; step++)
                {
                    if (work.Steps.MoveNext()) { if (work.Waiting is { IsCompleted: false }) break; continue; }
                    work.Steps.Dispose(); _crashSales.Remove(grid); break;
                }
            }
            catch (Exception error)
            {
                Log.Error($"Crash-safe ship sale failed (committed={work.Committed}): {error}");
                work.Steps.Dispose();
                work.Steps = CleanFailedCrashSale(work).GetEnumerator();
                if (work.Cleaning) work.Waiting = Task.Delay(2000);
                work.Cleaning = true;
            }
        }
    }

    private IEnumerable<bool> ReturnSalePreserved(CrashSale work)
    {
        while (work.PreservedNext < work.Preserved.Count)
        {
            var uid = work.Preserved[work.PreservedNext];
            if (!TerminatingOrDeleted(uid))
            {
                // The original floor coordinate also works if the console was destroyed during SQL.
                // Direct grid adoption preserves RequiresGrid items; DropNextTo can choose space.
                if (TerminatingOrDeleted(work.ReturnAt.EntityId)) throw new InvalidOperationException("storage_delivery_unavailable");
                _transform.SetCoordinates(uid, work.ReturnAt); _transform.AttachToGridOrMap(uid);
            }
            work.PreservedNext++; yield return true;
        }
    }

    private IEnumerable<bool> CleanFailedCrashSale(CrashSale work)
    {
        foreach (var uid in work.Marked)
        { if (!TerminatingOrDeleted(uid)) RemComp<PersonalStorageReservedComponent>(uid); yield return true; }
        if (work.Committed)
        {
            foreach (var step in ReturnSalePreserved(work)) yield return step;
        }
        else if (!TerminatingOrDeleted(work.Grid))
        {
            _transform.SetCoordinates(work.Grid, work.Original);
            Comp<RecoveryShipIdentityComponent>(work.Grid).InFlight = false;
        }
        RetireSaleMap(work);
    }

    private void RetireSaleMap(CrashSale work)
    {
        if (work.Map is not { } map || TerminatingOrDeleted(map)) return;
        // The bank has acknowledged the sale and preserved items have left the hull.
        // A failed sale still belongs to the player. Never release a different grid
        // or a ship which has since been moved out of this transaction's private map.
        if (work.Committed && !TerminatingOrDeleted(work.Grid) && Transform(work.Grid).MapUid == map)
        {
            DetachShuttleFragments(work.Grid);
            RemComp<ShipOwnershipComponent>(work.Grid);
        }
        EntityManager.System<StagedMapDeletionSystem>().Queue(map);
        work.Map = null;
    }
}
