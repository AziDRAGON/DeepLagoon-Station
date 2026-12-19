using System.Linq;
using System.Threading.Tasks;
using Content.Server._DeepLagoon.CrashRecovery;
using Content.Server._DeepLagoon.Economy;
using Content.Server._DeepLagoon.Procurement;
using Content.Server.Cargo.Components;
using Content.Server.Database;
using Content.Shared._Mono.Company;
using Content.Shared._NF.Bank.BUI;
using Content.Shared._NF.Bank.Components;
using Content.Shared.Cargo.BUI;
using Content.Shared.Cargo.Events;
using Content.Shared.Cargo;
using Content.Shared.Cargo.Components;
using Content.Shared.Cargo.Prototypes;
using Content.Shared.FixedPoint;
using Content.Shared.Interaction;
using Content.Shared.Examine;
using Content.Shared.Stacks;
using Robust.Shared.Containers;
using Robust.Shared.Map;
using Robust.Shared.Network;
using Robust.Shared.Player;
using Robust.Shared.Prototypes;

namespace Content.Server.Cargo.Systems;

public sealed partial class CargoSystem
{
    [Dependency] private IServerDbManager _economyDb = default!;
    [Dependency] private SharedInteractionSystem _economyInteraction = default!;
    private readonly HashSet<EntityUid> _economyConsoles = new();
    private readonly Dictionary<EntityUid, string> _economyStatuses = new();
    private readonly Dictionary<Guid, NpcSale> _economySales = new();
    private readonly HashSet<(EntityUid Station, string Bounty)> _economyBounties = new();
    private TimeSpan _nextEconomyRetry;
    private bool _economyCreditMode;
    private sealed record SaleQuote(Guid Id, string Fingerprint, long Funding, long Payment, long DiscountedPayment, TimeSpan Until);
    private readonly Dictionary<(EntityUid Console, Guid User), SaleQuote> _saleQuotes = new();
    private sealed class NpcSale
    {
        public required EntityUid Console, Escrow;
        public required EntityUid[] Roots, Entities;
        public required Dictionary<EntityUid, EntityCoordinates> Positions;
        public required EntityCoordinates RewardCoordinates, MapRewardCoordinates;
        public Dictionary<EntityUid, BaseContainer> OriginalContainers = new();
        public required EntityUid Grid;
        public required NetUserId User;
        public required int Slot;
        public required EconomyProcurement Request;
        public required ProcurementSale Observation;
        public required (EntityUid Station, string Bounty)[] Bounties;
        public List<MechDelivery>? Deliveries;
        public required Dictionary<SectorBankAccount, double> Taxes;
        public string Currency = "Credit";
        public int ForeignPayout;
        public int CashBonus;
        public bool CashBonusIssued;
        public Dictionary<string, FixedPoint2>? Injections;
        public ProtoId<CompanyPrototype>? Company;
        public bool Busy;
        public bool Notified, ForeignIssued, Injected, Journaled;
        public readonly HashSet<SectorBankAccount> ProcessedTaxes = new();
    }

    private string EconomySaleStatus(EntityUid console)
        => EntityManager.System<SectorEconomySystem>().Enabled
            ? _economyStatuses.GetValueOrDefault(console, "") : "";

    private void OnProcurementExamine(Entity<CargoPalletConsoleComponent> ent, ref ExaminedEvent args)
    {
        if (EntityManager.System<SectorEconomySystem>().Enabled && args.IsInDetailsRange)
            args.PushMarkup(Loc.GetString("dl-economy-procurement-intro"));
    }
    private void EconomyStatus(EntityUid console, string key)
    {
        _economyStatuses[console] = Loc.GetString("dl-economy-" + key);
        if (TryComp<CargoPalletConsoleComponent>(console, out var comp)) UpdatePalletConsoleInterface((console, comp));
    }

    public EntityUid[] TradingPalletItems(EntityUid console)
    {
        if (!Exists(console) || Transform(console).GridUid is not { } grid) return [];
        var items = new HashSet<EntityUid>();
        foreach (var (pallet, _, _) in GetCargoPallets(console, grid, BuySellType.Sell))
            _lookup.GetEntitiesIntersecting(pallet, items, LookupFlags.Dynamic | LookupFlags.Sundries);
        return items.Where(uid => Exists(uid) && !EntityManager.IsQueuedForDeletion(uid) && Transform(uid).ParentUid == grid &&
            !Transform(uid).Anchored && CanSell(uid, Transform(uid))).Take(128).ToArray();
    }

    private readonly HashSet<(EntityUid Console, EntityUid Actor)> _appraising = new();

    private async void AppraiseEconomyPallet(EntityUid console, CargoPalletConsoleComponent component, EntityUid actor)
    {
        if (!_appraising.Add((console, actor)))
            return;

        try
        {
            var result = await ReadPalletAppraisal(console, component, actor);
            if (Exists(console))
                _uiSystem.ServerSendUiMessage(console, CargoPalletConsoleUiKey.Sale, result, actor);
        }
        finally
        {
            _appraising.Remove((console, actor));
        }
    }

    private async Task<CargoPalletSaleQuote> ReadPalletAppraisal(EntityUid console, CargoPalletConsoleComponent component, EntityUid actor)
    {
        static CargoPalletSaleQuote Empty(string error = "") => new(Guid.Empty, 0, 0, 0, 0, error: error);
        var economy = EntityManager.System<SectorEconomySystem>();
        if (!economy.Ready)
            return Empty("unavailable");
        if (!TryComp<ActorComponent>(actor, out var actorComp) ||
            !_bank.TryGetCharacter(actorComp.PlayerSession, out _, out _, out var slot))
            return Empty("character-missing");

        var session = actorComp.PlayerSession;
        try
        {
            var account = await _economyDb.ReadEconomyAccountAsync(session.UserId.UserId, slot);
            if (!economy.Enabled || !Exists(console) || session.AttachedEntity != actor ||
                !_uiSystem.IsUiOpen(console, CargoPalletConsoleUiKey.Sale, actor) ||
                !_bank.IsCharacter(session, slot) || !_economyInteraction.InRangeUnobstructed(actor, console) ||
                Transform(console).GridUid is not { } grid)
                return Empty();

            var offer = CalculatePalletOffer(console, component, actor, grid, session.UserId.UserId, account.Finance, out var error);
            if (offer == null) return Empty(error);
            // Only a complete, standalone mech shipment gets a confirmation on appraisal.
            if (offer.Deliveries is not { Count: 1 } || offer.Roots.Count != 2 || offer.Payment <= 0)
                return offer.Message(Guid.Empty);

            var quote = StoreSaleQuote((console, session.UserId.UserId), offer,
                offer.Fingerprint(component.CashType.Id, actor, slot));
            return quote == null ? Empty("busy") : offer.Message(quote.Id);
        }
        catch (Exception e)
        {
            Log.Warning($"Pallet appraisal failed ({e.GetType().Name}).");
            return Empty("unavailable");
        }
    }

    private SaleQuote? StoreSaleQuote((EntityUid Console, Guid User) key, PalletOffer offer, string fingerprint)
    {
        if (_saleQuotes.Count >= 128 && !_saleQuotes.ContainsKey(key)) return null;
        var quote = new SaleQuote(Guid.NewGuid(), fingerprint, offer.PaidCost, offer.Payment, offer.Payment - offer.Normal,
            _timing.RealTime + TimeSpan.FromSeconds(30));
        _saleQuotes[key] = quote;
        return quote;
    }

    private sealed record PalletOffer(HashSet<EntityUid> Roots, ProcurementSale Observation,
        List<(EntityUid, string)> Bounties, List<MechDelivery>? Deliveries, Dictionary<SectorBankAccount, double> Taxes,
        Dictionary<string, FixedPoint2>? Injections, ProtoId<CompanyPrototype>? Company,
        Dictionary<string, long> Costs, int Gross, long Principal, long CreditBonus, long FundedBonus,
        long GuaranteedPayout, long NewPayout, long PaidCost, long Payment, long Normal, bool GuaranteedOnly)
    {
        public CargoPalletSaleQuote Message(Guid token)
            => new(token, Payment, Normal, Payment - Normal, Roots.Count, GuaranteedOnly);

        public string Fingerprint(string currency, EntityUid actor, int slot)
            => string.Join(";", Roots.OrderBy(r => r.Id).Select(r => r.Id)) +
               (Deliveries == null ? "" : $"/{actor.Id}/{slot}/{Payment}/{Normal}/" +
                   string.Join(";", Deliveries.Select(d => d.Order.Instance).OrderBy(id => id))) +
               $"/{Gross}/{Principal}/{CreditBonus}/{FundedBonus}/{GuaranteedPayout}/{currency}/" +
               string.Join(";", Observation.Items.OrderBy(i => i.Entity).Select(i =>
                   Deliveries == null ? $"{i.Entity}:{i.Parent}:{i.OwnPayout}" : $"{i.Entity}:{i.Parent}:{i.OwnPayout}:{i.Quantity}")) + "/" +
               string.Join(";", Costs.OrderBy(p => p.Key).Select(p => $"{p.Key}:{p.Value}"));
    }

    // Appraisal and final sale use the same inventory selection and rounding.
    private PalletOffer? CalculatePalletOffer(EntityUid console, CargoPalletConsoleComponent component, EntityUid actor,
        EntityUid grid, Guid user, EconomyFinance finance, out string error)
    {
        error = "";
        var economy = EntityManager.System<SectorEconomySystem>();
        var quotes = new List<ProcurementRoot>();
        var values = new Dictionary<int, ProcurementValuation>();
        GetPalletGoods((console, component), grid, out var roots, out var price, out var unmodified,
            out var black, out var frontier, out var nfsd, out var medical, out var injections, out var company, out var deliveries, quotes, values);
        if (roots.Count == 0 || !double.IsFinite(price + unmodified)) return null;
        if (price + unmodified > int.MaxValue) { error = "manifest-too-large"; return null; }
        var gross = (int)Math.Clamp(price + unmodified, 0, int.MaxValue);
        var observation = _procurement.CapturePallet(console, grid, actor, quotes, values, gross, component.CashType.Id);
        if (observation is not { ManifestComplete: true }) { error = "manifest-too-large"; return null; }
        var bountyLocks = new List<(EntityUid, string)>();
        long creditBonus = 0, fundedBonus = 0;
        void AddReward(CargoBountyData order, CargoBountyPrototype prototype)
        {
            if (order.FundedReward < 0 && !IsCreditReward(prototype)) return;
            var reward = EffectiveBountyReward(order, prototype);
            creditBonus += reward;
            if (order.FundedReward >= 0) fundedBonus += Math.Min(reward, order.FundedReward);
        }

        if (deliveries != null)
        {
            foreach (var delivery in deliveries)
            {
                bountyLocks.Add((delivery.Station, delivery.Order.Id));
                AddReward(delivery.Order, _protoMan.Index(delivery.Order.Bounty));
            }
        }
        foreach (var root in roots)
            if (!HasComp<Content.Shared.Mech.Components.MechComponent>(root) && TryGetBountyLabel(root, out _, out var label) && label.AssociatedStationId is { } station &&
                TryGetBountyFromId(station, label.Id, out var bounty) && _protoMan.TryIndex(bounty.Value.Bounty, out var proto) && IsBountyComplete(root, proto))
            {
                var key = (station, label.Id);
                if (_economyBounties.Contains(key) || bountyLocks.Contains(key)) { error = "busy"; return null; }
                bountyLocks.Add(key);
                AddReward(bounty.Value, proto);
            }
        var taxes = new Dictionary<SectorBankAccount, double>
        { [SectorBankAccount.BlackMarket] = black, [SectorBankAccount.Frontier] = frontier,
            [SectorBankAccount.Nfsd] = nfsd, [SectorBankAccount.Medical] = medical };
        var principal = component.CashType == "Credit" ? Math.Min(gross, observation.ReturnedPrincipal) : 0;
        var newPayout = (component.CashType == "Credit" ? gross - principal : gross) + creditBonus - fundedBonus;
        var guaranteedItems = component.CashType == "Credit"
            ? values.Keys.Select(id => new EntityUid(id)).Where(IsGuaranteedPalletLoot).ToHashSet()
            : new HashSet<EntityUid>();
        var guaranteedPayout = (long)Math.Floor(guaranteedItems.Sum(uid => values[uid.Id].OwnPayout));
        var guaranteedOverhead = GuaranteedRootOverhead(roots, guaranteedItems, quotes);
        newPayout = Math.Max(0, newPayout - guaranteedPayout);
        var overhead = taxes.Values.Where(v => v > 0).Sum(v => (long)v)
            + (injections?.Values.Where(v => v > FixedPoint2.Zero).Sum(v => (long)Math.Ceiling(v.Double())) ?? 0);
        var budgetObservation = guaranteedPayout == 0 ? observation : observation with
            { Items = observation.Items.Where(i => !guaranteedItems.Contains(new EntityUid(i.Entity))).ToArray() };
        var costs = AllocateProcurement(newPayout + Math.Max(0, overhead - guaranteedOverhead), budgetObservation);
        var creditPayout = (component.CashType == "Credit" ? gross : 0L) + creditBonus;
        if (creditPayout > int.MaxValue || newPayout > int.MaxValue) { error = "manifest-too-large"; return null; }
        var totalCost = costs.Values.Sum();
        var funding = finance.QuoteSale(user, costs, newPayout, SectorEconomySystem.UtcNow, economy.Policy);
        var retainedGoods = false;
        if (guaranteedPayout > 0 && funding.FullCost < totalCost)
        {
            // Reprice only the selected leaf items, without moving them or their containing crates.
            quotes.Clear(); values.Clear();
            GetPalletGoods((console, component), grid, out roots, out price, out unmodified,
                out black, out frontier, out nfsd, out medical, out injections, out company, out deliveries, quotes, values,
                selectedRoots: guaranteedItems, include: IsGuaranteedPalletLoot);
            gross = checked((int)(price + unmodified));
            if (roots.Count == 0 || gross <= 0) return null;
            observation = _procurement.CapturePallet(console, grid, actor, quotes, values, gross, component.CashType.Id);
            if (observation is not { ManifestComplete: true }) { error = "manifest-too-large"; return null; }
            taxes = new() { [SectorBankAccount.BlackMarket] = black, [SectorBankAccount.Frontier] = frontier,
                [SectorBankAccount.Nfsd] = nfsd, [SectorBankAccount.Medical] = medical };
            principal = creditBonus = fundedBonus = newPayout = 0;
            guaranteedPayout = gross; costs = new(); totalCost = 0;
            funding = finance.QuoteSale(user, costs, 0, SectorEconomySystem.UtcNow, economy.Policy);
            bountyLocks.Clear(); retainedGoods = true;
        }
        var paidCost = (long)decimal.Floor(funding.PaidCost);
        var factor = totalCost == 0 ? 1m : Math.Clamp(paidCost / (decimal)totalCost, 0, 1);
        var quotedPayment = component.CashType == "Credit" ? principal + fundedBonus + guaranteedPayout + (long)decimal.Floor(newPayout * factor)
            : (long)decimal.Floor(gross * factor);
        var normal = totalCost == 0 ? quotedPayment : Math.Min(quotedPayment,
            principal + fundedBonus + guaranteedPayout + (long)decimal.Floor(newPayout * funding.FullCost / totalCost));
        return new(roots, observation, bountyLocks, deliveries, taxes, injections, company, costs, gross, principal,
            creditBonus, fundedBonus, guaranteedPayout, newPayout, paidCost, quotedPayment, normal, retainedGoods);
    }

    private async void BeginEconomySale(EntityUid console, CargoPalletConsoleComponent component, EntityUid actor, Guid confirmation = default)
    {
        var economy = EntityManager.System<SectorEconomySystem>();
        if (!economy.Ready || _economySales.Count >= 64 || !TryComp<ActorComponent>(actor, out var actorComp) || !_economyConsoles.Add(console)) return;
        var session = actorComp.PlayerSession;
        var payment = false;
        var handedOff = false;
        try
        {
            if (!_bank.TryGetCharacter(session, out _, out _, out var slot)) return;
            if (!_bank.BeginExchangePayment(session.UserId)) { EconomyStatus(console, "busy"); return; }
            payment = true;
            var account = await _economyDb.ReadEconomyAccountAsync(session.UserId.UserId, slot);
            if (!Exists(console) || session.AttachedEntity != actor || !_uiSystem.IsUiOpen(console, CargoPalletConsoleUiKey.Sale, actor) ||
                !_bank.IsCharacter(session, slot) || !_economyInteraction.InRangeUnobstructed(actor, console) ||
                Transform(console) is not { GridUid: { } grid, MapUid: { } map } consoleTransform)
                return;
            var offer = CalculatePalletOffer(console, component, actor, grid, session.UserId.UserId, account.Finance, out var error);
            if (offer == null)
            {
                if (error.Length > 0) EconomyStatus(console, error);
                else UpdatePalletConsoleInterface((console, component));
                return;
            }

            var fingerprint = offer.Fingerprint(component.CashType.Id, actor, slot);
            var quoteKey = (console, session.UserId.UserId);
            if (!_saleQuotes.TryGetValue(quoteKey, out var quote) || quote.Id != confirmation ||
                quote.Fingerprint != fingerprint || quote.Until < _timing.RealTime || offer.PaidCost < quote.Funding)
            {
                var replacement = StoreSaleQuote(quoteKey, offer, fingerprint);
                if (replacement == null) { EconomyStatus(console, "busy"); return; }
                _uiSystem.ServerSendUiMessage(console, CargoPalletConsoleUiKey.Sale,
                    offer.Message(replacement.Id), actor);
                return;
            }
            var roots = offer.Roots;
            var taxes = offer.Taxes;
            var injections = offer.Injections;
            var totalCost = offer.Costs.Values.Sum();
            var factor = totalCost == 0 ? 1m : Math.Clamp(quote.Funding / (decimal)totalCost, 0, 1);
            var creditPayout = component.CashType == "Credit" ? quote.Payment :
                offer.FundedBonus + (long)decimal.Floor((offer.CreditBonus - offer.FundedBonus) * factor);
            var foreignPayout = component.CashType == "Credit" ? quote.Payment : (long)decimal.Floor(offer.Gross * factor);
            var observation = offer.Observation with { CashPayout = foreignPayout, FullPricePayout = offer.Gross,
                LiquidationPayout = quote.DiscountedPayment,
                CreditBonus = component.CashType == "Credit" ? 0 : creditPayout, Liquidated = factor < 1,
                GuaranteedPayout = offer.GuaranteedPayout };
            foreach (var tax in taxes.Keys.ToArray()) if (taxes[tax] > 0) taxes[tax] = (long)decimal.Floor((decimal)taxes[tax] * factor);
            if (injections != null)
                foreach (var currency in injections.Keys.ToArray())
                    injections[currency] = FixedPoint2.New(injections[currency].Double() * (double)factor);
            _saleQuotes.Remove(quoteKey);
            var entities = new HashSet<EntityUid>(roots);
            var pending = new Stack<EntityUid>(roots);
            while (pending.TryPop(out var current))
            {
                var children = Transform(current).ChildEnumerator;
                while (children.MoveNext(out var child)) if (entities.Add(child)) pending.Push(child);
                if (entities.Count > 4096) { EconomyStatus(console, "manifest-too-large"); return; }
            }
            if (_economySales.Values.Sum(s => s.Entities.Length) + entities.Count > 16384) { EconomyStatus(console, "busy"); return; }
            var recovery = EntityManager.System<CrashRecoverySystem>();
            var removal = recovery.ConsumedItems(entities);
            var escrow = Spawn(null, MapCoordinates.Nullspace);
            EntityManager.System<MetaDataSystem>().SetEntityPaused(escrow, true);
            var container = _container.EnsureContainer<Container>(escrow, "procurement");
            recovery.RegisterEscrow(escrow, actor);
            var positions = roots.ToDictionary(uid => uid, uid => Transform(uid).Coordinates);
            var originalContainers = roots.Where(uid => _container.TryGetContainingContainer((uid, null, null), out _))
                .ToDictionary(uid => uid, uid => { _container.TryGetContainingContainer((uid, null, null), out var original); return original!; });
            foreach (var root in roots)
                if ((originalContainers.ContainsKey(root) && !_container.TryRemoveFromContainer(root)) || !_container.Insert(root, container))
                {
                    foreach (var previous in roots)
                        RestoreProcurementRoot(previous, positions, originalContainers);
                    QueueDel(escrow);
                    EconomyStatus(console, "busy");
                    return;
                }
            foreach (var key in offer.Bounties) _economyBounties.Add(key);
            // The receipt spends the procurement budget; the console dispenses the physical payment.
            var request = new EconomyProcurement(observation.Id, session.UserId.UserId, account.Profile, 0,
                0, offer.Costs, removal, QuotaPayout: offer.NewPayout)
                { FlexibleSale = true, MinimumFunding = quote.Funding, GuaranteedPayout = offer.GuaranteedPayout,
                    Round = EntityManager.System<Content.Server.GameTicking.GameTicker>().RoundId };
            var job = new NpcSale { Console = console, Grid = grid, Escrow = escrow, User = session.UserId, Slot = slot,
                Roots = roots.ToArray(), Entities = entities.ToArray(), Positions = positions, OriginalContainers = originalContainers,
                RewardCoordinates = consoleTransform.Coordinates,
                MapRewardCoordinates = _transformSystem.WithEntityId(consoleTransform.Coordinates, map),
                Request = request, Observation = observation,
                Bounties = offer.Bounties.ToArray(), Deliveries = offer.Deliveries, Taxes = taxes, Currency = component.CashType.Id,
                ForeignPayout = (int)foreignPayout,
                CashBonus = component.CashType != "Credit" ? (int)creditPayout : 0,
                Injections = injections, Company = offer.Company };
            _economySales.Add(request.Operation, job);
            handedOff = true;
            EconomyStatus(console, "processing");
            await CompleteEconomySale(job);
        }
        catch (Exception e) { Log.Warning($"Procurement preparation failed ({e.GetType().Name})."); EconomyStatus(console, "unavailable"); }
        finally
        {
            if (!handedOff)
            {
                _economyConsoles.Remove(console);
                if (payment) _bank.EndExchangePayment(session.UserId);
            }
        }
    }

    private static Dictionary<string, long> AllocateProcurement(long total, ProcurementSale sale)
    {
        var weights = sale.Items.Where(i => i.OwnPayout is > 0 && i.SuggestedCategory != ProcurementCategory.Principal)
            .GroupBy(i => i.SuggestedCategory == ProcurementCategory.Unclassified ? "Industry" : i.SuggestedCategory.ToString())
            .ToDictionary(g => g.Key, g => g.Sum(i => (decimal)i.OwnPayout!.Value));
        if (weights.Count == 0) weights["Industry"] = 1;
        var sum = weights.Values.Sum();
        var result = weights.ToDictionary(p => p.Key, p => (long)decimal.Floor(total * p.Value / sum));
        result[result.Keys.OrderBy(k => k, StringComparer.Ordinal).First()] += total - result.Values.Sum();
        return result;
    }
    private bool IsCreditReward(CargoBountyPrototype prototype)
        => _protoMan.TryIndex(prototype.RewardProto, out var entity) && entity.TryComp<StackComponent>(out var stack, EntityManager.ComponentFactory) && stack.StackTypeId == "Credit";
    private static int EffectiveBountyReward(Content.Shared.Cargo.CargoBountyData data, CargoBountyPrototype prototype)
        => Content.Shared._DeepLagoon.Voyages.VoyageOrderStories.Reward(data, prototype);

    private bool IsSaleLocationValid(EntityCoordinates point)
    {
        if (!point.IsValid(EntityManager) || Transform(point.EntityId).MapID == MapId.Nullspace)
            return false;

        // A queued outer crate or grid will also delete its still-live contents.
        for (var uid = point.EntityId; uid.IsValid(); uid = Transform(uid).ParentUid)
            if (TerminatingOrDeleted(uid) || EntityManager.IsQueuedForDeletion(uid))
                return false;
        return true;
    }

    // The console and its grid can disappear while the database commits the sale.
    private bool TryGetPayoutCoordinates(NpcSale job, out EntityCoordinates position)
    {
        if (Exists(job.Console))
        {
            position = Transform(job.Console).Coordinates;
            if (IsSaleLocationValid(position))
                return true;
        }

        position = job.RewardCoordinates;
        if (IsSaleLocationValid(position))
            return true;

        position = job.MapRewardCoordinates;
        return IsSaleLocationValid(position);
    }

    private void ReturnEconomySale(NpcSale job, string status)
    {
        if (!TryGetPayoutCoordinates(job, out var fallback))
            return;

        foreach (var root in job.Roots.Where(Exists))
        {
            if (!IsSaleLocationValid(job.Positions[root]))
            {
                job.OriginalContainers.Remove(root);
                job.Positions[root] = fallback;
            }

            RestoreProcurementRoot(root, job.Positions, job.OriginalContainers);
        }
        FinishEconomySale(job, status);
    }

    private async Task WaitForSaleGridDeletion(EntityUid grid)
    {
        // Map coordinates can still snap to a queued grid until the deletion queue drains.
        // Resume outside the timer loop even if confirmation arrived before timers this tick.
        while (EntityManager.IsQueuedForDeletion(grid) && Exists(grid))
        {
            var next = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Robust.Shared.Timing.Timer.Spawn(0, () => next.SetResult());
            await next.Task;
        }
    }

    private async Task CompleteEconomySale(NpcSale job)
    {
        if (job.Busy) return;
        job.Busy = true;
        try
        {
            var economy = EntityManager.System<SectorEconomySystem>();
            string? rejection = null;
            try
            {
                var result = await _economyDb.PayProcurementAsync(job.Request, economy.Policy, SectorEconomySystem.UtcNow);
                if (!result.Accepted)
                    rejection = result.Reason == "sale_quote_changed" ? "sale-quote-changed" : "procurement-exhausted";
            }
            catch (InvalidOperationException e) when (e.Message == "character_missing")
            {
                rejection = "character-missing";
            }

            if (EntityManager.IsQueuedForDeletion(job.Grid))
                await WaitForSaleGridDeletion(job.Grid);
            // A reply from the previous round must not pay out or release a newer bank lock.
            if (!_economySales.ContainsKey(job.Request.Operation))
                return;

            // A completed receipt already spent its funding. Never return the remainder
            // of an accepted shipment. An empty escrow needs no delivery location.
            if (!job.Notified && !job.Roots.Any(Exists))
            {
                FinishEconomySale(job, rejection ?? "sale-quote-changed");
                return;
            }

            if (rejection != null)
            {
                ReturnEconomySale(job, rejection);
                return;
            }

            var rewardCoordinates = default(EntityCoordinates);
            if ((!job.Notified || !job.ForeignIssued && job.ForeignPayout > 0 || !job.CashBonusIssued && job.CashBonus > 0) &&
                !TryGetPayoutCoordinates(job, out rewardCoordinates))
                return;

            var oldObservation = _procurementPallet;
            var oldCredit = _economyCreditMode;
            _procurementPallet = job.Observation.Id;
            _economyCreditMode = true;
            try
            {
                if (!job.Notified)
                {
                    NotifyEntitiesSold(job.Roots.Where(Exists).ToHashSet(), job.Grid, rewardCoordinates, job.Deliveries);
                    job.Notified = true;
                }
            }
            finally { _procurementPallet = oldObservation; _economyCreditMode = oldCredit; }
            foreach (var (account, value) in job.Taxes)
            {
                if (!job.ProcessedTaxes.Add(account)) continue;
                var reason = account switch { SectorBankAccount.Frontier => LedgerEntryType.ColonialOutpostSales,
                    SectorBankAccount.Nfsd => LedgerEntryType.TSFMCSales, SectorBankAccount.Medical => LedgerEntryType.MedicalSales,
                    _ => LedgerEntryType.BlackMarketSales };
                if (value > 0 && _bank.TrySectorDeposit(account, (long)value, reason)) job.Observation.FactionAccruals[account.ToString()] = (long)value;
                else if (value < 0) _bank.TrySectorWithdraw(account, (long)-value, account switch
                { SectorBankAccount.Frontier => LedgerEntryType.ColonialOutpostPenalties,
                    SectorBankAccount.Nfsd => LedgerEntryType.TSFMCPenalties, SectorBankAccount.Medical => LedgerEntryType.MedicalPenalties,
                    _ => LedgerEntryType.BlackMarketPenalties });
            }
            if (!job.ForeignIssued && job.ForeignPayout > 0)
            {
                _stack.Spawn(job.ForeignPayout, _protoMan.Index<StackPrototype>(job.Currency), rewardCoordinates);
                job.ForeignIssued = true;
            }
            if (!job.CashBonusIssued && job.CashBonus > 0)
            {
                _stack.Spawn(job.CashBonus, _protoMan.Index<StackPrototype>("Credit"), rewardCoordinates);
                job.CashBonusIssued = true;
            }
            if (!job.Injected && job.Company != null && job.Injections != null)
            { job.Injected = true; _currencyInjection.InjectCurrency(job.Company.Value, job.Injections); }
            foreach (var root in job.Roots.Where(Exists)) Del(root);
            if (!job.Journaled) { job.Journaled = true; _procurement.CommitPallet(job.Observation); }
            FinishEconomySale(job, "procurement-paid");
        }
        catch (Exception e)
        {
            Log.Warning($"Procurement receipt {job.Request.Operation} awaits confirmation ({e.GetType().Name}).");
            if (Exists(job.Console)) EconomyStatus(job.Console, "processing");
        }
        finally { job.Busy = false; }
    }
    private void FinishEconomySale(NpcSale job, string status)
    {
        foreach (var key in job.Bounties) _economyBounties.Remove(key);
        _economySales.Remove(job.Request.Operation);
        _economyConsoles.Remove(job.Console);
        _bank.EndExchangePayment(job.User);
        if (Exists(job.Escrow)) QueueDel(job.Escrow);
        if (Exists(job.Console)) EconomyStatus(job.Console, status);
    }

    private void ClearRoundSales()
    {
        // The round flush removes the maps and nullspace escrow. Only release locks
        // owned by these sales, including those still awaiting a database response.
        foreach (var job in _economySales.Values)
            _bank.EndExchangePayment(job.User);

        _economySales.Clear();
        _economyConsoles.Clear();
        _economyBounties.Clear();
        _saleQuotes.Clear();
        _economyStatuses.Clear();
    }

    private void UpdateEconomySales()
    {
        if (_timing.RealTime < _nextEconomyRetry) return;
        _nextEconomyRetry = _timing.RealTime + TimeSpan.FromSeconds(5);
        foreach (var key in _saleQuotes.Where(p => p.Value.Until < _timing.RealTime).Select(p => p.Key).ToArray()) _saleQuotes.Remove(key);
        foreach (var job in _economySales.Values.Where(j => !j.Busy).Take(8).ToArray()) _ = CompleteEconomySale(job);
    }
}
