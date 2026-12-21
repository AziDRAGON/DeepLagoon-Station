using System.Globalization;
using System.Buffers;
using System.Linq;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Content.Shared._DeepLagoon.ShuttleParking;
using Microsoft.Data.Sqlite;

namespace Content.Server._DeepLagoon.ShuttleParking;

public sealed record StoredShuttle(Guid Identity, string Name, string OwnerName, int Category, int OriginalPrice, string Grid, string Checksum,
    int Version = 1, Guid SavedShift = default, TimeSpan? FreeReturnAt = null,
    bool PurchasedWithVoucher = false, string? OriginFaction = null, int OwnerProfile = 0, string? Vessel = null,
    bool UpgradesPreserved = false, Guid? EquipmentSavedShift = null)
{
    public TimeSpan? FreeReturnDeadline(Guid shift) => shift != Guid.Empty && SavedShift == shift ? FreeReturnAt : null;

    internal bool IsEquipmentFrom(Guid shift) =>
        shift != Guid.Empty && (EquipmentSavedShift ?? SavedShift) == shift;
}
public sealed record ParkingSlot(Guid Id, int Category, StoredShuttle? Ship, string Phase, Guid Redemption, int Character, bool Paid,
    bool PreserveUpgrades = false, long RedemptionPrice = 0);
public sealed record StoredShuttleSummary(string Name, string OwnerName, int Category, int OriginalPrice,
    Guid SavedShift = default, TimeSpan? FreeReturnAt = null, bool UpgradesPreserved = false)
{
    public TimeSpan? FreeReturnDeadline(Guid shift) => shift != Guid.Empty && SavedShift == shift ? FreeReturnAt : null;
}
public sealed record ParkingSlotSummary(Guid Id, int Category, StoredShuttleSummary? Ship, string Phase, bool Paid,
    bool PreserveUpgrades, long RedemptionPrice);
public sealed record ParkingPurchase(Guid Id, int Category, int Cost, bool Completed);
public sealed record ParkingPayout(Guid Id, Guid Owner, int Character, int Amount, int ProfileId = 0,
    Dictionary<string, long>? Costs = null, int Paid = 0);

/// <summary>Snapshots and their state transitions commit together to a durable SQLite journal.</summary>
public sealed partial class ParkingStore : IDisposable
{
    private readonly SqliteConnection _db;
    private readonly string _connectionString;
    public ParkingStore(string path)
    {
        if (path != ":memory:") Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
#if USE_SYSTEM_SQLITE
        SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_sqlite3());
#endif
        var connection = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false };
        if (path == ":memory:")
        {
            connection.DataSource = "parking-" + Guid.NewGuid();
            connection.Mode = SqliteOpenMode.Memory;
            connection.Cache = SqliteCacheMode.Shared;
        }
        _connectionString = connection.ToString();
        _db = new SqliteConnection(_connectionString);
        _db.Open();
        Execute("PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL; PRAGMA busy_timeout=5000;");
        Execute("""
            CREATE TABLE IF NOT EXISTS parking_slots(
              id TEXT PRIMARY KEY, owner TEXT NOT NULL, category INTEGER NOT NULL,
              ship TEXT, phase TEXT NOT NULL DEFAULT 'empty', operation TEXT NOT NULL DEFAULT '',
              character INTEGER NOT NULL DEFAULT -1, paid INTEGER NOT NULL DEFAULT 0);
            CREATE UNIQUE INDEX IF NOT EXISTS parking_ship_identity ON parking_slots(json_extract(ship,'$.Identity')) WHERE ship IS NOT NULL;
            CREATE INDEX IF NOT EXISTS parking_slots_owner_category ON parking_slots(owner,category);
            CREATE TABLE IF NOT EXISTS parking_purchases(
              id TEXT PRIMARY KEY, owner TEXT NOT NULL, category INTEGER NOT NULL, cost INTEGER NOT NULL, completed INTEGER NOT NULL DEFAULT 0);
            CREATE UNIQUE INDEX IF NOT EXISTS parking_pending_purchase ON parking_purchases(owner) WHERE completed=0;
            CREATE TABLE IF NOT EXISTS parking_payouts(
              id TEXT PRIMARY KEY, owner TEXT NOT NULL, character INTEGER NOT NULL, amount INTEGER NOT NULL);
            """);
        InitializeAdminRestores();
        using (var columns = Command("PRAGMA table_info(parking_payouts)"))
        {
            using var reader = columns.ExecuteReader();
            var hasMetadata = false;
            while (reader.Read()) hasMetadata |= reader.GetString(1) == "metadata";
            reader.Close();
            if (!hasMetadata) Execute("ALTER TABLE parking_payouts ADD COLUMN metadata TEXT NOT NULL DEFAULT ''");
        }
        using (var columns = Command("PRAGMA table_info(parking_slots)"))
        {
            using var reader = columns.ExecuteReader();
            var names = new HashSet<string>();
            while (reader.Read()) names.Add(reader.GetString(1));
            reader.Close();
            if (!names.Contains("preserve_upgrades"))
                Execute("ALTER TABLE parking_slots ADD COLUMN preserve_upgrades INTEGER NOT NULL DEFAULT 0");
            if (!names.Contains("redemption_price"))
                Execute("ALTER TABLE parking_slots ADD COLUMN redemption_price INTEGER NOT NULL DEFAULT 0");
            if (!names.Contains("summary"))
                Execute("ALTER TABLE parking_slots ADD COLUMN summary TEXT");
            // An interrupted old redemption keeps its original quote and bank operation ID.
            Execute("""
                UPDATE parking_slots SET redemption_price=(json_extract(ship,'$.OriginalPrice')*5+1)/2
                WHERE phase='redeeming' AND redemption_price=0 AND ship IS NOT NULL
                  AND NOT EXISTS(SELECT 1 FROM parking_admin_restores a WHERE a.slot=parking_slots.id AND a.temporary=1)
                """);
        }
        // World entities from an interrupted process no longer exist. Finish committed saves.
        Execute("UPDATE parking_slots SET phase='stored' WHERE phase='saving'");
        // Older binaries retain this durable hold. Publish only once exact legacy-equipment exceptions are supported.
        Execute("UPDATE parking_slots SET phase='stored' WHERE phase='legacy-restoration-pending'");
        InitializeFreeParking(path);
        InitializeCrashWitness();
        InitializeSlotSummaries();
        InitializeCompensationArchive(path);
        InitializeStoredOrigins();
        BeginSlotSummaryBackfill(path);
    }
    public static string Hash(string grid)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            var encoder = Encoding.UTF8.GetEncoder();
            var remaining = grid.AsSpan();
            while (!remaining.IsEmpty)
            {
                var length = Math.Min(4096, remaining.Length);
                encoder.Convert(remaining[..length], buffer.AsSpan(), length == remaining.Length,
                    out var read, out var written, out _);
                hash.AppendData(buffer.AsSpan(0, written));
                remaining = remaining[read..];
            }
            return Convert.ToHexString(hash.GetHashAndReset());
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }
    public Task<Dictionary<Guid, string[]>> ReadStoredShipNamesAsync() => Task.Run(() =>
    {
        using var db = FreeParkingConnection();
        using var command = db.CreateCommand();
        command.CommandText = """
            SELECT owner,json_extract(ship,'$.Name') FROM parking_slots WHERE ship IS NOT NULL AND phase='stored'
            UNION ALL SELECT json_extract(metadata,'$.Owner'),json_extract(metadata,'$.Name') FROM free_parking WHERE phase='stored'
            """;
        using var reader = command.ExecuteReader();
        var result = new Dictionary<Guid, List<string>>();
        while (reader.Read())
        {
            var owner = Guid.Parse(reader.GetString(0));
            if (!result.TryGetValue(owner, out var names)) result[owner] = names = new();
            names.Add(reader.GetString(1));
        }
        return result.ToDictionary(pair => pair.Key, pair => pair.Value.ToArray());
    });
    public Task<HashSet<Guid>> ReadRecoveryIdentitiesAsync() => Task.Run(() =>
    {
        using var db = FreeParkingConnection();
        using var transaction = db.BeginTransaction(deferred: true);
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        var result = new HashSet<Guid>();
        command.CommandText = """
            SELECT a.asset FROM free_parking_assets a JOIN free_parking p ON p.identity=a.identity AND p.revision=a.revision
            WHERE p.phase IN ('stored','claiming','changing','pending_sale','pending_settlement','pending_transfer')
            """;
        using (var reader = command.ExecuteReader())
            while (reader.Read()) result.Add(Guid.Parse(reader.GetString(0)));
        command.CommandText = "SELECT ship FROM parking_slots WHERE ship IS NOT NULL";
        using (var reader = command.ExecuteReader())
            while (reader.Read()) Content.Server._DeepLagoon.CrashRecovery.RecoveryIdentityIndex.Collect(reader.GetString(0), result);
        transaction.Commit();
        return result;
    });

    public bool ContainsRecoveryIdentity(Guid identity)
    {
        if (ContainsFreeParkingIdentity(identity)) return true;
        using var command = Command("SELECT 1 FROM parking_slots WHERE ship IS NOT NULL AND instr(lower(ship),$identity)>0 LIMIT 1",
            ("$identity", identity.ToString().ToLowerInvariant()));
        return command.ExecuteScalar() != null;
    }
    public List<ParkingSlot> Slots(Guid owner)
    {
        using var cmd = Command("SELECT id,category,ship,phase,operation,character,paid,preserve_upgrades,redemption_price FROM parking_slots WHERE owner=$owner ORDER BY category,rowid", ("$owner", owner.ToString()));
        using var reader = cmd.ExecuteReader();
        var result = new List<ParkingSlot>();
        while (reader.Read()) result.Add(new(Guid.Parse(reader.GetString(0)), reader.GetInt32(1),
            reader.IsDBNull(2) ? null : JsonSerializer.Deserialize<StoredShuttle>(reader.GetString(2)), reader.GetString(3),
            Guid.TryParse(reader.GetString(4), out var operation) ? operation : Guid.Empty, reader.GetInt32(5), reader.GetInt64(6) != 0,
            reader.GetInt64(7) != 0, reader.GetInt64(8)));
        return result;
    }
    public ParkingSlot Slot(Guid owner, Guid id)
    {
        return ReadSlot(_db, owner, id);
    }

    private static ParkingSlot ReadSlot(SqliteConnection db, Guid owner, Guid id)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT category,ship,phase,operation,character,paid,preserve_upgrades,redemption_price FROM parking_slots WHERE owner=$owner AND id=$id";
        cmd.Parameters.AddWithValue("$owner", owner.ToString());
        cmd.Parameters.AddWithValue("$id", id.ToString());
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) throw new InvalidOperationException("Это место вам не принадлежит.");
        return new(id, reader.GetInt32(0), reader.IsDBNull(1) ? null : JsonSerializer.Deserialize<StoredShuttle>(reader.GetString(1)),
            reader.GetString(2), Guid.TryParse(reader.GetString(3), out var operation) ? operation : Guid.Empty,
            reader.GetInt32(4), reader.GetInt64(5) != 0, reader.GetInt64(6) != 0, reader.GetInt64(7));
    }

    public bool CanPreview(Guid owner, Guid id)
    {
        using var cmd = Command("SELECT 1 FROM parking_slots WHERE owner=$owner AND id=$id AND ship IS NOT NULL AND phase IN ('stored','redeeming')",
            ("$owner", owner.ToString()), ("$id", id.ToString()));
        return cmd.ExecuteScalar() != null;
    }

    public Task<ParkingSlot> ReadPreviewAsync(Guid owner, Guid id) => Task.Run(() =>
    {
        // Never use the simulation thread's SQLite connection on a worker.
        using var db = FreeParkingConnection();
        var slot = ReadSlot(db, owner, id);
        if (slot.Ship is not { } ship || slot.Phase is not ("stored" or "redeeming"))
            throw new InvalidOperationException("Шаттл недоступен.");
        if (ship.Version != 1 || ship.Grid.Length > 32_000_000 || Hash(ship.Grid) != ship.Checksum)
            throw new InvalidDataException("Снимок повреждён; сохранение оставлено для восстановления.");
        return slot;
    });

    public Task<bool> IsPreviewCurrentAsync(Guid owner, Guid id, string checksum) => Task.Run(() =>
    {
        using var db = FreeParkingConnection();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT 1 FROM parking_slots WHERE owner=$owner AND id=$id AND phase IN ('stored','redeeming') AND json_extract(ship,'$.Checksum')=$checksum";
        command.Parameters.AddWithValue("$owner", owner.ToString());
        command.Parameters.AddWithValue("$id", id.ToString());
        command.Parameters.AddWithValue("$checksum", checksum);
        return command.ExecuteScalar() != null;
    });

    public List<ParkingSlotSummary> SlotSummaries(Guid owner)
    {
        // Use small persisted metadata; only unconverted legacy rows need JSON parsing.
        // The typed summary cannot accidentally be used as a restorable snapshot.
        using var cmd = Command("SELECT id,category,COALESCE(summary,json_remove(ship,'$.Grid')),phase,paid,preserve_upgrades,redemption_price FROM parking_slots WHERE owner=$owner ORDER BY category,rowid",
            ("$owner", owner.ToString()));
        using var reader = cmd.ExecuteReader();
        var result = new List<ParkingSlotSummary>();
        while (reader.Read()) result.Add(new(Guid.Parse(reader.GetString(0)), reader.GetInt32(1),
            reader.IsDBNull(2) ? null : JsonSerializer.Deserialize<StoredShuttleSummary>(reader.GetString(2)),
            reader.GetString(3), reader.GetInt64(4) != 0, reader.GetInt64(5) != 0, reader.GetInt64(6)));
        return result;
    }
    public ParkingPurchase? PendingPurchase(Guid owner) => Purchase(owner, null);
    private ParkingPurchase? Purchase(Guid owner, Guid? id)
    {
        using var cmd = Command("SELECT id,category,cost,completed FROM parking_purchases WHERE owner=$owner AND " + (id == null ? "completed=0" : "id=$id"),
            ("$owner", owner.ToString()), ("$id", id?.ToString() ?? ""));
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? new(Guid.Parse(reader.GetString(0)), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt64(3) != 0) : null;
    }
    public ParkingPurchase BeginPurchase(Guid owner, Guid request, int category)
    {
        if (request == Guid.Empty || category is < 0 or > 4) throw new ArgumentException("Некорректная покупка.");
        Execute("BEGIN IMMEDIATE");
        try
        {
            var old = Purchase(owner, request) ?? PendingPurchase(owner);
            if (old != null)
            {
                if (old.Category != category) throw new InvalidOperationException("Сначала завершите предыдущую покупку.");
                Execute("COMMIT"); return old;
            }
            using var owned = Command("SELECT 1 FROM parking_slots WHERE owner=$owner AND category=$category LIMIT 1",
                ("$owner", owner.ToString()), ("$category", category));
            var price = ParkingRules.SlotPrice(category, owned.ExecuteScalar() != null);
            Execute("INSERT INTO parking_purchases(id,owner,category,cost) VALUES($id,$owner,$category,$cost)",
                ("$id", request.ToString()), ("$owner", owner.ToString()), ("$category", category), ("$cost", price));
            Execute("COMMIT"); return new(request, category, price, false);
        }
        catch { Execute("ROLLBACK"); throw; }
    }
    public void GrantPurchase(Guid owner, ParkingPurchase purchase)
    {
        Execute("BEGIN IMMEDIATE");
        try
        {
            var order = Purchase(owner, purchase.Id) ?? throw new InvalidOperationException("Покупка не найдена.");
            if (!order.Completed)
            {
                Execute("INSERT INTO parking_slots(id,owner,category) VALUES($id,$owner,$category)",
                    ("$id", order.Id.ToString()), ("$owner", owner.ToString()), ("$category", order.Category));
                Execute("UPDATE parking_purchases SET completed=1 WHERE id=$id", ("$id", order.Id.ToString()));
            }
            Execute("COMMIT");
        }
        catch { Execute("ROLLBACK"); throw; }
    }
    public void CancelPurchase(Guid owner, Guid id) => Execute("DELETE FROM parking_purchases WHERE id=$id AND owner=$owner AND completed=0", ("$id", id.ToString()), ("$owner", owner.ToString()));
    public void Save(Guid owner, Guid slot, StoredShuttle ship, ParkingPayout? payout = null)
    {
        if (ship.Version != 1 || ship.Identity == Guid.Empty || ship.Grid.Length > 32_000_000 || ship.Checksum != Hash(ship.Grid)) throw new InvalidDataException("Некорректный снимок шаттла.");
        var target = Slot(owner, slot);
        if (target.Ship != null || target.Phase != "empty" || target.Category < ship.Category) throw new InvalidOperationException("Шаттл не помещается в свободное место.");
        ParkingRules.RedemptionPrice(ship.OriginalPrice);
        Execute("BEGIN IMMEDIATE");
        try
        {
            using var cmd = Command("UPDATE parking_slots SET ship=$ship,phase='saving' WHERE id=$id AND owner=$owner AND phase='empty' AND ship IS NULL",
                ("$ship", JsonSerializer.Serialize(ship)), ("$id", slot.ToString()), ("$owner", owner.ToString()));
            if (cmd.ExecuteNonQuery() != 1) throw new InvalidOperationException("Место уже занято.");
            ArchiveSnapshot(_db, null, owner, ship);
            if (payout != null)
                QueuePayout(payout);
            Execute("DELETE FROM free_parking_assets WHERE identity=$identity; DELETE FROM free_parking_pending WHERE identity=$identity; DELETE FROM free_parking WHERE identity=$identity",
                ("$identity", ship.Identity.ToString()));
            Execute("COMMIT");
            ReserveStoredVessel(ship);
        }
        catch { Execute("ROLLBACK"); throw; }
    }

    public void QueuePayout(ParkingPayout payout) =>
        Execute("INSERT INTO parking_payouts(id,owner,character,amount,metadata) VALUES($id,$owner,$character,$amount,$metadata) ON CONFLICT(id) DO NOTHING",
            ("$id", payout.Id.ToString()), ("$owner", payout.Owner.ToString()), ("$character", payout.Character), ("$amount", payout.Amount), ("$metadata", JsonSerializer.Serialize(payout)));

    public List<ParkingPayout> PendingPayouts()
    {
        using var cmd = Command("SELECT id,owner,character,amount,metadata FROM parking_payouts ORDER BY rowid");
        using var reader = cmd.ExecuteReader();
        var payouts = new List<ParkingPayout>();
        while (reader.Read())
            payouts.Add(reader.GetString(4) is { Length: > 0 } json ? JsonSerializer.Deserialize<ParkingPayout>(json)!
                : new(Guid.Parse(reader.GetString(0)), Guid.Parse(reader.GetString(1)), reader.GetInt32(2), reader.GetInt32(3)));
        return payouts;
    }

    public void UpdatePayout(ParkingPayout payout) => Execute("UPDATE parking_payouts SET metadata=$metadata WHERE id=$id",
        ("$metadata", JsonSerializer.Serialize(payout)), ("$id", payout.Id.ToString()));
    public void FinishPayout(Guid id) => Execute("DELETE FROM parking_payouts WHERE id=$id", ("$id", id.ToString()));
    public void FinishSave(Guid owner, Guid slot, TimeSpan? freeReturnAt = null)
    {
        if (freeReturnAt == null)
        {
            Execute("UPDATE parking_slots SET phase='stored' WHERE owner=$owner AND id=$id AND phase='saving'",
                ("$owner", owner.ToString()), ("$id", slot.ToString()));
            return;
        }
        Execute("""
        UPDATE parking_slots SET phase='stored',
            ship=CASE WHEN $deadline='' THEN ship ELSE json_set(ship,'$.FreeReturnAt',$deadline) END
        WHERE owner=$owner AND id=$id AND phase='saving'
        """, ("$owner", owner.ToString()), ("$id", slot.ToString()), ("$deadline", freeReturnAt?.ToString("c", CultureInfo.InvariantCulture) ?? ""));
    }
    public ParkingSlot BeginRedeem(Guid owner, Guid slot, int character, Guid shift = default, TimeSpan now = default, bool preserveUpgrades = false)
        => BeginRedeem(_db, owner, slot, character, shift, now, preserveUpgrades);

    public Task<ParkingSlot> BeginRedeemAsync(Guid owner, Guid slot, int character, Guid shift, TimeSpan now, bool preserveUpgrades)
        => Task.Run(() =>
        {
            using var db = FreeParkingConnection();
            return BeginRedeem(db, owner, slot, character, shift, now, preserveUpgrades);
        });

    private static ParkingSlot BeginRedeem(SqliteConnection db, Guid owner, Guid slot, int character, Guid shift, TimeSpan now, bool preserveUpgrades)
    {
        var target = ReadSlot(db, owner, slot);
        if (target.Ship == null || target.Phase is not ("stored" or "redeeming")) throw new InvalidOperationException("Шаттл недоступен.");
        if (target.Ship.Version != 1 || Hash(target.Ship.Grid) != target.Ship.Checksum) throw new InvalidDataException("Снимок повреждён; сохранение оставлено для восстановления.");
        if (target.Phase == "redeeming")
        {
            if (target.Character != character) throw new InvalidOperationException("Завершите выкуп тем же персонажем.");
            if (target.PreserveUpgrades != preserveUpgrades) throw new InvalidOperationException("Завершите выкуп с ранее выбранными условиями.");
            return target;
        }
        if (!preserveUpgrades && target.Ship.FreeReturnDeadline(shift) is { } deadline)
        {
            if (now < deadline)
                throw new InvalidOperationException($"Бесплатный возврат будет доступен через {Math.Ceiling((deadline - now).TotalSeconds):0} сек.");
            // A failed free return leaves the slot stored without a pending payment or a character lock.
            return target;
        }
        if (preserveUpgrades && !target.Ship.UpgradesPreserved)
            throw new InvalidOperationException("В этом старом сохранении улучшения уже были сброшены. Доступен обычный выкуп.");
        var price = ParkingRules.RedemptionPrice(target.Ship.OriginalPrice, preserveUpgrades);
        var operation = Guid.NewGuid();
        using var cmd = Command(db, "UPDATE parking_slots SET phase='redeeming',operation=$operation,character=$character,paid=0,preserve_upgrades=$preserve,redemption_price=$price WHERE id=$id AND owner=$owner AND phase='stored'",
            ("$operation", operation.ToString()), ("$character", character), ("$preserve", preserveUpgrades ? 1 : 0), ("$price", price),
            ("$id", slot.ToString()), ("$owner", owner.ToString()));
        if (cmd.ExecuteNonQuery() != 1) throw new InvalidOperationException("Выкуп уже обрабатывается.");
        return target with { Phase = "redeeming", Redemption = operation, Character = character, Paid = false,
            PreserveUpgrades = preserveUpgrades, RedemptionPrice = price };
    }
    public void MarkPaid(Guid owner, Guid slot) => Execute("UPDATE parking_slots SET paid=1 WHERE owner=$owner AND id=$id AND phase='redeeming'", ("$owner", owner.ToString()), ("$id", slot.ToString()));
    public void CompleteRedeem(Guid owner, Guid slot)
    {
        // The publication fence must stay synchronous. Read only the identity,
        // without materializing another large managed copy of the complete ship.
        Guid? identity;
        using (var read = Command("SELECT json_extract(COALESCE(summary,ship),'$.Identity') FROM parking_slots WHERE owner=$owner AND id=$id",
                   ("$owner", owner.ToString()), ("$id", slot.ToString())))
        using (var reader = read.ExecuteReader())
        {
            if (!reader.Read()) throw new InvalidOperationException("Это место вам не принадлежит.");
            identity = reader.IsDBNull(0) ? null : Guid.Parse(reader.GetString(0));
        }
        using var cmd = Command("UPDATE parking_slots SET ship=NULL,phase='empty',operation='',character=-1,paid=0,preserve_upgrades=0,redemption_price=0 WHERE id=$id AND owner=$owner AND phase='redeeming' AND paid=1",
            ("$owner", owner.ToString()), ("$id", slot.ToString()));
        if (cmd.ExecuteNonQuery() != 1) throw new InvalidOperationException("Выкуп не оплачен.");
        if (identity is { } released) ReleaseStoredVessel(released);
    }

    public void CompleteFreeReturn(Guid owner, Guid slot, StoredShuttle ship, Guid shift, TimeSpan now)
    {
        if (ship.FreeReturnDeadline(shift) is not { } deadline || now < deadline)
            throw new InvalidOperationException("Бесплатный возврат недоступен.");
        using var cmd = Command("""
            UPDATE parking_slots SET ship=NULL,phase='empty',operation='',character=-1,paid=0,preserve_upgrades=0,redemption_price=0
            WHERE id=$id AND owner=$owner AND phase='stored'
                AND json_extract(ship,'$.Identity')=$ship AND json_extract(ship,'$.SavedShift')=$shift AND json_extract(ship,'$.Checksum')=$checksum
            """, ("$id", slot.ToString()), ("$owner", owner.ToString()), ("$ship", ship.Identity.ToString()),
            ("$shift", shift.ToString()), ("$checksum", ship.Checksum));
        if (cmd.ExecuteNonQuery() != 1) throw new InvalidOperationException("Сохранение шаттла изменилось.");
        ReleaseStoredVessel(ship.Identity);
    }
    private SqliteCommand Command(string sql, params (string Key, object Value)[] values)
        => Command(_db, sql, values);

    private static SqliteCommand Command(SqliteConnection db, string sql, params (string Key, object Value)[] values)
    {
        var cmd = db.CreateCommand(); cmd.CommandText = sql;
        foreach (var (key, value) in values) cmd.Parameters.AddWithValue(key, value);
        return cmd;
    }
    private void Execute(string sql, params (string Key, object Value)[] values) { using var cmd = Command(sql, values); cmd.ExecuteNonQuery(); }
    public void Dispose()
    {
        StopSlotSummaryBackfill();
        try { _originScan?.GetAwaiter().GetResult(); } catch { /* Startup failure is reported by the parking system. */ }
        _db.Dispose();
    }
}
