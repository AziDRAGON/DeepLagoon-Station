using System.Linq;
using Content.Server.Cargo.Components;
using Content.Shared.Cargo;
using Content.Shared.Cargo.Prototypes;
using Content.Shared.Stacks;
using Content.Shared.Mech.Components;
using Robust.Shared.Containers;

namespace Content.Server.Cargo.Systems;
public sealed partial class CargoSystem
{
    /// <summary>Appraise only the units being delivered, with the same market modifier as a pallet sale.</summary>
    public double AppraiseVoyageCargo(EntityUid console, IReadOnlyDictionary<EntityUid, int> plan)
    {
        var grid = Transform(console).GridUid ?? console;
        var multiplier = TryComp<Content.Shared._NF.Bank.Components.MarketModifierComponent>(console, out var market) && !market.Buy
            ? Math.Max(1, market.Mod) : 1;
        // The voyage terminal and the selling terminal can be different machines on the same grid.
        var markets = EntityQueryEnumerator<CargoPalletConsoleComponent,
            Content.Shared._NF.Bank.Components.MarketModifierComponent, TransformComponent>();
        while (markets.MoveNext(out _, out var modifier, out var transform))
            if (transform.GridUid == grid && !modifier.Buy) multiplier = Math.Max(multiplier, modifier.Mod);
        // Equipment and cargo go with the hull, but cannot inflate the voyage reward.
        return plan.Sum(p =>
        {
            var includeContents = !HasComp<MechComponent>(p.Key);
            var modifier = HasComp<Content.Server._NF.Cargo.Components.IgnoreMarketModifierComponent>(p.Key) ? 1 : multiplier;
            var price = Math.Max(_pricing.GetPrice(p.Key, includeContents),
                _pricing.GetPalletPrice(p.Key, grid, modifier, out _, includeContents));
            return price * p.Value / (TryComp<StackComponent>(p.Key, out var stack) ? Math.Max(1, stack.Count) : 1);
        });
    }
    public bool TakeVoyageBounty(EntityUid station, CargoBountyData bounty)
    {
        if (_economyBounties.Contains((station, bounty.Id)) || !TryComp<StationCargoBountyDatabaseComponent>(station, out var db)) return false;
        var index = db.Bounties.FindIndex(b => b.Id == bounty.Id && b.Instance == bounty.Instance);
        if (index < 0) return false;
        db.Bounties.RemoveAt(index); UpdateBountyConsoles(); return true;
    }
    public void RestoreVoyageBounty(EntityUid station, CargoBountyData bounty)
    {
        if (TryComp<StationCargoBountyDatabaseComponent>(station, out var db) && db.Bounties.All(b => b.Id != bounty.Id))
        { db.Bounties.Add(bounty); UpdateBountyConsoles(); }
    }
    public void CompleteVoyageBounty(EntityUid station, CargoBountyData bounty, string name)
    {
        if (!TryComp<StationCargoBountyDatabaseComponent>(station, out var db)) return;
        db.History.Add(new CargoBountyHistoryData(bounty, CargoBountyHistoryData.BountyResult.Completed, _timing.CurTime, name));
        FillBountyDatabase(station, db);
    }
    public bool PlanVoyageCargo(EntityUid console, CargoBountyPrototype prototype, out Dictionary<EntityUid, int> plan, IReadOnlyDictionary<EntityUid, int>? reserved = null)
    {
        plan = new(); var goods = new HashSet<EntityUid>();
        var mechOrder = IsMechOrder(prototype);
        foreach (var root in TradingPalletItems(console))
        {
            if (HasComp<MechComponent>(root))
            {
                // A labelled hull is reserved for its own pallet delivery.
                if (mechOrder && !TryGetBountyLabel(root, out _, out _))
                    goods.Add(root);
            }
            else if (!mechOrder)
                goods.UnionWith(GetBountyEntities(root));
            if (goods.Count > 2048) return false;
        }
        foreach (var entry in Content.Shared._DeepLagoon.Voyages.VoyageOrderPolicy.Entries(prototype))
        {
            var left = entry.Amount;
            foreach (var uid in goods.OrderBy(u => u.Id))
            {
                if (left <= 0) break;
                if (!Exists(uid) || EntityManager.IsQueuedForDeletion(uid) || !IsValidBountyEntry(uid, entry)) continue;
                if (mechOrder)
                {
                    if (reserved?.ContainsKey(uid) == true) continue;
                    plan.Add(uid, 1);
                    left--;
                    continue;
                }
                if (TryComp<ContainerManagerComponent>(uid, out var cm) &&
                    cm.Containers.Values.Any(c => c.ContainedEntities.Any(e => !HasComp<Content.Shared.Chemistry.Components.SolutionComponent>(e))))
                    continue;
                var units = TryComp<StackComponent>(uid, out var stack) ? stack.Count : 1;
                var take = Math.Min(left, units - plan.GetValueOrDefault(uid) - (reserved?.GetValueOrDefault(uid) ?? 0));
                if (take <= 0) continue;
                plan[uid] = plan.GetValueOrDefault(uid) + take; left -= take;
            }
            if (left > 0) return false;
        }
        return plan.Count > 0;
    }

    private static bool IsMechOrder(CargoBountyPrototype prototype)
        => prototype.ID is "USSPBountyMilitaryMech" or "USSPBountyCivilianMech";
}
