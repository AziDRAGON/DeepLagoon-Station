using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;

namespace Content.Server.Database;

/// <summary>Small, private catalog; the snapshot is deliberately stored in a separate PK-addressed row.</summary>
public sealed record PersonalStoredItem(Guid Id, string Prototype, string Name, int Quantity, int Entities,
    string Checksum, string State = "stored", Guid Claim = default, Guid ClaimRun = default,
    PersonalStoredContent[]? Contents = null);
public sealed record PersonalStoredContent(string Prototype, string Name, int Quantity);
public sealed record PersonalStorageAccount(Guid Run, Guid Generation, long Epoch, bool Purchased = false,
    int Capacity = 100, PersonalStoredItem[]? Items = null, Guid BoxDelivery = default, bool CrashVoucher = false,
    Guid RecoveryOrigin = default, Guid[]? RecoveryItems = null, bool RecoveryBoxPending = false, Guid PendingBoxClaim = default,
    bool TransactionBoxPending = false)
{
    [System.Text.Json.Serialization.JsonIgnore] public PersonalStoredItem[] Catalog => Items ?? [];
}
public sealed record PersonalStorageSnapshot(PersonalStoredItem Item, string Data, int Version = 1, Guid SavedRun = default);
public sealed record PersonalStorageReceipt(Guid Request, string Kind, Guid Generation, int Profile = 0);
public sealed record PersonalStorageUpgrades(int ExtraSlots = 0);

/// <summary>
/// The existing server database owns snapshots, entitlements, payments and claims in one transaction.
/// All lookups use exact primary keys: neither UI reads nor crash recovery scan snapshot payloads.
/// Account locks serialize all writers, including purchases from different consoles/processes.
/// </summary>
public static partial class PersonalStorageOperations
{
    public const int InitialCapacity = 100;
    public const int ExpansionSlots = 10;
    public const long ExpansionCoins = 5;
    public const long PurchaseCredits = 100000;
    public const int MaximumSnapshotBytes = 32 * 1024 * 1024;
    // This is a data-corruption guard. It is independent of simulation work budgets and item size.
    public const int MaximumEntities = 65536;

    private static string Prefix(string scope)
    {
        CrashRecoveryOperations.Prefix(scope);
        return "personal-v1:" + scope + ":";
    }
    private static string OwnerKey(string scope, Guid user) => Prefix(scope) + "owner:" + user.ToString("N");
    private static string EpochKey(string scope) => Prefix(scope) + "epoch";
    private static string UpgradesKey(string scope, Guid user) => Prefix(scope) + "upgrades:" + user.ToString("N");
    private static string RunKey(string scope, Guid run) => CrashRecoveryOperations.Prefix(scope) + "run:" + run.ToString("N");
    private static string SnapshotKey(string scope, Guid generation, Guid item) => Prefix(scope) + generation.ToString("N") + ":item:" + item.ToString("N");
    private static string ReceiptKey(string scope, Guid user, Guid request) => Prefix(scope) + user.ToString("N") + ":receipt:" + request.ToString("N");
    private static T Read<T>(LagoonEconomyRecord row) => JsonSerializer.Deserialize<T>(row.Data) ?? throw new InvalidOperationException("storage_corrupt");
    private static void Set<T>(LagoonEconomyRecord row, T value) => row.Data = JsonSerializer.Serialize(value);
    private static LagoonEconomyRecord Row<T>(string key, Guid user, T value) => new() { Id = key, UserId = user, Data = JsonSerializer.Serialize(value) };
    public static string Hash(string snapshot) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(snapshot)));

    private static async Task LockRun(ServerDbContext db, string scope, Guid run, CancellationToken cancel)
    {
        if (run == Guid.Empty) throw new ArgumentException("storage_run_required");
        var key = RunKey(scope, run);
        // This also fences a concurrent normal close before accepting a durable item mutation.
        if (await db.LagoonEconomyRecords.Where(r => r.Id == key)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.UserId, r => r.UserId), cancel) != 1 ||
            Read<RecoveryRun>(await db.LagoonEconomyRecords.AsNoTracking().SingleAsync(r => r.Id == key, cancel)).State != "open")
            throw new InvalidOperationException("storage_run_closed");
    }

    private static async Task<(LagoonEconomyRecord Row, PersonalStorageAccount Account)> Account(
        ServerDbContext db, string scope, Guid run, Guid user, CancellationToken cancel)
    {
        var epochKey = EpochKey(scope);
        var epochRow = await db.LagoonEconomyRecords.AsNoTracking().SingleOrDefaultAsync(r => r.Id == epochKey, cancel);
        var epoch = epochRow == null ? 0 : Read<long>(epochRow);
        var upgradesKey = UpgradesKey(scope, user);
        var upgrades = await db.LagoonEconomyRecords.AsNoTracking().SingleOrDefaultAsync(r => r.Id == upgradesKey, cancel);
        var capacity = checked(InitialCapacity + (upgrades == null ? 0 : Read<PersonalStorageUpgrades>(upgrades).ExtraSlots));
        var key = OwnerKey(scope, user);
        var row = await db.LagoonEconomyRecords.SingleOrDefaultAsync(r => r.Id == key, cancel);
        if (row != null) await db.Entry(row).ReloadAsync(cancel);
        var account = row == null ? new PersonalStorageAccount(run, Guid.NewGuid(), epoch) : Read<PersonalStorageAccount>(row);
        var recoveryOrigin = row == null || account.Run == run ? account.RecoveryOrigin
            : await PendingRecoveryOrigin(db, scope, user, account, cancel);
        if (account.Epoch != epoch && recoveryOrigin == Guid.Empty)
        {
            // Cleanup uses only the old owner's catalog PKs, never a payload/prefix scan.
            var stale = account.Catalog.Select(i => SnapshotKey(scope, account.Generation, i.Id)).ToArray();
            if (stale.Length > 0)
                await db.LagoonEconomyRecords.Where(r => stale.Contains(r.Id)).ExecuteDeleteAsync(cancel);
            account = new(run, Guid.NewGuid(), epoch);
        }
        else if (account.Run != run)
        {
            if (recoveryOrigin != Guid.Empty)
                account = account with { Run = run, BoxDelivery = account.Purchased ? Guid.NewGuid() : Guid.Empty,
                    CrashVoucher = account.Purchased, RecoveryOrigin = recoveryOrigin,
                    TransactionBoxPending = account.TransactionBoxPending || account.BoxDelivery != Guid.Empty && !account.CrashVoucher,
                    RecoveryItems = account.RecoveryOrigin == recoveryOrigin && account.RecoveryItems != null
                        ? account.RecoveryItems : account.Catalog.Select(item => item.Id).ToArray(),
                    RecoveryBoxPending = account.Purchased,
                    PendingBoxClaim = Guid.Empty,
                    // An unacknowledged staged entity never entered the old world.
                    Items = account.Catalog.Select(i => i with { State = "stored", Claim = Guid.Empty, ClaimRun = Guid.Empty }).ToArray() };
            else
                account = new(run, Guid.NewGuid(), epoch);
        }
        if (row == null) { row = Row(key, user, account); db.LagoonEconomyRecords.Add(row); }
        else Set(row, account);
        account = account with { Capacity = capacity };
        Set(row, account);
        if (account.Purchased || account.Catalog.Length > 0) await KeepCrashRun(db, scope, run, cancel);
        return (row, account);
    }

    private static async Task<bool> Receipt(ServerDbContext db, string scope, Guid user,
        PersonalStorageReceipt receipt, CancellationToken cancel)
    {
        if (receipt.Request == Guid.Empty) throw new ArgumentException("storage_request_required");
        var key = ReceiptKey(scope, user, receipt.Request);
        var row = await db.LagoonEconomyRecords.SingleOrDefaultAsync(r => r.Id == key, cancel);
        if (row == null)
        {
            db.LagoonEconomyRecords.Add(Row(key, user, receipt));
            await TrackCleanupKey(db, scope, user, receipt.Generation, key, cancel);
            return false;
        }
        if (Read<PersonalStorageReceipt>(row) != receipt) throw new InvalidOperationException("storage_request_reused");
        return true;
    }

    public static async Task<PersonalStorageAccount> Get(ServerDbContext db, string scope, Guid run, Guid user, CancellationToken cancel = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(cancel);
        await LockRun(db, scope, run, cancel);
        await AccountCurrencyOperations.LockAccount(db, user, cancel);
        var (_, account) = await Account(db, scope, run, user, cancel);
        await db.SaveChangesAsync(cancel);
        await tx.CommitAsync(cancel);
        return account;
    }

    /// <summary>The ordinary order adapter uses this receipt before releasing the box/device bundle.</summary>
    public static async Task<PersonalStorageAccount> Purchase(ServerDbContext db, string scope, Guid run, Guid user,
        int profileId, Guid request, CancellationToken cancel = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(cancel);
        await LockRun(db, scope, run, cancel);
        await AccountCurrencyOperations.LockAccount(db, user, cancel);
        var (row, account) = await Account(db, scope, run, user, cancel);
        if (!await Receipt(db, scope, user, new(request, "purchase", account.Generation, profileId), cancel))
        {
            if (account.BoxDelivery != Guid.Empty) throw new InvalidOperationException("storage_box_pending");
            var profile = await db.Profile.SingleAsync(p => p.Id == profileId && p.Preference.UserId == user, cancel);
            if (profile.BankBalance < PurchaseCredits) throw new InvalidOperationException("storage_insufficient_credits");
            profile.BankBalance -= PurchaseCredits;
            BankFinancialOperation.Record(db, user, profile, PurchaseCredits, "personal_storage_purchase");
            account = account with { Purchased = true, BoxDelivery = Guid.NewGuid() };
            Set(row, account);
            await KeepCrashRun(db, scope, run, cancel);
        }
        await db.SaveChangesAsync(cancel);
        await tx.CommitAsync(cancel);
        return account;
    }

    public static async Task<PersonalStorageAccount> Expand(ServerDbContext db, string scope, Guid run, Guid user,
        Guid request, CancellationToken cancel = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(cancel);
        await LockRun(db, scope, run, cancel);
        await AccountCurrencyOperations.LockAccount(db, user, cancel);
        var (row, account) = await Account(db, scope, run, user, cancel);
        if (!await Receipt(db, scope, user, new(request, "expand", account.Generation), cancel))
        {
            var wallet = await db.Preference.SingleAsync(p => p.UserId == user, cancel);
            if (wallet.LagoonCoins < ExpansionCoins) throw new InsufficientLagoonCoinsException();
            wallet.LagoonCoins -= ExpansionCoins;
            db.LagoonCoinOperations.Add(new() { UserId = user, OperationId = "spend:personal-storage:" + request.ToString("N"),
                Amount = -ExpansionCoins, Reason = "Личный склад: 10 постоянных ячеек", ActorId = user,
                BalanceAfter = wallet.LagoonCoins, CreatedAt = DateTime.UtcNow });
            account = account with { Capacity = checked(account.Capacity + ExpansionSlots) };
            var upgradesKey = UpgradesKey(scope, user);
            var upgrades = await db.LagoonEconomyRecords.SingleOrDefaultAsync(r => r.Id == upgradesKey, cancel);
            var value = new PersonalStorageUpgrades(account.Capacity - InitialCapacity);
            if (upgrades == null) db.LagoonEconomyRecords.Add(Row(upgradesKey, user, value));
            else Set(upgrades, value);
            Set(row, account);
        }
        await db.SaveChangesAsync(cancel);
        await tx.CommitAsync(cancel);
        return account;
    }

    /// <summary>Ordinary cargo/market has already charged the buyer. This adapter never debits again.</summary>
    public static async Task<PersonalStorageAccount> RecordPaidBox(ServerDbContext db, string scope, Guid run, Guid user,
        Guid product, CancellationToken cancel = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(cancel);
        await LockRun(db, scope, run, cancel);
        await AccountCurrencyOperations.LockAccount(db, user, cancel);
        var (row, account) = await Account(db, scope, run, user, cancel);
        if (!await Receipt(db, scope, user, new(product, "cargo-box", account.Generation), cancel))
        {
            var purchaseKey = CrashRecoveryOperations.Prefix(scope) + run.ToString("N") + ":p:" + product.ToString("N");
            var purchase = Read<RecoveryPurchase>(await db.LagoonEconomyRecords.SingleAsync(r => r.Id == purchaseKey && r.UserId == user, cancel));
            if (purchase.State != "paid" || purchase.Amount <= 0 || !purchase.Products.Contains(product))
                throw new InvalidOperationException("storage_purchase_unverified");
            // Replacement voucher and a paid-purchase refund are mutually exclusive.
            await CrashRecoveryOperations.RemoveInTransaction(db, new(scope, run, [product]), cancel);
            account = account with { Purchased = true };
            Set(row, account);
            await KeepCrashRun(db, scope, run, cancel);
        }
        await db.SaveChangesAsync(cancel);
        await tx.CommitAsync(cancel);
        return account;
    }

    private static void Validate(PersonalStorageSnapshot snapshot)
    {
        var item = snapshot.Item;
        if (snapshot.Version != 1 || item.Id == Guid.Empty || item.Prototype.Length is < 1 or > 256 ||
            item.Name.Length > 256 || item.Quantity < 1 || item.Entities is < 1 or > MaximumEntities ||
            item.State != "stored" || item.Claim != Guid.Empty || item.ClaimRun != Guid.Empty ||
            snapshot.Data.Length == 0 || snapshot.Data.Length > MaximumSnapshotBytes ||
            Encoding.UTF8.GetByteCount(snapshot.Data) > MaximumSnapshotBytes || Hash(snapshot.Data) != item.Checksum)
            throw new InvalidOperationException("storage_invalid_snapshot");
    }

    /// <summary>Snapshot, metadata and old gear-recovery tombstones commit before the source can be removed.</summary>
    public static async Task<PersonalStorageAccount> Deposit(ServerDbContext db, string scope, Guid run, Guid user,
        PersonalStorageSnapshot snapshot, RecoveryRemoval removal, CancellationToken cancel = default)
    {
        Validate(snapshot);
        if (removal.Scope != scope || removal.Run != run || removal.Items.Length > MaximumEntities)
            throw new InvalidOperationException("storage_invalid_recovery");
        await using var tx = await db.Database.BeginTransactionAsync(cancel);
        await LockRun(db, scope, run, cancel);
        await AccountCurrencyOperations.LockAccount(db, user, cancel);
        var (row, account) = await Account(db, scope, run, user, cancel);
        if (await Receipt(db, scope, user, new(snapshot.Item.Id, "deposit:" + snapshot.Item.Checksum, account.Generation), cancel))
        {
            await db.SaveChangesAsync(cancel);
            await tx.CommitAsync(cancel);
            return account;
        }
        var key = SnapshotKey(scope, account.Generation, snapshot.Item.Id);
        var old = await db.LagoonEconomyRecords.SingleOrDefaultAsync(r => r.Id == key, cancel);
        if (old != null)
        {
            if (Read<PersonalStorageSnapshot>(old) != snapshot || account.Catalog.All(i => i.Id != snapshot.Item.Id))
                throw new InvalidOperationException("storage_request_reused");
            return account;
        }
        if (account.Catalog.Length >= account.Capacity) throw new InvalidOperationException("storage_full");
        await CrashRecoveryOperations.RemoveInTransaction(db, removal, cancel);
        db.LagoonEconomyRecords.Add(Row(key, user, snapshot));
        await TrackCleanupKey(db, scope, user, account.Generation, key, cancel);
        account = account with { Items = [.. account.Catalog, snapshot.Item] };
        Set(row, account);
        await KeepCrashRun(db, scope, run, cancel);
        await db.SaveChangesAsync(cancel);
        await tx.CommitAsync(cancel);
        return account;
    }

    /// <summary>A durable claim reserves an item, but never consumes its only good snapshot.</summary>
    public static async Task<PersonalStorageSnapshot> BeginWithdrawal(ServerDbContext db, string scope, Guid run, Guid user,
        Guid item, Guid claim, CancellationToken cancel = default)
    {
        if (claim == Guid.Empty) throw new ArgumentException("storage_request_required");
        await using var tx = await db.Database.BeginTransactionAsync(cancel);
        await LockRun(db, scope, run, cancel);
        await AccountCurrencyOperations.LockAccount(db, user, cancel);
        var (row, account) = await Account(db, scope, run, user, cancel);
        var metadata = account.Catalog.SingleOrDefault(i => i.Id == item) ?? throw new InvalidOperationException("storage_item_missing");
        if (metadata.State != "stored" && (metadata.State != "withdrawing" || metadata.Claim != claim || metadata.ClaimRun != run))
            throw new InvalidOperationException("storage_item_busy");
        var key = SnapshotKey(scope, account.Generation, item);
        var snapshot = Read<PersonalStorageSnapshot>(await db.LagoonEconomyRecords.AsNoTracking().SingleAsync(r => r.Id == key, cancel));
        Validate(snapshot);
        Set(row, account with { Items = account.Catalog.Select(i => i.Id == item
            ? i with { State = "withdrawing", Claim = claim, ClaimRun = run } : i).ToArray() });
        await db.SaveChangesAsync(cancel);
        await tx.CommitAsync(cancel);
        return snapshot;
    }

    /// <summary>Storage claim and crash-safe delivery ledger form one commit; release ECS only afterwards.</summary>
    public static async Task CompleteWithdrawal(ServerDbContext db, string scope, Guid run, Guid user, Guid item,
        Guid claim, int profile, RecoveryExternal? delivery, CancellationToken cancel = default, int invalidatedEntities = 0)
    {
        if (invalidatedEntities < 0 || delivery != null && (delivery.Scope != scope || delivery.Run != run))
            throw new InvalidOperationException("storage_invalid_recovery");
        await using var tx = await db.Database.BeginTransactionAsync(cancel);
        await LockRun(db, scope, run, cancel);
        await AccountCurrencyOperations.LockAccount(db, user, cancel);
        var (row, account) = await Account(db, scope, run, user, cancel);
        var fingerprint = Hash(JsonSerializer.Serialize(delivery));
        if (invalidatedEntities != 0) fingerprint = "srd:" + invalidatedEntities + ":" + fingerprint;
        if (!await Receipt(db, scope, user, new(claim, "withdraw:" + item.ToString("N") + ":" + fingerprint, account.Generation, profile), cancel))
        {
            var metadata = account.Catalog.SingleOrDefault(i => i.Id == item);
            if (metadata == null || metadata.State != "withdrawing" || metadata.Claim != claim || metadata.ClaimRun != run ||
                metadata.Entities != (delivery?.Assets.Length ?? 0) + invalidatedEntities)
                throw new InvalidOperationException("storage_claim_mismatch");
            if (delivery != null) await CrashRecoveryOperations.ImportExternal(db, delivery, user, profile, cancel);
            var key = SnapshotKey(scope, account.Generation, item);
            var snapshot = await db.LagoonEconomyRecords.SingleAsync(r => r.Id == key, cancel);
            db.LagoonEconomyRecords.Remove(snapshot);
            Set(row, account with { Items = account.Catalog.Where(i => i.Id != item).ToArray(),
                RecoveryItems = account.RecoveryItems?.Where(id => id != item).ToArray() });
        }
        await db.SaveChangesAsync(cancel);
        await tx.CommitAsync(cancel);
    }

    /// <summary>
    /// A voucher authorizes one physical box/device bundle, never a second storage account. The adapter
    /// prepares the bundle before this commit and publishes it afterwards. A new real crash creates a
    /// fresh entitlement even if a prior process died between this acknowledgement and publication.
    /// </summary>
    public static async Task<bool> ClaimBoxDelivery(ServerDbContext db, string scope, Guid run, Guid user,
        Guid claim, RecoveryRemoval? consumedVoucher = null, CancellationToken cancel = default, Guid delivery = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(cancel);
        await LockRun(db, scope, run, cancel);
        await AccountCurrencyOperations.LockAccount(db, user, cancel);
        var (row, account) = await Account(db, scope, run, user, cancel);
        if (!account.Purchased) throw new InvalidOperationException("storage_not_purchased");
        var replay = await Receipt(db, scope, user, new(claim, "physical-box:" + delivery.ToString("N"), account.Generation), cancel);
        if (!replay)
        {
            if (account.BoxDelivery != claim) throw new InvalidOperationException("storage_voucher_used");
            if (account.CrashVoucher != (consumedVoucher != null)) throw new InvalidOperationException("storage_voucher_required");
            if (consumedVoucher != null)
            {
                if (consumedVoucher.Run != run || consumedVoucher.Scope != scope || consumedVoucher.Items.Length != 1)
                    throw new InvalidOperationException("storage_invalid_voucher");
                await CrashRecoveryOperations.RemoveInTransaction(db, consumedVoucher, cancel);
            }
            Set(row, account with { BoxDelivery = Guid.Empty, CrashVoucher = false, PendingBoxClaim = claim,
                TransactionBoxPending = consumedVoucher == null || account.TransactionBoxPending });
            await CrashRecoveryOperations.RegisterPendingDelivery(db, scope, run, claim, user, 0, [], cancel,
                external: consumedVoucher == null || account.TransactionBoxPending);
        }
        await db.SaveChangesAsync(cancel);
        await tx.CommitAsync(cancel);
        return !replay;
    }

    public static async Task AcknowledgeBoxPublication(ServerDbContext db, string scope, Guid run, Guid user, Guid claim, CancellationToken cancel)
    {
        var row = await Find(db, OwnerKey(scope, user), cancel);
        if (row == null) return;
        var account = Read<PersonalStorageAccount>(row);
        if (account.Run == run && account.PendingBoxClaim == claim)
            Set(row, account with { PendingBoxClaim = Guid.Empty, RecoveryBoxPending = false, TransactionBoxPending = false });
    }

    public static async Task CancelWithdrawal(ServerDbContext db, string scope, Guid run, Guid user, Guid item,
        Guid claim, CancellationToken cancel = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(cancel);
        await LockRun(db, scope, run, cancel);
        await AccountCurrencyOperations.LockAccount(db, user, cancel);
        var (row, account) = await Account(db, scope, run, user, cancel);
        Set(row, account with { Items = account.Catalog.Select(i => i.Id == item && i.Claim == claim && i.ClaimRun == run
            ? i with { State = "stored", Claim = Guid.Empty, ClaimRun = Guid.Empty } : i).ToArray() });
        await db.SaveChangesAsync(cancel);
        await tx.CommitAsync(cancel);
    }

    private static async Task KeepCrashRun(ServerDbContext db, string scope, Guid run, CancellationToken cancel)
    {
        var key = RunKey(scope, run);
        var row = await db.LagoonEconomyRecords.SingleAsync(r => r.Id == key, cancel);
        await db.Entry(row).ReloadAsync(cancel);
        var state = Read<RecoveryRun>(row);
        if (state.HasPersonalStorage) return;
        Set(row, state with { HasPersonalStorage = true });
        var epochRow = await db.LagoonEconomyRecords.AsNoTracking().SingleOrDefaultAsync(r => r.Id == EpochKey(scope), cancel);
        var epoch = epochRow == null ? 0 : Read<long>(epochRow);
        var manifestKey = EpochManifestKey(scope, epoch);
        var manifestRow = await Find(db, manifestKey, cancel);
        var manifest = manifestRow == null ? new StorageEpoch() : Read<StorageEpoch>(manifestRow);
        if (!manifest.RunIds.Contains(run)) manifest = manifest with { Runs = [..manifest.RunIds, run] };
        if (manifestRow == null) db.LagoonEconomyRecords.Add(Row(manifestKey, Guid.Empty, manifest));
        else Set(manifestRow, manifest);
    }

    /// <summary>Called inside normal crash-run close. Epoch reset reaches offline owners without an account scan.</summary>
    public static async Task EndNormalRound(ServerDbContext db, string scope, CancellationToken cancel)
    {
        var key = EpochKey(scope);
        var row = await db.LagoonEconomyRecords.SingleOrDefaultAsync(r => r.Id == key, cancel);
        if (row == null) db.LagoonEconomyRecords.Add(Row(key, Guid.Empty, 1L));
        else
        {
            await db.Entry(row).ReloadAsync(cancel);
            Set(row, checked(Read<long>(row) + 1));
        }
    }
}
