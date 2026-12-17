using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using Content.Shared._DeepLagoon.ShuttleParking;
using Microsoft.Data.Sqlite;

namespace Content.Server._DeepLagoon.ShuttleParking;

public sealed partial class ParkingStore
{
    /// <summary>The worker owns immutable data and a separate connection; no ECS or live connection access.</summary>
    public Task SaveAsync(Guid owner, Guid slot, StoredShuttle ship, ParkingPayout? payout = null)
        => WriteSave(owner, slot, ship, payout, captureChecksum: false);

    internal Task SaveCapturedAsync(Guid owner, Guid slot, StoredShuttle ship, ParkingPayout? payout = null)
        => WriteSave(owner, slot, ship, payout, captureChecksum: true);

    internal Task SaveRoundEndAsync(Guid owner, Guid slot, StoredShuttle ship, ParkingPayout? payout, FreeParkingSnapshot? source)
        => WriteSave(owner, slot, ship with { SavedShift = Guid.Empty, FreeReturnAt = null }, payout,
            captureChecksum: true, roundEnd: true, source: source);

    private Task WriteSave(Guid owner, Guid slot, StoredShuttle ship, ParkingPayout? payout, bool captureChecksum,
        bool roundEnd = false, FreeParkingSnapshot? source = null)
    {
        var connectionString = _connectionString;
        return Task.Run(() =>
        {
            var checksum = Hash(ship.Grid);
            if (ship.Version != 1 || ship.Identity == Guid.Empty || ship.Grid.Length > 32_000_000
                || !captureChecksum && ship.Checksum != checksum) throw new InvalidDataException("Некорректный снимок шаттла.");
            if (captureChecksum) ship = ship with { Checksum = checksum };
            ParkingRules.RedemptionPrice(ship.OriginalPrice);
            var json = JsonSerializer.Serialize(ship);
            using var db = new SqliteConnection(connectionString);
            db.Open();
            using (var settings = db.CreateCommand())
            {
                settings.CommandText = "PRAGMA synchronous=FULL; PRAGMA busy_timeout=5000;";
                settings.ExecuteNonQuery();
            }
            using var transaction = db.BeginTransaction(deferred: false);
            if (source != null)
            {
                if (source.Identity != ship.Identity || source.Owner != owner || source.Profile != ship.OwnerProfile ||
                    source.OriginFaction != ship.OriginFaction)
                    throw new InvalidDataException("Free-parking transfer owner or hull changed.");
                using var check = db.CreateCommand();
                check.Transaction = transaction;
                check.CommandText = """
                    SELECT 1 FROM free_parking WHERE identity=$identity AND owner=$owner AND character=$character
                        AND revision=$revision AND phase='pending_transfer'
                        AND json_extract(metadata,'$.Profile')=$profile AND json_extract(metadata,'$.OriginFaction') IS $faction
                    """;
                check.Parameters.AddWithValue("$identity", source.Identity.ToString());
                check.Parameters.AddWithValue("$owner", source.Owner.ToString());
                check.Parameters.AddWithValue("$character", source.Character);
                check.Parameters.AddWithValue("$revision", source.Revision.ToString());
                check.Parameters.AddWithValue("$profile", source.Profile);
                check.Parameters.AddWithValue("$faction", (object?) source.OriginFaction ?? DBNull.Value);
                if (check.ExecuteScalar() == null) throw new InvalidOperationException("Free-parking transfer source changed.");
            }
            using var save = db.CreateCommand();
            save.Transaction = transaction;
            save.CommandText = """
                UPDATE parking_slots SET ship=$ship,phase=$phase
                WHERE id=$id AND owner=$owner AND phase='empty' AND ship IS NULL AND category >= $category
                """;
            if (roundEnd)
            {
                save.CommandText += """

                    AND NOT EXISTS(SELECT 1 FROM parking_slots WHERE ship IS NOT NULL AND json_extract(ship,'$.Identity')=$identity)
                    """;
                save.Parameters.AddWithValue("$identity", ship.Identity.ToString());
            }
            save.Parameters.AddWithValue("$ship", json);
            save.Parameters.AddWithValue("$phase", roundEnd ? "stored" : "saving");
            save.Parameters.AddWithValue("$id", slot.ToString());
            save.Parameters.AddWithValue("$owner", owner.ToString());
            save.Parameters.AddWithValue("$category", ship.Category);
            if (save.ExecuteNonQuery() != 1) throw new InvalidOperationException("Место уже занято или не подходит шаттлу.");
            ArchiveSnapshot(db, transaction, owner, ship);
            if (payout != null)
            {
                using var receipt = db.CreateCommand();
                receipt.Transaction = transaction;
                receipt.CommandText = "INSERT INTO parking_payouts(id,owner,character,amount,metadata) VALUES($id,$owner,$character,$amount,$metadata) ON CONFLICT(id) DO NOTHING";
                receipt.Parameters.AddWithValue("$id", payout.Id.ToString());
                receipt.Parameters.AddWithValue("$owner", payout.Owner.ToString());
                receipt.Parameters.AddWithValue("$character", payout.Character);
                receipt.Parameters.AddWithValue("$amount", payout.Amount);
                receipt.Parameters.AddWithValue("$metadata", JsonSerializer.Serialize(payout));
                receipt.ExecuteNonQuery();
            }
            // Paid storage supersedes the crash copy in the same transaction. A crash cannot expose both.
            using (var free = db.CreateCommand())
            {
                free.Transaction = transaction;
                free.CommandText = "DELETE FROM free_parking_assets WHERE identity=$identity; DELETE FROM free_parking_pending WHERE identity=$identity; DELETE FROM free_parking WHERE identity=$identity";
                free.Parameters.AddWithValue("$identity", ship.Identity.ToString()); free.ExecuteNonQuery();
            }
            transaction.Commit();
            ReserveStoredVessel(ship);
            if (source != null)
            {
                // A failed file deletion cannot undo or retry the committed transfer.
                try { File.Delete(FreeParkingFile(source)); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        });
    }

    public Task FinishSaveAsync(Guid owner, Guid slot, TimeSpan freeReturnAt)
    {
        var connectionString = _connectionString;
        return Task.Run(() =>
        {
            using var db = new SqliteConnection(connectionString);
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "PRAGMA synchronous=FULL; PRAGMA busy_timeout=5000;";
            command.ExecuteNonQuery();
            command.CommandText = """
                UPDATE parking_slots SET phase='stored',ship=json_set(ship,'$.FreeReturnAt',$deadline)
                WHERE owner=$owner AND id=$id AND phase='saving'
                """;
            command.Parameters.AddWithValue("$owner", owner.ToString());
            command.Parameters.AddWithValue("$id", slot.ToString());
            command.Parameters.AddWithValue("$deadline", freeReturnAt.ToString("c", System.Globalization.CultureInfo.InvariantCulture));
            command.ExecuteNonQuery();
        });
    }
}
