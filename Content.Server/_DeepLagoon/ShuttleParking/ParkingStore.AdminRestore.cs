using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;

namespace Content.Server._DeepLagoon.ShuttleParking;

public sealed partial class ParkingStore
{
    private const int MaxAdminSnapshotLength = 32_000_000;

    internal sealed record AdminRestoreSource(ShuttleBackup Backup, string? Export);
    internal sealed record AdminRestoreResult(Guid Slot, Guid Ship, bool Temporary, bool AlreadyApplied = false);
    internal sealed record AdminRestoreState(HashSet<Guid> Identities, bool Sold, AdminRestoreResult? Previous);

    private void InitializeAdminRestores() => Execute("""
        CREATE TABLE IF NOT EXISTS parking_admin_restores(
          owner TEXT NOT NULL, backup TEXT NOT NULL, source_identity TEXT NOT NULL, ship TEXT NOT NULL,
          slot TEXT NOT NULL, temporary INTEGER NOT NULL, actor TEXT NOT NULL, restored_at TEXT NOT NULL,
          PRIMARY KEY(owner,backup));
        CREATE INDEX IF NOT EXISTS parking_admin_restore_source ON parking_admin_restores(owner,source_identity);
        CREATE INDEX IF NOT EXISTS parking_admin_restore_place ON parking_admin_restores(slot) WHERE temporary=1;
        CREATE TRIGGER IF NOT EXISTS parking_admin_restore_redeemed AFTER UPDATE OF ship ON parking_slots
        WHEN OLD.phase='redeeming' AND OLD.paid=1 AND NEW.phase='empty' AND NEW.ship IS NULL
          AND EXISTS(SELECT 1 FROM parking_admin_restores r WHERE r.slot=NEW.id AND r.owner=NEW.owner AND r.temporary=1
                     AND r.ship=json_extract(OLD.ship,'$.Identity'))
        BEGIN
          DELETE FROM parking_slots WHERE id=NEW.id AND owner=NEW.owner;
        END;
        """);

    internal static bool IsAdminRestoreId(string value) => value.Length == 64 && value.All(char.IsAsciiHexDigit);

    internal async Task<AdminRestoreSource[]> FindAdminRestoreSources(Guid owner, string selector)
    {
        var id = IsAdminRestoreId(selector) ? selector.ToLowerInvariant() : "";
        var sources = await ReadAdminRestoreSources(owner, id).ConfigureAwait(false);
        return SelectAdminRestoreSources(sources, selector);
    }

    internal Task<AdminRestoreSource[]> ReadAdminRestoreSources(Guid owner, string id = "") => Task.Run(() =>
    {
        using var db = FreeParkingConnection();
        using var query = Command(db, """
            SELECT id,owner,identity,name,saved_at,category,price,vessel,kind FROM shuttle_backup_versions
            WHERE owner=$owner AND kind='snapshot' AND ($id='' OR id=$id)
            """, ("$owner", owner.ToString()), ("$id", id));
        var sources = new List<AdminRestoreSource>();
        using (var rows = query.ExecuteReader())
        {
            while (rows.Read())
                sources.Add(new(ReadBackup(rows), null));
        }

        if (id.Length == 0 || sources.Count == 0)
            sources.AddRange(ReadAdminExportIndex(owner, id));

        return sources.ToArray();
    });

    internal static AdminRestoreSource[] SelectAdminRestoreSources(AdminRestoreSource[] sources, string selector, int limit = 10)
    {
        var exact = IsAdminRestoreId(selector);
        // A requested name may belong to a prior version of a renamed hull.
        var matches = sources.Where(source => exact || source.Backup.Name.Contains(selector, StringComparison.OrdinalIgnoreCase))
            .Select(source => source.Backup.Identity).ToHashSet();

        // A duplicate SHA in the archive and an export describes the same grid. Prefer the archive on ties.
        return sources.Where(source => matches.Contains(source.Backup.Identity))
            .OrderByDescending(source => ParseAdminDate(source.Backup.SavedAt))
            .ThenBy(source => source.Export != null)
            .ThenBy(source => source.Backup.Id, StringComparer.Ordinal)
            .DistinctBy(source => source.Backup.Identity)
            .Take(limit).ToArray();
    }

    private IEnumerable<AdminRestoreSource> ReadAdminExportIndex(Guid owner, string id)
    {
        if (_compensationRoot == null)
            yield break;

        var directory = Path.Combine(_compensationRoot, "parking-round-exports");
        if (!Directory.Exists(directory) || IsAdminExportLink(directory))
            yield break;

        foreach (var round in Directory.EnumerateDirectories(directory, "round-*"))
        {
            if (IsAdminExportLink(round))
                continue;

            foreach (var manifest in Directory.EnumerateFiles(round, "*.json"))
                if (ReadAdminExport(manifest, owner, id) is { } source)
                    yield return source;

            var blocked = Path.Combine(round, "blocked-active");
            if (!Directory.Exists(blocked) || IsAdminExportLink(blocked))
                continue;

            foreach (var manifest in Directory.EnumerateFiles(blocked, "*.json"))
                if (ReadAdminExport(manifest, owner, id) is { } source)
                    yield return source;
        }
    }

    private static AdminRestoreSource? ReadAdminExport(string manifest, Guid owner, string requestedId)
    {
        try
        {
            if (IsAdminExportLink(manifest) || new FileInfo(manifest).Length > 64_000)
                return null;

            using var json = JsonDocument.Parse(File.ReadAllText(manifest));
            var data = json.RootElement;
            if (data.GetProperty("Owner").GetGuid() != owner)
                return null;

            var id = data.GetProperty("Checksum").GetString()?.ToLowerInvariant();
            var name = data.GetProperty("Name").GetString();
            var identity = data.GetProperty("Identity").GetGuid();
            var price = data.GetProperty("OriginalPrice").GetInt32();
            if (id == null || !IsAdminRestoreId(id) || string.IsNullOrWhiteSpace(name) || identity == Guid.Empty || price <= 0 ||
                (requestedId.Length != 0 && id != requestedId))
                return null;

            var file = Path.ChangeExtension(manifest, ".yml");
            if (!File.Exists(file) || IsAdminExportLink(file) || new FileInfo(file).Length > MaxAdminSnapshotLength)
                return null;

            using var reader = File.OpenText(file);
            var header = new char[4096];
            var date = SnapshotDate(new string(header, 0, reader.ReadBlock(header, 0, header.Length)));
            var vessel = data.TryGetProperty("Vessel", out var prototype) ? prototype.GetString() : null;
            return new(new ShuttleBackup(id, owner, identity, name, date, -1, price, vessel), file);
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException or
            InvalidOperationException or FormatException or KeyNotFoundException)
        {
            return null;
        }
    }

    private static bool IsAdminExportLink(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    internal static DateTimeOffset ParseAdminDate(string value) => DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
        DateTimeStyles.AssumeUniversal, out var time) ? time : DateTimeOffset.MinValue;

    internal async Task<StoredShuttle> ReadAdminRestoreSnapshot(AdminRestoreSource source)
    {
        var backup = source.Backup;
        if (source.Export is not { } export)
        {
            var data = await ReadShuttleBackupAsync(backup.Owner, backup.Id).ConfigureAwait(false);
            if (data.Backup != backup)
                throw new InvalidDataException("Метаданные снимка изменились.");
            return await Task.Run(() => JsonSerializer.Deserialize<StoredShuttle>(data.Payload)
                ?? throw new InvalidDataException("Снимок пуст."));
        }

        return await Task.Run(() =>
        {
            if (IsAdminExportLink(export) || IsAdminExportLink(Path.GetDirectoryName(export)!) ||
                new FileInfo(export).Length > MaxAdminSnapshotLength)
                throw new InvalidDataException("Путь или размер экспорта изменился.");

            return new StoredShuttle(backup.Identity, backup.Name, "", backup.Category, backup.Price,
                File.ReadAllText(export), backup.Id.ToUpperInvariant(), Vessel: backup.Vessel);
        });
    }

    internal Task<AdminRestoreState> ReadAdminRestoreState(ShuttleBackup source) => Task.Run(() =>
    {
        using var db = FreeParkingConnection();
        return ReadAdminRestoreState(db, null, source);
    });

    private static AdminRestoreState ReadAdminRestoreState(SqliteConnection db, SqliteTransaction? tx, ShuttleBackup source)
    {
        var identities = new HashSet<Guid> { source.Identity };
        AdminRestoreResult? previous = null;
        using (var rows = Command(db, """
            SELECT backup,ship,slot,temporary FROM parking_admin_restores WHERE owner=$owner AND source_identity=$source
            """, ("$owner", source.Owner.ToString()), ("$source", source.Identity.ToString())))
        {
            rows.Transaction = tx;
            using var reader = rows.ExecuteReader();
            while (reader.Read())
            {
                var ship = Guid.Parse(reader.GetString(1));
                identities.Add(ship);
                if (reader.GetString(0) == source.Id)
                    previous = new(Guid.Parse(reader.GetString(2)), ship, reader.GetBoolean(3), AlreadyApplied: true);
            }
        }

        var sold = CompensationScalar(db, tx, """
            SELECT 1 WHERE EXISTS(SELECT 1 FROM parking_payouts WHERE id=$id AND owner=$owner)
              OR EXISTS(SELECT 1 FROM parking_retired_ships WHERE identity=$id AND owner=$owner)
            """, ("$id", source.Identity.ToString()), ("$owner", source.Owner.ToString())) != null;
        return new(identities, sold, previous);
    }

    internal Task<AdminRestoreResult> CommitAdminRestore(ShuttleBackup source, StoredShuttle ship, int character, string actor) => Task.Run(() =>
    {
        using var db = FreeParkingConnection();
        using var tx = db.BeginTransaction(deferred: false);
        var state = ReadAdminRestoreState(db, tx, source);
        if (state.Previous is { } previous)
            return previous;

        if (state.Sold && ship.Identity == source.Identity)
            throw new InvalidOperationException("Во время восстановления появилась запись о продаже. Повторите команду.");

        var owner = source.Owner.ToString();
        foreach (var identity in state.Identities.Append(ship.Identity).Distinct())
        {
            if (CompensationScalar(db, tx, """
                SELECT 1 WHERE EXISTS(SELECT 1 FROM parking_slots WHERE ship IS NOT NULL AND json_extract(ship,'$.Identity')=$id)
                  OR EXISTS(SELECT 1 FROM free_parking WHERE identity=$id)
                  OR EXISTS(SELECT 1 FROM free_parking_pending WHERE identity=$id)
                """, ("$id", identity.ToString())) != null)
                throw new InvalidOperationException("Этот шаттл или его копия уже числится на парковке.");
        }

        if (CompensationScalar(db, tx, "SELECT 1 FROM parking_purchases WHERE owner=$owner AND completed=0", ("$owner", owner)) != null)
            throw new InvalidOperationException("У игрока незавершённая покупка места.");

        // Older manual imports can have a new identity without an admin restoration receipt.
        if (CompensationScalar(db, tx, """
            SELECT 1 WHERE EXISTS(SELECT 1 FROM parking_slots WHERE owner=$owner AND ship IS NOT NULL
                AND json_extract(COALESCE(summary,ship),'$.Name')=$name COLLATE NOCASE)
              OR EXISTS(SELECT 1 FROM free_parking WHERE owner=$owner AND json_extract(metadata,'$.Name')=$name COLLATE NOCASE)
            """, ("$owner", owner), ("$name", ship.Name)) != null)
            throw new InvalidOperationException("У игрока уже есть шаттл с этим названием на парковке.");

        var place = CompensationScalar(db, tx, """
            SELECT id FROM parking_slots WHERE owner=$owner AND category >= $category
              AND phase='empty' AND ship IS NULL AND operation='' AND paid=0 ORDER BY category,id LIMIT 1
            """, ("$owner", owner), ("$category", ship.Category)) as string;
        var temporary = place == null;
        place ??= Guid.NewGuid().ToString();
        var payload = JsonSerializer.Serialize(ship);
        if (temporary)
            CompensationExecute(db, """
                INSERT INTO parking_slots(id,owner,category,ship,phase,operation,character,paid,preserve_upgrades,redemption_price)
                VALUES($slot,$owner,$category,$ship,'redeeming',$slot,$character,1,1,0)
                """, tx, ("$slot", place), ("$owner", owner), ("$category", ship.Category), ("$ship", payload), ("$character", character));
        else
            CompensationExecute(db, "UPDATE parking_slots SET ship=$ship,phase='stored' WHERE id=$slot", tx,
                ("$ship", payload), ("$slot", place));

        CompensationExecute(db, """
            INSERT INTO parking_admin_restores(owner,backup,source_identity,ship,slot,temporary,actor,restored_at)
            VALUES($owner,$backup,$source,$ship,$slot,$temporary,$actor,$time)
            """, tx, ("$owner", owner), ("$backup", source.Id), ("$source", source.Identity.ToString()),
            ("$ship", ship.Identity.ToString()), ("$slot", place), ("$temporary", temporary ? 1 : 0), ("$actor", actor),
            ("$time", DateTime.UtcNow.ToString("O")));
        ArchiveSnapshot(db, tx, source.Owner, ship, source.SavedAt);
        tx.Commit();
        ReserveStoredVessel(ship);
        return new(Guid.Parse(place), ship.Identity, temporary);
    });
}
