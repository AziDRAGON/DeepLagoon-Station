using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;

namespace Content.Server.Database;

public enum RecoveryLocation { Carried, Loose, Destroyed, Persistent, Issued }

/// <summary>Versioned entity state. Entity IDs are serialization-local; Identity is authoritative.</summary>
public sealed record RecoveryAsset(
    Guid Identity, long Revision, Guid User, int Profile, int YamlId, string Prototype,
    RecoveryLocation Location, Guid? Parent, string[] BodyPath, string Data,
    string Kind = "item", int Amount = 0, Guid Purchase = default, Guid? ContainerStore = null, bool Insured = true);

public sealed record RecoveryPurchase(Guid Identity, Guid User, int Profile, long Amount,
    Guid[] Products, string State = "paid", Guid BankTransaction = default, bool Insured = true);

public sealed record RecoveryRun(Guid Identity, string State, DateTime Heartbeat, int Round = 0, bool HasPersonalStorage = false,
    bool HasPendingDeliveries = false, bool HasManualReview = false, bool RoundCompleted = false, bool WasCrash = false);
public sealed record RecoveryDelivery(Guid User, int Profile, Guid[] Assets, bool Published = false, bool? External = null,
    Guid[]? ExternalAssets = null);
public sealed record RecoveryIncident(RecoveryRun Run, RecoveryAsset[] Assets, RecoveryPurchase[] Purchases, bool TransactionsOnly = false,
    Guid[]? ExternalAssets = null);
public sealed record ManualRecoveryRequest(int SourceRound, bool Archive, RecoveryAsset[] Assets, Guid[] Refunds, string Actor,
    Guid[]? ReplacementControls = null);
public sealed class ManualRecoveryConflictException(Guid[] identities)
    : InvalidOperationException("Имущество уже зарегистрировано в текущем раунде.")
{
    public Guid[] Identities { get; } = identities;
}
public sealed record RecoveryProfileOwner(Guid User, int Profile);
public sealed record RecoveryBoot(RecoveryIncident[] Incidents, RecoveryProfileOwner[]? Profiles = null,
    RecoveryRun[]? CrashedRuns = null, RecoveryShipModel[]? CrashedShips = null);
public sealed record RecoveryClaim(long Balance, RecoveryAsset[] Assets);
public sealed record RecoveryPayment(string Scope, Guid Run, Guid[] Products, long Total, Guid User, int Profile, long[]? UnitPrices = null, bool Insured = true);
public sealed record RecoveryRemoval(string Scope, Guid Run, Guid[] Items);
public sealed record RecoveryExternal(string Scope, Guid Run, RecoveryAsset[] Assets);

/// <summary>
/// Uses the existing transactional JSON-record table, with a disjoint namespace. No local files or
/// Discord delivery acknowledgements participate in recovery. Callers serialize writes through one worker.
/// </summary>
public static class CrashRecoveryOperations
{
    public static async Task<bool> CanReassignProfile(ServerDbContext db, Guid user, int sourceProfile, int destinationProfile,
        CancellationToken cancel = default) => destinationProfile > 0 && sourceProfile != destinationProfile &&
        await db.Profile.AnyAsync(profile => profile.Id == destinationProfile && profile.Preference.UserId == user, cancel) &&
        !await db.Profile.AnyAsync(profile => profile.Id == sourceProfile && profile.Preference.UserId == user, cancel);
    public const string DefaultItemSnapshot = "uid: 1\ncomponents: []\n";
    public static async Task ImportExternal(ServerDbContext db, RecoveryExternal delivery, Guid user, int profile, CancellationToken cancel)
    {
        if (delivery.Assets.Length is < 1 or > PersonalStorageOperations.MaximumEntities || delivery.Assets.Any(a => a.User != user || a.Profile != profile ||
            a.Identity == Guid.Empty || a.Location != RecoveryLocation.Carried || a.Data.Length == 0))
            throw new InvalidOperationException("invalid_external_delivery");
        var run = await db.LagoonEconomyRecords.SingleAsync(r => r.Id == RunKey(delivery.Scope, delivery.Run), cancel);
        if (Read<RecoveryRun>(run).State != "open") throw new InvalidOperationException("recovery_closed");
        foreach (var asset in delivery.Assets) db.LagoonEconomyRecords.Add(Row(AssetKey(delivery.Scope, delivery.Run, asset.Identity), user, asset));
        await RegisterPendingDelivery(db, delivery.Scope, delivery.Run, delivery.Assets[0].Identity, user, profile,
            delivery.Assets.Select(asset => asset.Identity).ToArray(), cancel);
    }
    public static string Prefix(string scope)
    {
        if (string.IsNullOrWhiteSpace(scope) || scope.Length > 48 || scope.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_'))
            throw new ArgumentException("Recovery scope must be 1–48 ASCII letters, digits, '-' or '_'.", nameof(scope));
        return "crash-v1:" + scope + ":";
    }

    private static string RunKey(string scope, Guid run) => Prefix(scope) + "run:" + run.ToString("N");
    private static string AssetKey(string scope, Guid run, Guid item) => Prefix(scope) + run.ToString("N") + ":a:" + item.ToString("N");
    private static string PurchaseKey(string scope, Guid run, Guid purchase) => Prefix(scope) + run.ToString("N") + ":p:" + purchase.ToString("N");
    private static T Read<T>(LagoonEconomyRecord row) => JsonSerializer.Deserialize<T>(row.Data) ?? throw new InvalidOperationException("Invalid recovery record: " + row.Id);
    private static LagoonEconomyRecord Row<T>(string key, Guid user, T value) => new() { Id = key, UserId = user, Data = JsonSerializer.Serialize(value) };

    public static RecoveryAsset[] Normalize(RecoveryAsset[] assets)
    {
        var byId = assets.ToDictionary(a => a.Identity);
        return assets.Select(asset =>
        {
            var root = asset;
            var seen = new HashSet<Guid> { asset.Identity };
            while (root.Parent is { } parent && byId.TryGetValue(parent, out var next))
            {
                if (!seen.Add(parent)) throw new InvalidOperationException("Cycle in recovery containment.");
                root = next;
            }
            if (root.Identity == asset.Identity || asset.Location is RecoveryLocation.Destroyed or RecoveryLocation.Persistent or RecoveryLocation.Issued) return asset;
            return asset with { User = root.User, Profile = root.Profile, Location = root.Location };
        }).ToArray();
    }

    public static void RecordPayment(ServerDbContext db, RecoveryPayment payment, Guid user, Profile profile, Guid transaction)
    {
        if (payment.User != user || payment.Profile != 0 && payment.Profile != profile.Id || payment.Total <= 0 || payment.Products.Length is < 1 or > 8192)
            throw new InvalidOperationException("Invalid recovery purchase attribution.");
        if (payment.UnitPrices != null && (payment.UnitPrices.Length != payment.Products.Length || payment.UnitPrices.Any(p => p < 0) || payment.UnitPrices.Sum(p => (long)p) != payment.Total))
            throw new InvalidOperationException("Recovery purchase allocation must equal the actual payment.");
        for (var i = 0; i < payment.Products.Length; i++)
        {
            var amount = payment.UnitPrices?[i] ?? payment.Total / payment.Products.Length + (i < payment.Total % payment.Products.Length ? 1 : 0);
            if (amount == 0) continue;
            var id = payment.Products[i];
            db.LagoonEconomyRecords.Add(Row(PurchaseKey(payment.Scope, payment.Run, id), user,
                new RecoveryPurchase(id, user, profile.Id, amount, [id], BankTransaction: transaction, Insured: payment.Insured)));
        }
    }

    public static async Task RemoveInTransaction(ServerDbContext db, RecoveryRemoval removal, CancellationToken cancel)
    {
        var keys = removal.Items.Select(id => AssetKey(removal.Scope, removal.Run, id)).ToArray();
        var rows = await db.LagoonEconomyRecords.Where(r => keys.Contains(r.Id)).ToListAsync(cancel);
        foreach (var row in rows)
        {
            var asset = Read<RecoveryAsset>(row);
            row.Data = JsonSerializer.Serialize(asset with { Location = RecoveryLocation.Destroyed, Revision = long.MaxValue });
        }
        // Tombstones also cover stacks first registered immediately before depositing, whose first
        // background snapshot has not committed yet.
        foreach (var key in keys.Except(rows.Select(r => r.Id)))
        {
            var id = Guid.ParseExact(key[(key.LastIndexOf(':') + 1)..], "N");
            db.LagoonEconomyRecords.Add(Row(key, Guid.Empty, new RecoveryAsset(id, long.MaxValue, Guid.Empty, 0, 0, "",
                RecoveryLocation.Destroyed, null, [], "")));
        }
    }

    public static async Task<RecoveryBoot> Boot(ServerDbContext db, string scope, Guid run, DateTime now, CancellationToken cancel = default,
        bool insurance = true)
    {
        var prefix = Prefix(scope) + "run:";
        await using var tx = await db.Database.BeginTransactionAsync(cancel);
        // Serialize boot lease discovery across processes, before discovering the current run keys.
        var leaseKey = Prefix(scope) + "lease";
        if (!await db.LagoonEconomyRecords.AnyAsync(r => r.Id == leaseKey, cancel))
        {
            db.LagoonEconomyRecords.Add(Row(leaseKey, Guid.Empty, 1));
            await db.SaveChangesAsync(cancel);
        }
        await db.LagoonEconomyRecords.Where(r => r.Id == leaseKey)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.UserId, r => r.UserId), cancel);
        var runKeys = await db.LagoonEconomyRecords.Where(r => r.Id.StartsWith(prefix)).Select(r => r.Id).ToListAsync(cancel);
        var rows = new List<LagoonEconomyRecord>();
        foreach (var key in runKeys.OrderBy(k => k, StringComparer.Ordinal))
        {
            await db.LagoonEconomyRecords.Where(r => r.Id == key)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.UserId, r => r.UserId), cancel);
            var locked = await db.LagoonEconomyRecords.SingleAsync(r => r.Id == key, cancel);
            await db.Entry(locked).ReloadAsync(cancel);
            rows.Add(locked);
        }
        var incidents = new List<RecoveryIncident>();
        foreach (var row in rows)
        {
            var previous = Read<RecoveryRun>(row);
            if (previous.Identity == run)
                continue;
            if (previous.State == "manual-review") continue;
            if (previous.State == "open" && now - previous.Heartbeat < TimeSpan.FromSeconds(30))
                throw new InvalidOperationException("The previous recovery writer still holds its 30-second lease.");
            if (!insurance && !previous.RoundCompleted)
            {
                // Warehouse consumption and physical publication are separate steps. Complete only
                // unpublished external transactions; ordinary carried gear and refunds remain untouched.
                if (previous.State == "open") previous = previous with { State = "crashed", WasCrash = previous.Round > 0 && !previous.RoundCompleted };
                if (previous.HasPendingDeliveries)
                {
                    var deliveries = await db.LagoonEconomyRecords.AsNoTracking()
                        .Where(record => record.Id.StartsWith(DeliveryPrefix(scope, previous.Identity))).ToListAsync(cancel);
                    var pendingKeys = deliveries.SelectMany(UnpublishedExternalAssets).Distinct()
                        .Select(id => AssetKey(scope, previous.Identity, id)).ToArray();
                    var pendingRows = await db.LagoonEconomyRecords.AsNoTracking()
                        .Where(record => pendingKeys.Contains(record.Id)).ToListAsync(cancel);
                    var pendingAssets = Normalize(pendingRows.Select(Read<RecoveryAsset>).ToArray());
                    if (pendingAssets.Any(asset => asset.Location == RecoveryLocation.Carried))
                    {
                        if (previous.State is "closed" or "settled") previous = previous with { State = "delivery-pending" };
                        incidents.Add(new(previous, pendingAssets, [], TransactionsOnly: true));
                    }
                }
                row.Data = JsonSerializer.Serialize(previous);
                continue;
            }
            if (previous.State is "closed" or "settled" or "delivery-pending")
            {
                if (previous.HasPendingDeliveries)
                {
                    var deliveries = await db.LagoonEconomyRecords.AsNoTracking()
                        .Where(record => record.Id.StartsWith(DeliveryPrefix(scope, previous.Identity))).ToListAsync(cancel);
                    var pendingDeliveries = deliveries.Select(Read<RecoveryDelivery>).Where(delivery => !delivery.Published).ToArray();
                    var pendingKeys = pendingDeliveries
                        .SelectMany(delivery => delivery.Assets).Distinct().Select(id => AssetKey(scope, previous.Identity, id)).ToArray();
                    if (pendingKeys.Length > 0)
                    {
                        var pendingRows = await db.LagoonEconomyRecords.AsNoTracking().Where(record => pendingKeys.Contains(record.Id)).ToListAsync(cancel);
                        var pendingAssets = Normalize(pendingRows.Select(Read<RecoveryAsset>).ToArray());
                        if (pendingAssets.Any(asset => asset.Location == RecoveryLocation.Carried))
                        {
                            previous = previous with { State = "delivery-pending" };
                            row.Data = JsonSerializer.Serialize(previous);
                            incidents.Add(new(previous, pendingAssets, [], ExternalAssets: deliveries.SelectMany(UnpublishedExternalAssets).Distinct().ToArray()));
                            continue;
                        }
                    }
                    if (pendingDeliveries.Any(delivery => delivery.Profile == 0) && previous.HasPersonalStorage)
                    {
                        previous = previous with { State = "delivery-pending" };
                        row.Data = JsonSerializer.Serialize(previous);
                        incidents.Add(new(previous, [], []));
                        continue;
                    }
                }
                if (now - previous.Heartbeat > TimeSpan.FromDays(7))
                {
                    var expired = Prefix(scope) + previous.Identity.ToString("N") + ":";
                    await db.LagoonEconomyRecords.Where(r => r.Id.StartsWith(expired)).ExecuteDeleteAsync(cancel);
                    db.LagoonEconomyRecords.Remove(row);
                }
                continue;
            }
            previous = previous with { State = "crashed", WasCrash = previous.Round > 0 && !previous.RoundCompleted };
            row.Data = JsonSerializer.Serialize(previous);
            var dataPrefix = Prefix(scope) + previous.Identity.ToString("N") + ":";
            var data = await db.LagoonEconomyRecords.AsNoTracking().Where(r => r.Id.StartsWith(dataPrefix)).ToListAsync(cancel);
            var rawAssets = data.Where(r => r.Id.Contains(":a:")).Select(Read<RecoveryAsset>).ToArray();
            var unpublished = data.Where(r => r.Id.Contains(":d:")).Select(Read<RecoveryDelivery>)
                .Where(delivery => !delivery.Published).SelectMany(delivery => delivery.Assets).ToHashSet();
            rawAssets = rawAssets.Select(asset => !asset.Insured && !unpublished.Contains(asset.Identity)
                ? asset with { Location = RecoveryLocation.Issued } : asset).ToArray();
            var rawPurchases = data.Where(r => r.Id.Contains(":p:")).Select(Read<RecoveryPurchase>).ToArray();
            var boxIds = rawAssets.Where(a => a.ContainerStore != null).Select(a => a.ContainerStore!.Value)
                .Concat(rawPurchases.SelectMany(p => p.Products)).Distinct().ToArray();
            var boxes = boxIds.Length == 0 ? new Dictionary<Guid, bool>() : await db.WayfarerSafetyDepositBox.AsNoTracking()
                .Where(b => boxIds.Contains(b.BoxId)).ToDictionaryAsync(b => b.BoxId, b => b.LastWithdrawn == null, cancel);
            rawAssets = rawAssets.Select(a => a.ContainerStore is { } id
                ? !boxes.ContainsKey(id) ? a with { Location = RecoveryLocation.Destroyed }
                    : boxes[id] ? a with { Location = RecoveryLocation.Persistent } : a : a).ToArray();
            foreach (var product in rawPurchases.SelectMany(p => p.Products).Where(id => boxes.ContainsKey(id) && rawAssets.All(a => a.Identity != id)))
                rawAssets = rawAssets.Append(new RecoveryAsset(product, 0, Guid.Empty, 0, 0, "", RecoveryLocation.Persistent, null, [], "", "persistent-box")).ToArray();
            // Issued tombstones still prevent refunds of already restored purchases.
            // Consumers select Carried assets for materialization independently.
            var assets = Normalize(rawAssets);
            if (assets.Any(asset => asset.Location == RecoveryLocation.Carried && asset.Kind == "item" &&
                asset.Prototype.Length == 0 && asset.Data.Length == 0))
            {
                previous = previous with { HasManualReview = true };
                row.Data = JsonSerializer.Serialize(previous);
            }
            var purchases = rawPurchases;
            if (!previous.HasPersonalStorage && !assets.Any(a => a.Location == RecoveryLocation.Carried) && !purchases.Any(p => Refundable(p, assets)))
            {
                row.Data = JsonSerializer.Serialize(previous with { State = previous.HasManualReview ? "manual-review" : "settled" });
                continue;
            }
            incidents.Add(new(previous, assets, purchases, ExternalAssets: data.Where(r => r.Id.Contains(":d:"))
                .SelectMany(UnpublishedExternalAssets).Distinct().ToArray()));
        }
        if (!rows.Any(r => Read<RecoveryRun>(r).Identity == run))
            db.LagoonEconomyRecords.Add(Row(RunKey(scope, run), Guid.Empty, new RecoveryRun(run, "open", now)));
        await db.SaveChangesAsync(cancel);
        await tx.CommitAsync(cancel);
        var profileIds = incidents.SelectMany(incident => incident.Assets.Select(asset => asset.Profile)
            .Concat(incident.Purchases.Select(purchase => purchase.Profile))).Where(id => id > 0).Distinct().ToArray();
        var profiles = await db.Profile.AsNoTracking().Where(profile => profileIds.Contains(profile.Id))
            .Select(profile => new RecoveryProfileOwner(profile.Preference.UserId, profile.Id)).ToArrayAsync(cancel);
        // Ship compensation needs the durable crash fact even if item recovery has already
        // settled that run. Merely seeing a previous process or an unpublished delivery is not proof.
        var crashes = rows.Select(Read<RecoveryRun>)
            .Where(state => state.Round > 0 && !state.RoundCompleted && (state.WasCrash || state.State == "crashed"))
            .OrderBy(state => state.Round).ToArray();
        var ships = await PersonalStorageOperations.ReadCrashedShipModels(db, scope, crashes.Select(state => state.Identity).ToArray(), cancel);
        return new(incidents.ToArray(), profiles, crashes, ships);
    }

    public static bool Refundable(RecoveryPurchase purchase, RecoveryAsset[] assets)
        => purchase.Insured && purchase.State == "paid" && purchase.Amount > 0
            && !assets.Any(a => a.Purchase == purchase.Identity && a.Location != RecoveryLocation.Loose)
            && purchase.Products.All(id => !assets.Any(a => a.Identity == id && a.Location != RecoveryLocation.Loose));

    public static async Task Write(ServerDbContext db, string scope, Guid run, RecoveryAsset[] assets,
        RecoveryPurchase[] purchases, DateTime now, CancellationToken cancel = default, int round = 0)
    {
        if (assets.Length > 64 || purchases.Length > 64)
            throw new ArgumentException("Recovery writes must be bounded.");
        await using var tx = await db.Database.BeginTransactionAsync(cancel);
        var runKey = RunKey(scope, run);
        await db.LagoonEconomyRecords.Where(r => r.Id == runKey)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.UserId, r => r.UserId), cancel);
        var head = await db.LagoonEconomyRecords.SingleAsync(r => r.Id == RunKey(scope, run), cancel);
        await db.Entry(head).ReloadAsync(cancel);
        var state = Read<RecoveryRun>(head);
        if (state.State != "open")
            throw new InvalidOperationException("A closed recovery round cannot accept writes.");
        head.Data = JsonSerializer.Serialize(state with { Heartbeat = now, Round = state.Round > 0 ? state.Round : Math.Max(0, round) });
        var keys = assets.Select(a => AssetKey(scope, run, a.Identity))
            .Concat(purchases.Select(p => PurchaseKey(scope, run, p.Identity))).ToArray();
        var existing = await db.LagoonEconomyRecords.Where(r => keys.Contains(r.Id)).ToDictionaryAsync(r => r.Id, cancel);
        foreach (var asset in assets)
        {
            var key = AssetKey(scope, run, asset.Identity);
            if (existing.TryGetValue(key, out var row))
            {
                var old = Read<RecoveryAsset>(row);
                if (old.Revision >= asset.Revision)
                    continue;
                // A location-only mutation must not erase the last good component snapshot.
                row.UserId = asset.User;
                row.Data = JsonSerializer.Serialize(asset.Data.Length == 0 ? asset with { Data = old.Data, Prototype = old.Prototype, YamlId = old.YamlId } : asset);
            }
            else db.LagoonEconomyRecords.Add(Row(key, asset.User, asset));
        }
        foreach (var purchase in purchases)
        {
            var key = PurchaseKey(scope, run, purchase.Identity);
            if (existing.TryGetValue(key, out var row)) row.Data = JsonSerializer.Serialize(purchase);
            else db.LagoonEconomyRecords.Add(Row(key, purchase.User, purchase));
        }
        await db.SaveChangesAsync(cancel);
        await tx.CommitAsync(cancel);
    }

    public static async Task Close(ServerDbContext db, string scope, Guid run, DateTime now, CancellationToken cancel = default,
        bool endRound = false)
    {
        await using var tx = await db.Database.BeginTransactionAsync(cancel);
        var key = RunKey(scope, run);
        var rounds = new List<LagoonEconomyRecord>();
        if (endRound)
        {
            // Match Boot's lease and run-key ordering; claims also lock their run keys in this order.
            var leaseKey = Prefix(scope) + "lease";
            await db.LagoonEconomyRecords.Where(r => r.Id == leaseKey)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.UserId, r => r.UserId), cancel);
            var prefix = Prefix(scope) + "run:";
            var keys = await db.LagoonEconomyRecords.Where(r => r.Id.StartsWith(prefix)).Select(r => r.Id).ToListAsync(cancel);
            foreach (var roundKey in keys.OrderBy(k => k, StringComparer.Ordinal))
            {
                await db.LagoonEconomyRecords.Where(r => r.Id == roundKey)
                    .ExecuteUpdateAsync(s => s.SetProperty(r => r.UserId, r => r.UserId), cancel);
                var round = await db.LagoonEconomyRecords.SingleAsync(r => r.Id == roundKey, cancel);
                await db.Entry(round).ReloadAsync(cancel);
                rounds.Add(round);
            }
        }
        await db.LagoonEconomyRecords.Where(r => r.Id == key)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.UserId, r => r.UserId), cancel);
        var row = await db.LagoonEconomyRecords.SingleOrDefaultAsync(r => r.Id == key, cancel);
        if (row == null) return;
        await db.Entry(row).ReloadAsync(cancel);
        var state = Read<RecoveryRun>(row);
        // A stale process whose lease was taken over cannot close the replacement process's epoch.
        if (endRound)
        {
            if (state.RoundCompleted || state.State is not ("open" or "closed") ||
                rounds.Any(round => round.Id != key && Read<RecoveryRun>(round).State == "open")) return;
            // A completed round expires every outstanding incident, including offline owners and
            // unpublished deliveries. Keep snapshots for the usual retention period, not for reissue.
            foreach (var round in rounds)
            {
                var previous = Read<RecoveryRun>(round);
                if (previous.RoundCompleted) continue; // Do not renew historical snapshots' retention every round.
                round.Data = JsonSerializer.Serialize(previous with
                {
                    State = "closed", Heartbeat = now, HasPendingDeliveries = false,
                    HasManualReview = false, RoundCompleted = true,
                });
            }
        }
        else
        {
            if (state.State != "open") return;
            row.Data = JsonSerializer.Serialize(state with { State = "closed", Heartbeat = now });
        }
        if (state.State == "open") await PersonalStorageOperations.EndNormalRound(db, scope, cancel);
        await db.SaveChangesAsync(cancel);
        await tx.CommitAsync(cancel);
    }

    public static async Task<int?> ProfileId(ServerDbContext db, Guid user, int slot, CancellationToken cancel = default)
        => await db.Profile.Where(p => p.Preference.UserId == user && p.Slot == slot).Select(p => (int?)p.Id).SingleOrDefaultAsync(cancel);

    public static async Task<RecoveryIncident> ReadIncident(ServerDbContext db, string scope, Guid run, CancellationToken cancel = default)
    {
        var key = RunKey(scope, run);
        var head = await db.LagoonEconomyRecords.AsNoTracking().SingleAsync(r => r.Id == key, cancel);
        var prefix = Prefix(scope) + run.ToString("N") + ":";
        var records = await db.LagoonEconomyRecords.AsNoTracking().Where(r => r.Id.StartsWith(prefix)).ToListAsync(cancel);
        return new(Read<RecoveryRun>(head), records.Where(r => r.Id.Contains(":a:")).Select(Read<RecoveryAsset>).ToArray(),
            records.Where(r => r.Id.Contains(":p:")).Select(Read<RecoveryPurchase>).ToArray());
    }

    private static string ManualKey(string scope, int round, Guid user, int profile)
        => $"{Prefix(scope)}manual:{round}:{user:N}:{profile}";

    public static async Task<int[]> IssuedProfiles(ServerDbContext db, string scope, int round, Guid user)
    {
        var prefix = $"{Prefix(scope)}manual:{round}:{user:N}:";
        var keys = await db.LagoonEconomyRecords.AsNoTracking().Where(r => r.Id.StartsWith(prefix)).Select(r => r.Id).ToArrayAsync();
        return keys.Select(k => int.Parse(k.AsSpan(prefix.Length), System.Globalization.CultureInfo.InvariantCulture)).ToArray();
    }

    public static async Task<Guid[]> ExistingAssets(ServerDbContext db, string scope, Guid run, Guid[] identities,
        CancellationToken cancel = default)
    {
        if (identities.Length == 0) return [];
        var targetKeys = identities.Select(id => AssetKey(scope, run, id)).ToArray();
        var keys = await db.LagoonEconomyRecords.AsNoTracking().Where(r => targetKeys.Contains(r.Id))
            .Select(r => r.Id).ToArrayAsync(cancel);
        return Array.ConvertAll(keys, key => Guid.ParseExact(key.AsSpan(key.Length - 32), "N"));
    }

    /// <summary>Transfer entitlements before materialization. A second crash recovers from the new run.</summary>
    public static async Task<RecoveryClaim> Claim(ServerDbContext db, string scope, Guid incident, Guid destination,
        Guid user, int profile, Guid[] assets, Guid[] refunds, CancellationToken cancel = default, int round = 0, int destinationProfile = 0,
        Guid[]? defaultItems = null, bool external = false, ManualRecoveryRequest? manual = null)
    {
        await using var tx = await db.Database.BeginTransactionAsync(cancel);
        foreach (var key in new[] { RunKey(scope, incident), RunKey(scope, destination) }.Distinct().OrderBy(k => k, StringComparer.Ordinal))
            await db.LagoonEconomyRecords.Where(r => r.Id == key)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.UserId, r => r.UserId), cancel);
        await AccountCurrencyOperations.LockAccount(db, user, cancel);
        var targetProfile = destinationProfile > 0 ? destinationProfile : profile;
        var character = await db.Profile.SingleAsync(p => p.Id == targetProfile && p.Preference.UserId == user, cancel);
        if (manual == null && targetProfile != profile && await db.Profile.AnyAsync(p => p.Id == profile && p.Preference.UserId == user, cancel))
            throw new InvalidOperationException("An existing character's recovery cannot be reassigned.");
        var archive = manual?.Archive == true;
        var runRow = await db.LagoonEconomyRecords.SingleOrDefaultAsync(r => r.Id == RunKey(scope, incident), cancel);
        if (runRow != null) await db.Entry(runRow).ReloadAsync(cancel);
        var source = runRow == null ? null : Read<RecoveryRun>(runRow);
        if (!archive && source?.State is not ("crashed" or "delivery-pending"))
            throw new InvalidOperationException("Only crashed rounds or unpublished deliveries can be recovered.");
        if (manual != null)
        {
            if (manual.SourceRound <= 0 || manual.SourceRound >= round || incident == destination || profile <= 0 ||
                assets.Length == 0 && refunds.Length == 0 ||
                (archive && (scope != "main" || manual.SourceRound != 236 || refunds.Length != 0 || source?.State == "open")) ||
                (!archive && (source!.Round != manual.SourceRound || source.RoundCompleted)) ||
                manual.Assets.Any(a => a.Profile != profile || a.User != user || a.Location != RecoveryLocation.Carried ||
                    a.Kind is not ("item" or "research") || !a.Insured))
                throw new InvalidOperationException("Недопустимый источник компенсации.");
            var key = ManualKey(scope, manual.SourceRound, user, profile);
            if (await db.LagoonEconomyRecords.AnyAsync(r => r.Id == key, cancel))
                throw new InvalidOperationException("Компенсация уже выдана.");
            db.LagoonEconomyRecords.Add(Row(key, user, new { incident, destination, round, targetProfile, manual.Actor, time = DateTime.UtcNow }));
        }
        var targetRun = await db.LagoonEconomyRecords.SingleAsync(r => r.Id == RunKey(scope, destination), cancel);
        await db.Entry(targetRun).ReloadAsync(cancel);
        if (Read<RecoveryRun>(targetRun).State != "open") throw new InvalidOperationException("Recovery destination is not open.");
        var candidates = manual?.ReplacementControls is { Length: > 0 } controls ? assets.Concat(controls).ToArray() : assets;
        var existingTargets = await ExistingAssets(db, scope, destination, candidates, cancel);
        if (manual != null && existingTargets.Length != 0)
            throw new ManualRecoveryConflictException(existingTargets);
        var existing = existingTargets.ToHashSet();
        var claimed = new List<RecoveryAsset>();
        var assetPrefix = Prefix(scope) + incident.ToString("N") + ":a:";
        List<LagoonEconomyRecord> assetRows;
        if (archive)
            assetRows = []; // The live journal may already have expired. Never mix it into the frozen archive.
        else if (refunds.Length > 0)
            assetRows = await db.LagoonEconomyRecords.Where(r => r.Id.StartsWith(assetPrefix)).ToListAsync(cancel);
        else
        {
            // Ownership normalization only follows ancestors. Ordinary item delivery must not
            // download every unrelated/destroyed snapshot of a multi-day round for each player.
            var requested = assets.Distinct().Select(id => AssetKey(scope, incident, id)).ToArray();
            assetRows = await db.LagoonEconomyRecords.Where(record => requested.Contains(record.Id)).ToListAsync(cancel);
            var visited = assetRows.Select(record => Read<RecoveryAsset>(record).Identity).ToHashSet();
            var missing = assetRows.Select(Read<RecoveryAsset>).Where(asset => asset.Parent != null).Select(asset => asset.Parent!.Value).Where(id => !visited.Contains(id)).Distinct().ToArray();
            while (missing.Length > 0)
            {
                foreach (var id in missing) visited.Add(id);
                var parents = missing.Select(id => AssetKey(scope, incident, id)).ToArray();
                var ancestors = await db.LagoonEconomyRecords.Where(record => parents.Contains(record.Id)).ToListAsync(cancel);
                assetRows.AddRange(ancestors);
                missing = ancestors.Select(Read<RecoveryAsset>).Where(asset => asset.Parent != null).Select(asset => asset.Parent!.Value).Where(id => !visited.Contains(id)).Distinct().ToArray();
            }
        }
        var effective = Normalize(assetRows.Select(Read<RecoveryAsset>).ToArray()).ToDictionary(a => a.Identity);
        var archivedAssets = archive ? manual!.Assets.ToDictionary(a => a.Identity) : null;
        var sourceRows = assetRows.ToDictionary(row => row.Id);
        var selectedAssets = assets.ToHashSet();
        foreach (var id in selectedAssets)
        {
            if (!archive && !sourceRows.ContainsKey(AssetKey(scope, incident, id)))
                throw new InvalidOperationException("Missing source snapshot.");
            var row = archive ? null : sourceRows[AssetKey(scope, incident, id)];
            var asset = archivedAssets?[id] ?? effective[id];
            if (asset.User != user || asset.Profile != profile) throw new InvalidOperationException("Recovery owner mismatch.");
            if (asset.Location == RecoveryLocation.Issued)
            {
                if (manual != null) throw new InvalidOperationException("Имущество уже выдавалось.");
                var priorTarget = await db.LagoonEconomyRecords.SingleOrDefaultAsync(r => r.Id == AssetKey(scope, destination, id), cancel);
                if (priorTarget != null) claimed.Add(Read<RecoveryAsset>(priorTarget));
                continue;
            }
            if (asset.Data.Length == 0 && asset.Kind == "item" && asset.Prototype.Length > 0 && defaultItems?.Contains(id) == true)
                asset = asset with { Data = DefaultItemSnapshot };
            if (asset.Location != RecoveryLocation.Carried || asset.Data.Length == 0 && asset.Kind == "item")
                throw new InvalidOperationException("Asset is not recoverable.");
            var delivered = asset with { Profile = targetProfile, Insured = !external && asset.Insured };
            if (manual != null && delivered.Parent is { } parent && !selectedAssets.Contains(parent))
                delivered = delivered with { Parent = null, BodyPath = [] };
            if (!existing.Contains(id))
                db.LagoonEconomyRecords.Add(Row(AssetKey(scope, destination, id), user, delivered with { Revision = 1 }));
            if (row != null) row.Data = JsonSerializer.Serialize(asset with { Location = RecoveryLocation.Issued });
            if (asset.ContainerStore is { } boxId)
            {
                var box = await db.WayfarerSafetyDepositBox.SingleAsync(b => b.BoxId == boxId, cancel);
                if (box.LastWithdrawn == null) throw new InvalidOperationException("This box is already in persistent storage.");
                box.LastWithdrawn = DateTime.UtcNow;
                box.LastWithdrawnRoundId = round;
            }
            claimed.Add(delivered);
        }
        foreach (var id in refunds.Distinct())
        {
            var row = await db.LagoonEconomyRecords.SingleAsync(r => r.Id == PurchaseKey(scope, incident, id), cancel);
            var purchase = Read<RecoveryPurchase>(row);
            if (purchase.User != user || purchase.Profile != profile) throw new InvalidOperationException("Refund owner mismatch.");
            if (purchase.State == "refunded") continue;
            if (!purchase.Insured || purchase.State != "paid" || purchase.Amount <= 0) throw new InvalidOperationException("Purchase is not refundable.");
            if (effective.Values.Any(a => a.Purchase == purchase.Identity && a.Location != RecoveryLocation.Loose))
                throw new InvalidOperationException("This purchase already has restored or consumed products.");
            // Examine all products, including those handed to another player or persisted in parking/apartments.
            foreach (var product in purchase.Products)
            {
                if (await db.WayfarerSafetyDepositBox.AnyAsync(b => b.BoxId == product, cancel))
                    throw new InvalidOperationException("This purchase already has a persistent deposit box.");
                var productRow = await db.LagoonEconomyRecords.SingleOrDefaultAsync(r => r.Id == AssetKey(scope, incident, product), cancel);
                if (productRow == null) continue;
                var productState = Read<RecoveryAsset>(productRow);
                if (productState.Location != RecoveryLocation.Loose)
                    throw new InvalidOperationException("A restored, persisted, consumed or sold purchase must not be refunded.");
            }
            character.BankBalance = checked(character.BankBalance + purchase.Amount);
            BankFinancialOperation.Record(db, user, character, purchase.Amount, "bank_crash_refund");
            row.Data = JsonSerializer.Serialize(purchase with { State = "refunded" });
        }
        // Manual crates and interrupted external transactions can share an owner and source run.
        var deliveryKey = DeliveryKey(scope, destination, manual == null ? incident : ManualDeliverySource(incident), user, profile);
        var deliveryRow = await db.LagoonEconomyRecords.SingleOrDefaultAsync(record => record.Id == deliveryKey, cancel);
        if (deliveryRow == null)
        {
            // A full insurance bundle can also contain an unfinished ordinary withdrawal.
            // Preserve that subset across another crash, including a later insurance-off boot.
            var sourceDeliveries = await db.LagoonEconomyRecords.AsNoTracking()
                .Where(record => record.UserId == user && record.Id.StartsWith(DeliveryPrefix(scope, incident))).ToListAsync(cancel);
            var ordinary = sourceDeliveries.SelectMany(UnpublishedExternalAssets).ToHashSet();
            var transactionAssets = claimed.Where(asset => manual == null && (external || ordinary.Contains(asset.Identity))).Select(asset => asset.Identity).ToArray();
            db.LagoonEconomyRecords.Add(Row(deliveryKey, user, new RecoveryDelivery(user, profile, claimed.Select(asset => asset.Identity).ToArray(),
                External: external, ExternalAssets: transactionAssets)));
            targetRun.Data = JsonSerializer.Serialize(Read<RecoveryRun>(targetRun) with { HasPendingDeliveries = true });
        }
        await db.SaveChangesAsync(cancel);
        await tx.CommitAsync(cancel);
        return new(character.BankBalance, claimed.ToArray());
    }

    public static Guid ManualDeliverySource(Guid incident)
    {
        var bytes = incident.ToByteArray();
        bytes[7] ^= 0x80; // disjoint from ordinary v4 run IDs, stable across retries
        return new Guid(bytes);
    }

    private static string DeliveryPrefix(string scope, Guid run) => Prefix(scope) + run.ToString("N") + ":d:";
    private static string DeliveryKey(string scope, Guid run, Guid source, Guid user, int profile)
        => DeliveryPrefix(scope, run) + source.ToString("N") + ":" + user.ToString("N") + ":" + profile;

    private static Guid[] UnpublishedExternalAssets(LagoonEconomyRecord row)
    {
        var delivery = Read<RecoveryDelivery>(row);
        if (delivery.Published) return [];
        if (delivery.External == true) return delivery.Assets;
        if (delivery.ExternalAssets is { } assets) return assets;
        if (delivery.External == false) return [];
        // Legacy ImportExternal receipts used the first asset as their source; insurance
        // receipts used a run ID. Never infer a legacy insurance box as an ordinary purchase.
        var parts = row.Id.Split(':');
        return parts.Length >= 4 && Guid.TryParseExact(parts[^3], "N", out var source) && delivery.Assets.Contains(source) ? delivery.Assets : [];
    }

    public static async Task RegisterPendingDelivery(ServerDbContext db, string scope, Guid run, Guid source, Guid user,
        int profile, Guid[] assets, CancellationToken cancel, bool external = true)
    {
        var key = DeliveryKey(scope, run, source, user, profile);
        if (await db.LagoonEconomyRecords.AnyAsync(record => record.Id == key, cancel)) return;
        db.LagoonEconomyRecords.Add(Row(key, user, new RecoveryDelivery(user, profile, assets, External: external)));
        var head = await db.LagoonEconomyRecords.SingleAsync(record => record.Id == RunKey(scope, run), cancel);
        head.Data = JsonSerializer.Serialize(Read<RecoveryRun>(head) with { HasPendingDeliveries = true });
    }

    public static async Task AcknowledgeDelivery(ServerDbContext db, string scope, Guid run, Guid source, Guid user, int profile,
        CancellationToken cancel = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(cancel);
        var runKey = RunKey(scope, run);
        await db.LagoonEconomyRecords.Where(record => record.Id == runKey)
            .ExecuteUpdateAsync(set => set.SetProperty(record => record.UserId, record => record.UserId), cancel);
        var head = await db.LagoonEconomyRecords.SingleAsync(record => record.Id == runKey, cancel);
        await db.Entry(head).ReloadAsync(cancel);
        if (Read<RecoveryRun>(head).State != "open") throw new InvalidOperationException("Delivery destination is closed.");
        var key = DeliveryKey(scope, run, source, user, profile);
        var row = await db.LagoonEconomyRecords.SingleAsync(record => record.Id == key, cancel);
        await db.Entry(row).ReloadAsync(cancel);
        var delivery = Read<RecoveryDelivery>(row);
        if (delivery.User != user || delivery.Profile != profile) throw new InvalidOperationException("Delivery owner mismatch.");
        row.Data = JsonSerializer.Serialize(delivery with { Published = true });
        if (profile == 0) await PersonalStorageOperations.AcknowledgeBoxPublication(db, scope, run, user, source, cancel);
        await db.SaveChangesAsync(cancel);
        await tx.CommitAsync(cancel);
    }
}
