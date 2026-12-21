using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Content.Server.Database;
using Microsoft.Data.Sqlite;
using YamlDotNet.Core;

namespace Content.Server._DeepLagoon.ShuttleParking;

public sealed record ShuttleBackup(string Id, Guid Owner, Guid Identity, string Name, string SavedAt,
    int Category, int Price, string? Vessel, string Kind = "snapshot");
public sealed record ShuttleBackupState(ShuttleBackup Backup, string State, bool Selected);
public sealed record ShuttleCompensationSlot(Guid Slot, Guid Owner, Guid Identity, int IncidentRound, string Backup, bool Voucher);

public sealed partial class ParkingStore
{
    private string? _compensationRoot;

    private void InitializeCompensationArchive(string path)
    {
        _compensationRoot = path == ":memory:" ? null : Path.GetDirectoryName(Path.GetFullPath(path));
        Execute("""
            CREATE TABLE IF NOT EXISTS shuttle_backup_versions(
              id TEXT PRIMARY KEY,owner TEXT NOT NULL,identity TEXT NOT NULL,name TEXT NOT NULL,
              saved_at TEXT NOT NULL,category INTEGER NOT NULL,price INTEGER NOT NULL,vessel TEXT,
              kind TEXT NOT NULL,payload TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS shuttle_backup_owner ON shuttle_backup_versions(owner,identity,saved_at);
            CREATE TABLE IF NOT EXISTS shuttle_compensation_incidents(
              id TEXT PRIMARY KEY,round INTEGER NOT NULL,crashed_at TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS shuttle_compensation_claims(
              owner TEXT NOT NULL,identity TEXT NOT NULL,consumed_round INTEGER NOT NULL DEFAULT 0,
              pending_round INTEGER NOT NULL DEFAULT 0,slot TEXT UNIQUE,backup TEXT,state TEXT NOT NULL DEFAULT 'available',
              voucher INTEGER NOT NULL DEFAULT 0,PRIMARY KEY(owner,identity));
            CREATE TABLE IF NOT EXISTS shuttle_backup_imports(source TEXT PRIMARY KEY,digest TEXT NOT NULL);
            CREATE TRIGGER IF NOT EXISTS shuttle_compensation_delivered AFTER UPDATE OF ship ON parking_slots
            WHEN OLD.ship IS NOT NULL AND NEW.ship IS NULL AND NEW.phase='empty'
              AND EXISTS(SELECT 1 FROM shuttle_compensation_claims c WHERE c.slot=NEW.id AND c.owner=NEW.owner
                AND c.state='reserved' AND c.identity=json_extract(OLD.ship,'$.Identity'))
            BEGIN
              UPDATE shuttle_compensation_claims SET consumed_round=pending_round,state='delivered'
                WHERE slot=NEW.id AND owner=NEW.owner AND state='reserved';
              DELETE FROM parking_slots WHERE id=NEW.id AND owner=NEW.owner;
            END;
            """);
        RetireLegacyCompensationPlaces();
        ResetCompensationReservations();
        InitializeSnapshotRetention();
    }

    // All writers (including imports and the separate parking connections) share the same
    // transaction as the trigger. saved_at is UTC in round-trip format, rowid breaks ties.
    private const string SnapshotRetentionSql = """
        CREATE TRIGGER IF NOT EXISTS shuttle_snapshot_retention
        AFTER INSERT ON shuttle_backup_versions WHEN NEW.kind='snapshot'
        BEGIN
          DELETE FROM shuttle_backup_versions WHERE rowid IN (
            SELECT rowid FROM shuttle_backup_versions
            WHERE owner=NEW.owner AND identity=NEW.identity AND kind='snapshot'
            ORDER BY saved_at DESC,rowid DESC LIMIT -1 OFFSET 4
          ) AND NOT EXISTS (
            SELECT 1 FROM shuttle_compensation_claims c
            WHERE c.owner=NEW.owner AND c.identity=NEW.identity AND c.state='reserved'
              AND c.backup=shuttle_backup_versions.id
          );
        END;
        CREATE TRIGGER IF NOT EXISTS shuttle_snapshot_release
        AFTER UPDATE OF state,backup ON shuttle_compensation_claims
        WHEN OLD.state='reserved' AND (NEW.state<>'reserved' OR NEW.backup IS NOT OLD.backup)
        BEGIN
          DELETE FROM shuttle_backup_versions WHERE id=OLD.backup AND kind='snapshot'
            AND owner=OLD.owner AND identity=OLD.identity AND rowid IN (
              SELECT rowid FROM shuttle_backup_versions
              WHERE owner=OLD.owner AND identity=OLD.identity AND kind='snapshot'
              ORDER BY saved_at DESC,rowid DESC LIMIT -1 OFFSET 4
            );
        END;
        """;

    private void InitializeSnapshotRetention()
    {
        Execute(SnapshotRetentionSql);
        // Reservations have already been reset. Only read keys, never the serialized grids.
        // Commit small batches so an interrupted upgrade can resume on the next open.
        using var select = Command("""
            SELECT id FROM (
              SELECT id, row_number() OVER (
                PARTITION BY owner,identity ORDER BY saved_at DESC,rowid DESC
              ) AS rank FROM shuttle_backup_versions WHERE kind='snapshot'
            ) WHERE rank>4
            """);
        var obsolete = new List<string>();
        using (var reader = select.ExecuteReader())
            while (reader.Read()) obsolete.Add(reader.GetString(0));
        foreach (var batch in obsolete.Chunk(16))
        {
            using var tx = _db.BeginTransaction();
            foreach (var id in batch)
                CompensationExecute(_db, "DELETE FROM shuttle_backup_versions WHERE id=$id AND kind='snapshot'", tx, ("$id", id));
            tx.Commit();
        }
    }

    private void RetireLegacyCompensationPlaces()
    {
        if (CompensationScalar(_db, "SELECT 1 FROM sqlite_master WHERE type='table' AND name='bot_shuttle_compensation'") == null) return;
        using var transaction = _db.BeginTransaction(deferred: false);
        // A temporary adapter's permissions must not survive as ordinary paid parking.
        CompensationExecute(_db, """
            DROP TRIGGER IF EXISTS bot_shuttle_compensation_delivered;
            DELETE FROM parking_slots WHERE paid=0 AND operation='' AND phase='stored'
              AND EXISTS(SELECT 1 FROM bot_shuttle_compensation old WHERE old.state='reserved'
                AND old.slot=parking_slots.id AND old.owner=parking_slots.owner
                AND old.identity=json_extract(parking_slots.ship,'$.Identity'));
            UPDATE bot_shuttle_compensation SET state='expired' WHERE state='reserved'
              AND NOT EXISTS(SELECT 1 FROM parking_slots p WHERE p.id=bot_shuttle_compensation.slot);
            """, transaction);
        transaction.Commit();
    }

    internal static int CompensationExecute(SqliteConnection db, string sql, SqliteTransaction? transaction = null,
        params (string Key, object? Value)[] values)
    {
        using var command = db.CreateCommand(); command.Transaction = transaction; command.CommandText = sql;
        foreach (var (key, value) in values) command.Parameters.AddWithValue(key, value ?? DBNull.Value);
        return command.ExecuteNonQuery();
    }

    private static object? CompensationScalar(SqliteConnection db, string sql, params (string Key, object? Value)[] values)
        => CompensationScalar(db, null, sql, values);

    private static object? CompensationScalar(SqliteConnection db, SqliteTransaction? transaction, string sql, params (string Key, object? Value)[] values)
    {
        using var command = db.CreateCommand(); command.Transaction = transaction; command.CommandText = sql;
        foreach (var (key, value) in values) command.Parameters.AddWithValue(key, value ?? DBNull.Value);
        return command.ExecuteScalar();
    }

    private static string SnapshotDate(string yaml)
    {
        var match = Regex.Match(yaml[..Math.Min(yaml.Length, 4096)], @"(?m)^  time: (.+)\r?$", RegexOptions.CultureInvariant);
        return DateTime.TryParse(match.Groups[1].Value.Trim('"', '\'', '\r', ' '), CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var saved)
            ? saved.ToString("O", CultureInfo.InvariantCulture) : "";
    }

    private static ShuttleBackup ReadBackup(SqliteDataReader reader) => new(reader.GetString(0), Guid.Parse(reader.GetString(1)),
        Guid.Parse(reader.GetString(2)), reader.GetString(3), reader.GetString(4), reader.GetInt32(5), reader.GetInt32(6),
        reader.IsDBNull(7) ? null : reader.GetString(7), reader.GetString(8));

    private static void ArchiveSnapshot(SqliteConnection db, SqliteTransaction? transaction, Guid owner, StoredShuttle ship,
        string? savedAt = null)
    {
        if (owner == Guid.Empty || ship == null || ship.Grid == null || ship.Checksum == null || ship.Name == null ||
            ship.Identity == Guid.Empty || ship.OriginalPrice <= 0 || ship.Grid.Length > 32_000_000 ||
            ship.Checksum != Hash(ship.Grid)) throw new InvalidDataException("Некорректная резервная копия шаттла.");
        var id = ship.Checksum.ToLowerInvariant();
        CompensationExecute(db, """
            INSERT INTO shuttle_backup_versions(id,owner,identity,name,saved_at,category,price,vessel,kind,payload)
            VALUES($id,$owner,$identity,$name,$date,$category,$price,$vessel,'snapshot',$payload) ON CONFLICT(id) DO NOTHING
            """, transaction, ("$id", id), ("$owner", owner.ToString()), ("$identity", ship.Identity.ToString()),
            ("$name", ship.Name), ("$date", savedAt ?? SnapshotDate(ship.Grid)), ("$category", Math.Clamp(ship.Category, 0, 4)),
            ("$price", ship.OriginalPrice), ("$vessel", ship.Vessel), ("$payload", JsonSerializer.Serialize(ship)));
    }

    /// <summary>Detached file/SQL work only. This never allocates a world grid or a parking place.</summary>
    public Task ImportShuttleBackupsAsync() => Task.Run(() =>
    {
        using var db = FreeParkingConnection();
        var candidates = new List<(string Slot, string Owner)>();
        using (var query = db.CreateCommand())
        {
            query.CommandText = "SELECT id,owner FROM parking_slots WHERE ship IS NOT NULL";
            using var reader = query.ExecuteReader();
            while (reader.Read()) candidates.Add((reader.GetString(0), reader.GetString(1)));
        }
        // Only one snapshot blob is materialized at a time, even on a large existing store.
        foreach (var (slot, owner) in candidates) TryImport(() =>
        {
            if (CompensationScalar(db, "SELECT ship FROM parking_slots WHERE id=$slot AND owner=$owner",
                ("$slot", slot), ("$owner", owner)) is string ship)
                TryArchive(Guid.Parse(owner), JsonSerializer.Deserialize<StoredShuttle>(ship)!);
        });
        if (_compensationRoot == null) return;
        using (var query = db.CreateCommand())
        {
            query.CommandText = "SELECT metadata FROM free_parking";
            using var reader = query.ExecuteReader();
            var snapshots = new List<string>();
            while (reader.Read()) snapshots.Add(reader.GetString(0));
            reader.Close();
            foreach (var metadata in snapshots) TryImport(() =>
            {
                var snapshot = JsonSerializer.Deserialize<FreeParkingSnapshot>(metadata) ?? throw new InvalidDataException("Invalid free parking metadata");
                var file = FreeParkingFile(snapshot);
                if (!File.Exists(file) || new FileInfo(file).Length > 32_000_000) return;
                var grid = File.ReadAllText(file);
                TryArchive(snapshot.Owner, new(snapshot.Identity, snapshot.Name, snapshot.OwnerName, Math.Clamp(snapshot.Category, 0, 4),
                    snapshot.OriginalPrice, grid, snapshot.Checksum, OwnerProfile: snapshot.Profile,
                    OriginFaction: snapshot.OriginFaction, Vessel: snapshot.Vessel, EquipmentSavedShift: snapshot.SavedShift));
            });
        }
        // Import trusted incident catalogs left by the former live adapter. The round number
        // is not an entitlement; only the permanent crash journal can authorize any delivery.
        var legacy = Path.Combine(_compensationRoot, "compensation");
        if (!Directory.Exists(legacy)) return;
        foreach (var directory in Directory.EnumerateDirectories(legacy)) TryImport(() =>
        {
            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) return;
            var catalog = Path.Combine(directory, "catalog.json");
            if (!File.Exists(catalog) || (File.GetAttributes(catalog) & FileAttributes.ReparsePoint) != 0 || new FileInfo(catalog).Length > 16_000_000) return;
            var text = File.ReadAllText(catalog); var digest = Hash(text);
            if (CompensationScalar(db, "SELECT 1 FROM shuttle_backup_imports WHERE source=$source AND digest=$digest",
                ("$source", catalog), ("$digest", digest)) != null) return;
            using var document = JsonDocument.Parse(text);
            var complete = true;
            foreach (var entry in document.RootElement.EnumerateArray()) complete &= TryImport(() =>
            {
                var id = entry.GetProperty("sha256").GetString() ?? "";
                if (id.Length != 64 || id.Any(c => !char.IsAsciiHexDigit(c))) throw new InvalidDataException("Invalid backup ID");
                var file = Path.Combine(directory, "snapshots", id + ".yml");
                if (!File.Exists(file) || (File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0 || new FileInfo(file).Length > 32_000_000) throw new InvalidDataException("Missing backup");
                var grid = File.ReadAllText(file);
                if (!Hash(grid).Equals(id, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Invalid checksum");
                var owner = entry.GetProperty("owner").GetGuid();
                var ship = new StoredShuttle(entry.GetProperty("identity").GetGuid(), entry.GetProperty("name").GetString() ?? "Шаттл", "",
                    entry.GetProperty("category").GetInt32(), entry.GetProperty("price").GetInt32(), grid, Hash(grid),
                    Vessel: entry.TryGetProperty("vessel", out var vessel) && vessel.ValueKind == JsonValueKind.String ? vessel.GetString() : null);
                TryArchive(owner, ship);
            });
            if (complete) CompensationExecute(db, "INSERT INTO shuttle_backup_imports VALUES($source,$digest) ON CONFLICT(source) DO UPDATE SET digest=excluded.digest",
                null, ("$source", catalog), ("$digest", digest));
        });
        void TryArchive(Guid owner, StoredShuttle ship)
        {
            if (ship == null || ship.Grid == null || ship.Checksum == null || ship.Name == null) throw new InvalidDataException("Invalid snapshot metadata");
            if (CompensationScalar(db, "SELECT 1 FROM shuttle_backup_versions WHERE id=$id", ("$id", ship.Checksum.ToLowerInvariant())) != null) return;
            // The account comes from the sole grid root, never from a passenger or the filename.
            var proof = ReadStoredOwnership(ship);
            if (proof.Owner == owner && proof.Identity == ship.Identity) ArchiveSnapshot(db, null, owner, ship);
        }
        static bool TryImport(Action action)
        {
            try { action(); return true; }
            catch (Exception error) when (error is JsonException or YamlException or InvalidDataException or FormatException or
                ArgumentException or InvalidOperationException or InvalidCastException or KeyNotFoundException or IOException or UnauthorizedAccessException) { return false; }
        }
    });

    public Task RegisterCompensationCrashesAsync(RecoveryRun[] crashes, RecoveryShipModel[] models) => Task.Run(() =>
    {
        using var db = FreeParkingConnection(); using var transaction = db.BeginTransaction(deferred: false);
        var valid = crashes.Where(run => run.Round > 0 && !run.RoundCompleted && (run.WasCrash || run.State == "crashed")).ToArray();
        foreach (var run in valid)
            CompensationExecute(db, "INSERT INTO shuttle_compensation_incidents VALUES($id,$round,$date) ON CONFLICT(id) DO NOTHING", transaction,
                ("$id", run.Identity.ToString()), ("$round", run.Round), ("$date", run.Heartbeat.ToUniversalTime().ToString("O")));
        // A delivery made by the old one-round adapter consumed the preceding incident,
        // not an incident occurring later in that delivery's own round.
        if (CompensationScalar(db, transaction, "SELECT 1 FROM sqlite_master WHERE type='table' AND name='bot_shuttle_compensation'") != null)
            CompensationExecute(db, """
                INSERT INTO shuttle_compensation_claims(owner,identity,consumed_round,state)
                SELECT old.owner,old.identity,MAX(incident.round),'delivered'
                FROM bot_shuttle_compensation old JOIN shuttle_compensation_incidents incident ON incident.round<old.round
                WHERE old.state='delivered' GROUP BY old.owner,old.identity
                ON CONFLICT(owner,identity) DO UPDATE SET consumed_round=MAX(consumed_round,excluded.consumed_round);
                """, transaction);
        var ids = valid.Select(run => run.Identity).ToHashSet();
        foreach (var model in models.Where(model => ids.Contains(model.Run) && model.Owner != Guid.Empty &&
                     model.Identity != Guid.Empty && model.State is "active" or "parked" or "voucher" or "redeeming"))
        {
            var identity = model.ParkingIdentity == Guid.Empty ? model.Identity : model.ParkingIdentity;
            var payload = JsonSerializer.Serialize(model);
            var id = Hash("model:" + model.Owner + ":" + identity + ":" + model.Vessel).ToLowerInvariant();
            var date = valid.First(run => run.Identity == model.Run).Heartbeat.ToUniversalTime().ToString("O");
            CompensationExecute(db, """
                INSERT INTO shuttle_backup_versions VALUES($id,$owner,$identity,$name,$date,4,$price,$vessel,'model',$payload)
                ON CONFLICT(id) DO NOTHING
                """, transaction, ("$id", id), ("$owner", model.Owner.ToString()), ("$identity", identity.ToString()),
                ("$name", model.Name), ("$date", date), ("$price", Math.Max(1, model.OriginalPrice)), ("$vessel", model.Vessel), ("$payload", payload));
        }
        transaction.Commit();
    });

    public int LatestCompensationCrashRound() => Convert.ToInt32(CompensationScalar(_db,
        "SELECT COALESCE(MAX(round),0) FROM shuttle_compensation_incidents"));

    public ShuttleBackupState[] ShuttleBackups(Guid owner, HashSet<Guid> live)
    {
        var latest = LatestCompensationCrashRound();
        if (latest == 0) return [];
        using var query = Command("""
            SELECT b.id,b.owner,b.identity,b.name,b.saved_at,b.category,b.price,b.vessel,b.kind,
              COALESCE(c.consumed_round,0),COALESCE(c.state,'available'),COALESCE(c.backup,'')
            FROM shuttle_backup_versions b LEFT JOIN shuttle_compensation_claims c ON c.owner=b.owner AND c.identity=b.identity
            WHERE b.owner=$owner AND (b.kind='snapshot' OR NOT EXISTS(
              SELECT 1 FROM shuttle_backup_versions archived WHERE archived.owner=b.owner AND archived.identity=b.identity AND archived.kind='snapshot'))
            ORDER BY b.name,b.saved_at DESC,b.rowid DESC
            """, ("$owner", owner.ToString()));
        var rows = new List<ShuttleBackupState>(); using var reader = query.ExecuteReader();
        while (reader.Read())
        {
            var backup = ReadBackup(reader);
            var state = reader.GetInt32(9) >= latest ? "delivered" : live.Contains(backup.Identity) ? "exists"
                : reader.GetString(10) == "reserved" ? "reserved" : "available";
            rows.Add(new(backup, state, state == "reserved" && reader.GetString(11) == backup.Id));
        }
        return rows.ToArray();
    }

    public Task<(ShuttleBackup Backup, string Payload)> ReadShuttleBackupAsync(Guid owner, string id) => Task.Run(() =>
    {
        using var db = FreeParkingConnection(); using var query = db.CreateCommand();
        query.CommandText = "SELECT id,owner,identity,name,saved_at,category,price,vessel,kind,payload FROM shuttle_backup_versions WHERE owner=$owner AND id=$id";
        query.Parameters.AddWithValue("$owner", owner.ToString()); query.Parameters.AddWithValue("$id", id);
        using var reader = query.ExecuteReader();
        if (!reader.Read()) throw new InvalidOperationException("Эта копия не принадлежит вашему аккаунту.");
        return (ReadBackup(reader), reader.GetString(9));
    });

    public HashSet<Guid> StoredCompensationBlockingIdentities()
    {
        using var query = Command("SELECT json_extract(COALESCE(summary,ship),'$.Identity') FROM parking_slots WHERE ship IS NOT NULL AND id NOT IN(SELECT slot FROM shuttle_compensation_claims WHERE slot IS NOT NULL AND state='reserved')");
        var result = new HashSet<Guid>(); using var reader = query.ExecuteReader();
        while (reader.Read()) if (!reader.IsDBNull(0) && Guid.TryParse(reader.GetString(0), out var id)) result.Add(id);
        return result;
    }

    public ShuttleCompensationSlot? CompensationSlot(Guid owner, Guid slot)
    {
        using var query = Command("SELECT identity,pending_round,backup,voucher FROM shuttle_compensation_claims WHERE owner=$owner AND slot=$slot AND state='reserved'",
            ("$owner", owner.ToString()), ("$slot", slot.ToString()));
        using var reader = query.ExecuteReader();
        return reader.Read() ? new(slot, owner, Guid.Parse(reader.GetString(0)), reader.GetInt32(1), reader.GetString(2), reader.GetBoolean(3)) : null;
    }

    public Task<Guid?> ReserveShuttleCompensationAsync(Guid owner, string backupId, StoredShuttle ship, bool voucher) => Task.Run(() =>
    {
        using var db = FreeParkingConnection(); using var transaction = db.BeginTransaction(deferred: false);
        var latest = Convert.ToInt32(CompensationScalar(db, transaction, "SELECT COALESCE(MAX(round),0) FROM shuttle_compensation_incidents"));
        if (latest == 0) throw new InvalidOperationException("Краш игрового раунда не зафиксирован; компенсация недоступна.");
        if (CompensationScalar(db, transaction, "SELECT 1 FROM shuttle_backup_versions WHERE id=$id AND owner=$owner AND identity=$identity",
            ("$id", backupId), ("$owner", owner.ToString()), ("$identity", ship.Identity.ToString())) == null)
            throw new InvalidOperationException("Резервная копия изменилась.");
        var consumed = Convert.ToInt32(CompensationScalar(db, transaction, "SELECT COALESCE(MAX(consumed_round),0) FROM shuttle_compensation_claims WHERE owner=$owner AND identity=$identity",
            ("$owner", owner.ToString()), ("$identity", ship.Identity.ToString())));
        if (consumed >= latest) return (Guid?) null;
        var prior = CompensationScalar(db, transaction, "SELECT slot FROM shuttle_compensation_claims WHERE owner=$owner AND identity=$identity AND state='reserved'",
            ("$owner", owner.ToString()), ("$identity", ship.Identity.ToString())) as string;
        var slot = prior == null ? Guid.NewGuid() : Guid.Parse(prior);
        if (CompensationScalar(db, transaction, "SELECT 1 FROM parking_slots WHERE ship IS NOT NULL AND json_extract(COALESCE(summary,ship),'$.Identity')=$identity AND id<>$slot",
            ("$identity", ship.Identity.ToString()), ("$slot", slot.ToString())) != null)
            throw new InvalidOperationException("Этот шаттл уже существует на парковке.");
        // A crash copy in free_parking is source data, not a second live ship. Its transfer
        // and the compensation place commit together. Retain the selected version until release.
        CompensationExecute(db, "DELETE FROM free_parking_assets WHERE identity=$identity; DELETE FROM free_parking_pending WHERE identity=$identity; DELETE FROM free_parking WHERE identity=$identity", transaction,
            ("$identity", ship.Identity.ToString()));
        if (prior == null)
            CompensationExecute(db, "INSERT INTO parking_slots(id,owner,category,ship,phase) VALUES($slot,$owner,$category,$ship,'stored')", transaction,
                ("$slot", slot.ToString()), ("$owner", owner.ToString()), ("$category", ship.Category), ("$ship", JsonSerializer.Serialize(ship)));
        else if (CompensationExecute(db, "UPDATE parking_slots SET ship=$ship,category=$category WHERE id=$slot AND owner=$owner AND phase='stored' AND paid=0 AND operation=''", transaction,
            ("$ship", JsonSerializer.Serialize(ship)), ("$category", ship.Category), ("$slot", slot.ToString()), ("$owner", owner.ToString())) != 1)
            throw new InvalidOperationException("Выдача уже началась; повторите её через консоль парковки.");
        CompensationExecute(db, """
            INSERT INTO shuttle_compensation_claims(owner,identity,pending_round,slot,backup,state,voucher)
            VALUES($owner,$identity,$round,$slot,$backup,'reserved',$voucher)
            ON CONFLICT(owner,identity) DO UPDATE SET pending_round=excluded.pending_round,slot=excluded.slot,
              backup=excluded.backup,state='reserved',voucher=excluded.voucher
            """, transaction, ("$owner", owner.ToString()), ("$identity", ship.Identity.ToString()), ("$round", latest),
            ("$slot", slot.ToString()), ("$backup", backupId), ("$voucher", voucher ? 1 : 0));
        transaction.Commit(); ReserveStoredVessel(ship); return (Guid?) slot;
    });

    public Task CancelShuttleCompensationAsync(Guid owner, Guid identity, Guid slot) => Task.Run(() =>
    {
        using var db = FreeParkingConnection(); using var transaction = db.BeginTransaction(deferred: false);
        var removed = CompensationExecute(db, """
            DELETE FROM parking_slots WHERE id=$slot AND owner=$owner AND phase='stored' AND paid=0 AND operation=''
              AND json_extract(ship,'$.Identity')=$identity AND EXISTS(SELECT 1 FROM shuttle_compensation_claims
                WHERE slot=$slot AND owner=$owner AND identity=$identity AND state='reserved');
            """, transaction, ("$slot", slot.ToString()), ("$owner", owner.ToString()), ("$identity", identity.ToString()));
        CompensationExecute(db, """
            UPDATE shuttle_compensation_claims SET state='available',slot=NULL,backup=NULL,pending_round=0
              WHERE slot=$slot AND owner=$owner AND identity=$identity AND state='reserved'
                AND NOT EXISTS(SELECT 1 FROM parking_slots WHERE id=$slot);
            """, transaction, ("$slot", slot.ToString()), ("$owner", owner.ToString()), ("$identity", identity.ToString()));
        transaction.Commit(); if (removed == 1) ReleaseStoredVessel(identity);
    });

    /// <summary>Remove only unused request places. The incident and unused rights never expire.</summary>
    public void ResetCompensationReservations()
    {
        using var transaction = _db.BeginTransaction(deferred: false);
        var identities = new List<Guid>();
        using (var query = _db.CreateCommand())
        {
            query.Transaction = transaction; query.CommandText = "SELECT identity FROM shuttle_compensation_claims WHERE state='reserved'";
            using var reader = query.ExecuteReader(); while (reader.Read()) identities.Add(Guid.Parse(reader.GetString(0)));
        }
        CompensationExecute(_db, """
            DELETE FROM parking_slots WHERE id IN (SELECT c.slot FROM shuttle_compensation_claims c WHERE c.state='reserved'
              AND c.owner=parking_slots.owner AND c.identity=json_extract(parking_slots.ship,'$.Identity'));
            UPDATE shuttle_compensation_claims SET state='available',slot=NULL,backup=NULL,pending_round=0 WHERE state='reserved';
            """, transaction);
        transaction.Commit(); foreach (var identity in identities) ReleaseStoredVessel(identity);
    }
}
