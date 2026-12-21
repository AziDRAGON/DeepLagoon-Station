using System;
using System.Collections.Generic;
using System.Linq;

namespace Content.Server.Database;

public sealed record EconomyPolicy(long HourlyPerPlayer = 20000, decimal ProtectedShare = .40m,
    long ProtectedDaily = 60000, long SmallSale = 8000, decimal LiquidationShare = .15m);
public sealed record EconomyProtectedPayment(Guid User, long At, decimal Amount);
public sealed class EconomyPool
{
    public decimal General { get; set; }
    public decimal Protected { get; set; }
    public decimal Liquidation { get; set; }
    public decimal LiquidationCapacity { get; set; }
}
public sealed record EconomySaleFunding(decimal FullCost, decimal DiscountCost,
    Dictionary<string, (decimal Protected, decimal General, decimal Liquidation)> Uses)
{
    public decimal PaidCost => FullCost + DiscountCost;
    public EconomySaleFunding Limit(decimal amount)
    {
        if (PaidCost <= amount) return this;
        var factor = amount / PaidCost;
        return new(FullCost * factor, DiscountCost * factor,
            Uses.ToDictionary(p => p.Key, p => (p.Value.Protected * factor, p.Value.General * factor, p.Value.Liquidation * factor)));
    }
}
public sealed class EconomyDemand
{
    public double Units { get; set; }
    public long At { get; set; }
    public double Value(long now) => Units * Math.Pow(.5, Math.Clamp(now - At, 0, 604800000L) / 1800000d);
}
public sealed class EconomyFinance
{
    public static readonly IReadOnlyDictionary<string, decimal> Shares = new Dictionary<string, decimal>
    { ["Materials"] = .4m, ["Industry"] = .2m, ["Recovery"] = .2m, ["Gas"] = .1m, ["Food"] = .1m };
    public Dictionary<string, EconomyPool> Pools { get; set; } = new();
    public List<EconomyProtectedPayment> ProtectedPayments { get; set; } = new();
    public Dictionary<string, EconomyDemand> Demand { get; set; } = new();
    public Guid Epoch { get; set; }
    public long LastSample { get; set; }
    public int Active { get; set; }
    public decimal Issued { get; set; }
    public decimal Spent { get; set; }
    public decimal Expired { get; set; }

    public void Sample(Guid epoch, long now, int active, EconomyPolicy policy)
    {
        if (Epoch == epoch && now < LastSample) return;
        if (active is < 0 or > 10000 || policy.HourlyPerPlayer is < 1 or > 1000000 ||
            policy.ProtectedShare is < 0 or > 1 || policy.LiquidationShare < 0 ||
            policy.ProtectedShare + policy.LiquidationShare > 1 || policy.ProtectedDaily < 0 || policy.SmallSale < 0)
            throw new ArgumentException("invalid_economy_policy");
        foreach (var category in Shares.Keys) Pools.TryAdd(category, new());
        var elapsed = now - LastSample;
        if (Epoch == epoch && elapsed is > 0 and <= 60000 && Active > 0 && active > 0)
            foreach (var (category, share) in Shares)
            {
                var pool = Pools[category];
                var rate = policy.HourlyPerPlayer * Math.Min(Active, active) * share;
                var amount = rate * elapsed / 3600000m;
                var generalShare = 1 - policy.ProtectedShare - policy.LiquidationShare;
                var general = Math.Min(pool.General + amount * generalShare, rate * 2 * generalShare);
                var reserved = Math.Min(pool.Protected + amount * policy.ProtectedShare, rate * 2 * policy.ProtectedShare);
                pool.LiquidationCapacity = rate * 2 * policy.LiquidationShare;
                var liquidation = Math.Min(pool.Liquidation + amount * policy.LiquidationShare, pool.LiquidationCapacity);
                Issued += amount;
                Expired += pool.General + pool.Protected + pool.Liquidation + amount - general - reserved - liquidation;
                pool.General = general;
                pool.Protected = reserved;
                pool.Liquidation = liquidation;
            }
        Epoch = epoch;
        LastSample = Math.Max(now, LastSample);
        Active = active;
        ProtectedPayments.RemoveAll(p => p.At <= now - 86400000L);
        foreach (var key in Demand.Where(p => p.Value.Value(now) < .0001).Select(p => p.Key).ToArray()) Demand.Remove(key);
    }

    public bool TrySpend(Guid user, IReadOnlyDictionary<string, long> costs, long payout, long now, EconomyPolicy policy)
    {
        if (costs.Count == 0 || costs.Any(p => p.Value < 0 || !Shares.ContainsKey(p.Key))) return false;
        ProtectedPayments.RemoveAll(p => p.At <= now - 86400000L);
        var remaining = user != Guid.Empty && payout > 0
            ? Math.Max(0, policy.ProtectedDaily - ProtectedPayments.Where(p => p.User == user).Sum(p => p.Amount)) : 0;
        var uses = new List<(EconomyPool Pool, decimal General, decimal Protected)>();
        foreach (var (category, cost) in costs.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            if (!Pools.TryGetValue(category, out var pool)) return false;
            var reserved = Math.Min(cost, Math.Min(remaining, pool.Protected));
            var general = cost - reserved;
            if (pool.General < general) return false;
            uses.Add((pool, general, reserved));
            remaining -= reserved;
        }
        foreach (var use in uses) { use.Pool.General -= use.General; use.Pool.Protected -= use.Protected; }
        var protectedUsed = uses.Sum(u => u.Protected);
        if (protectedUsed > 0) ProtectedPayments.Add(new(user, now, protectedUsed));
        Spent += uses.Sum(u => u.General + u.Protected);
        return true;
    }

    /// <summary>Funds a sale in order: personal protection, normal demand, then a continuously falling liquidation bid.</summary>
    public EconomySaleFunding QuoteSale(Guid user, IReadOnlyDictionary<string, long> costs, long income,
        long now, EconomyPolicy policy)
    {
        if (costs.Any(p => p.Value < 0 || !Shares.ContainsKey(p.Key))) throw new ArgumentException("invalid_sale");
        var remaining = user == Guid.Empty || income <= 0 ? 0 : Math.Max(0, policy.ProtectedDaily -
            ProtectedPayments.Where(p => p.User == user && p.At > now - 86400000L).Sum(p => p.Amount));
        var uses = new Dictionary<string, (decimal, decimal, decimal)>();
        decimal full = 0, discounted = 0;
        foreach (var (category, cost) in costs.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            if (cost == 0) continue;
            var pool = Pools.GetValueOrDefault(category) ?? new();
            var protectedUse = Math.Min(cost, Math.Min(remaining, pool.Protected));
            remaining -= protectedUse;
            var general = Math.Min(cost - protectedUse, pool.General);
            var rest = cost - protectedUse - general;
            // Fixed depth gives the same continuous total bid for one batch or many subdivisions.
            var liquidation = rest <= 0 || pool.LiquidationCapacity <= 0 ? 0 :
                pool.Liquidation * (1m - (decimal)Math.Exp(-(double)(.25m * rest / pool.LiquidationCapacity)));
            uses[category] = (protectedUse, general, liquidation);
            full += protectedUse + general; discounted += liquidation;
        }
        return new(full, discounted, uses);
    }

    public void CommitSale(Guid user, EconomySaleFunding quote, long now)
    {
        foreach (var (category, use) in quote.Uses)
            if (!Pools.TryGetValue(category, out var pool) || use.Protected < 0 || use.General < 0 || use.Liquidation < 0 ||
                pool.Protected < use.Protected || pool.General < use.General || pool.Liquidation < use.Liquidation)
                throw new InvalidOperationException("sale_quote_changed");
        decimal protectedUsed = 0;
        foreach (var (category, use) in quote.Uses)
        {
            var pool = Pools[category];
            pool.Protected -= use.Protected; pool.General -= use.General; pool.Liquidation -= use.Liquidation;
            protectedUsed += use.Protected;
        }
        if (protectedUsed > 0) ProtectedPayments.Add(new(user, now, protectedUsed));
        Spent += quote.PaidCost;
    }

    public void Purchase(string key, long units, long now)
    {
        if (string.IsNullOrWhiteSpace(key) || key.Length > 160 || units is < 1 or > 1000000) return;
        if (!Demand.TryGetValue(key, out var pressure)) Demand[key] = pressure = new() { At = now };
        pressure.Units = Math.Min(20, pressure.Value(now) + units);
        pressure.At = now;
    }
    public double DemandFactor(string key, long now) => 1 + Math.Clamp(Demand.GetValueOrDefault(key)?.Value(now) ?? 0, 0, 20) * .02;
}

public sealed record EconomyAccount(int Profile, int Slot, long Bank, string Character, EconomyFinance Finance,
    Dictionary<string, double> MaterialFactors);
public sealed record EconomyPublic(EconomyFinance Finance, Dictionary<string, double> MaterialFactors);
public sealed record EconomyProcurement(Guid Operation, Guid User, int Profile, long Payout, long Principal,
    Dictionary<string, long> Costs, RecoveryRemoval? Recovery, bool WaitForFunding = false, bool AllowProtected = true,
    long QuotaPayout = -1)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool FlexibleSale { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public long? MinimumFunding { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public int Round { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public long GuaranteedPayout { get; init; }
}
public sealed record EconomyPayment(Guid Operation, bool Applied, bool Accepted, long Bank, string Reason)
{
    public decimal PaidCost { get; init; }
    public decimal FullCost { get; init; }
    public decimal DiscountCost { get; init; }
}
public sealed record EconomyPurchase(string Key, long Units);

public sealed record TradeCriteria(int MinimumCondition = 100, int MinimumCharge = 0, int StackUnits = 1);
public sealed record TradeItem(string Prototype, string Name, string Snapshot, int Condition, int Charge,
    int StackUnits, Dictionary<string, double> Materials)
{
    // Omit missing legacy metadata so old request fingerprints remain stable.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? HasBattery { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool Splittable { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public Guid SavedRun { get; init; }
}
public sealed class TradeOffer
{
    public Guid Id { get; set; }
    public Guid User { get; set; }
    public int Profile { get; set; }
    public string Character { get; set; } = "";
    public bool BuyOrder { get; set; }
    public string Prototype { get; set; } = "";
    public string ItemName { get; set; } = "";
    public string Description { get; set; } = "";
    public string Currency { get; set; } = "spessos";
    public string WalletAddress { get; set; } = "";
    public long Price { get; set; }
    public int Remaining { get; set; }
    public TradeCriteria Criteria { get; set; } = new();
    public bool? HasBattery { get; set; }
    public long Escrow { get; set; }
    public long Created { get; set; }
    public long Expires { get; set; }
    public bool Closed { get; set; }
    public bool Orphaned { get; set; }
    public string ClosureReason { get; set; } = "";
    public bool Splittable { get; set; }
    public long OriginalPrice { get; set; }
    public int OriginalUnits { get; set; }
}
public sealed class TradeDelivery
{
    public Guid Id { get; set; }
    public Guid User { get; set; }
    public int Profile { get; set; }
    public string Prototype { get; set; } = "";
    public string Name { get; set; } = "";
    public string Snapshot { get; set; } = "";
    [System.Text.Json.Serialization.JsonIgnore]
    public Guid SavedRun { get; set; }
    public Guid Lease { get; set; }
    public long LeaseUntil { get; set; }
    public bool Delivered { get; set; }
    public bool SplitStack { get; set; }
    public int StackUnits { get; set; }
}
public sealed record TradeCreate(Guid Operation, Guid User, int Profile, bool BuyOrder, string Prototype,
    string Name, string Description, int Quantity, long Price, TradeCriteria Criteria, TradeItem? Item, RecoveryRemoval? Recovery)
{
    // Preserve fingerprints of transactions queued before round-scoped listings were introduced.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public Guid Cycle { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public string? Currency { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public string? WalletAddress { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public Guid? WalletVersion { get; init; }
}

public sealed class TradeCycle
{
    public Guid Id { get; set; }
    public bool Closed { get; set; }
    // Missing on cycles closed before unclaimed deliveries began expiring.
    public bool DiscardUnclaimed { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool PendingSettlement { get; set; }
}
public sealed record TradeDeal(Guid Operation, Guid User, int Profile, Guid Offer, TradeItem? Item, RecoveryRemoval? Recovery)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public long? ExpectedPrice { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public int? ExpectedUnits { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public string? Currency { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public string? WalletAddress { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public Guid? WalletVersion { get; init; }
}
public sealed record TradeResult(Guid Operation, bool Applied, long Bank, Guid Offer, Guid? Delivery = null,
    Guid? Counterparty = null, int CounterpartySlot = -1, string? TradedPrototype = null, long Price = 0,
    Dictionary<string, double>? Materials = null)
{
    public string Currency { get; init; } = "spessos";
}
public sealed record TradeBoard(TradeOffer[] Offers, TradeDelivery[] Deliveries, long Bank, int Profile);
