using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace Content.Server._DeepLagoon.ShuttleParking;

internal enum FreeParkingDisposition : byte
{
    Sale,
    Settlement,
    Transfer,
}

internal sealed record FreeParkingSettlement(FreeParkingSnapshot Snapshot, FreeParkingDisposition Disposition);

public sealed partial class ParkingStore
{
    internal Guid? FindFreePaidSlot(Guid owner, int category)
    {
        using var command = Command("""
            SELECT id FROM parking_slots WHERE owner=$owner AND phase='empty' AND ship IS NULL AND category >= $category
            ORDER BY category, id LIMIT 1
            """, ("$owner", owner.ToString()), ("$category", category));
        return command.ExecuteScalar() is string id ? Guid.Parse(id) : null;
    }

    internal Guid? FindStoredPaidSlot(Guid owner, Guid identity)
    {
        using var command = Command("""
            SELECT id FROM parking_slots WHERE owner=$owner AND ship IS NOT NULL AND json_extract(ship,'$.Identity')=$identity
            """, ("$owner", owner.ToString()), ("$identity", identity.ToString()));
        return command.ExecuteScalar() is string id ? Guid.Parse(id) : null;
    }

    internal FreeParkingSnapshot[] ReadFreeParkingForRoundEnd()
    {
        using var command = Command("SELECT metadata FROM free_parking WHERE phase IN ('stored','changing') ORDER BY rowid");
        using var reader = command.ExecuteReader();
        var snapshots = new List<FreeParkingSnapshot>();
        while (reader.Read()) snapshots.Add(JsonSerializer.Deserialize<FreeParkingSnapshot>(reader.GetString(0))!);
        return snapshots.ToArray();
    }

    internal Task<FreeParkingSettlement[]> PendingFreeParkingSettlementsAsync() => Task.Run(() =>
    {
        using var db = FreeParkingConnection();
        using var command = db.CreateCommand();
        command.CommandText = """
            SELECT metadata,phase FROM free_parking
            WHERE phase IN ('pending_sale','pending_settlement','pending_transfer') ORDER BY rowid
            """;
        using var reader = command.ExecuteReader();
        var settlements = new List<FreeParkingSettlement>();
        while (reader.Read())
        {
            var disposition = reader.GetString(1) switch
            {
                "pending_transfer" => FreeParkingDisposition.Transfer,
                "pending_settlement" => FreeParkingDisposition.Settlement,
                _ => FreeParkingDisposition.Sale,
            };
            settlements.Add(new(JsonSerializer.Deserialize<FreeParkingSnapshot>(reader.GetString(0))!, disposition));
        }
        return settlements.ToArray();
    });

    internal void CopyPendingFreeParkingVessels(Dictionary<Guid, string> destination)
    {
        using var command = Command("""
            SELECT identity,json_extract(metadata,'$.Vessel') FROM free_parking
            WHERE phase IN ('pending_settlement','pending_transfer')
            """);
        using var reader = command.ExecuteReader();
        while (reader.Read())
            if (!reader.IsDBNull(1) && reader.GetString(1) is { Length: > 0 } vessel)
                destination[Guid.Parse(reader.GetString(0))] = vessel;
    }

    internal Task<bool> MarkFreeParkingDispositionAsync(FreeParkingSnapshot snapshot, FreeParkingDisposition disposition) =>
        MarkFreeParkingDispositionsAsync([new(snapshot, disposition)]);

    internal Task<bool> MarkFreeParkingDispositionsAsync(FreeParkingSettlement[] settlements) => FreeParkingWrite(db =>
    {
        using var transaction = db.BeginTransaction();
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE free_parking SET phase=$phase
            WHERE identity=$id AND revision=$revision AND owner=$owner AND character=$character
              AND phase IN ('stored','changing','pending_settlement')
            """;
        command.Parameters.Add("$phase", Microsoft.Data.Sqlite.SqliteType.Text);
        command.Parameters.Add("$id", Microsoft.Data.Sqlite.SqliteType.Text);
        command.Parameters.Add("$revision", Microsoft.Data.Sqlite.SqliteType.Text);
        command.Parameters.Add("$owner", Microsoft.Data.Sqlite.SqliteType.Text);
        command.Parameters.Add("$character", Microsoft.Data.Sqlite.SqliteType.Integer);
        foreach (var (snapshot, disposition) in settlements)
        {
            command.Parameters["$phase"].Value = disposition switch
            {
                FreeParkingDisposition.Transfer => "pending_transfer",
                FreeParkingDisposition.Settlement => "pending_settlement",
                _ => "pending_sale",
            };
            command.Parameters["$id"].Value = snapshot.Identity.ToString();
            command.Parameters["$revision"].Value = snapshot.Revision.ToString();
            command.Parameters["$owner"].Value = snapshot.Owner.ToString();
            command.Parameters["$character"].Value = snapshot.Character;
            if (command.ExecuteNonQuery() != 1)
                return false;
        }

        transaction.Commit();
        return true;
    });

    public Task<FreeParkingSnapshot[]> PendingFreeParkingSalesAsync() => Task.Run(() =>
    {
        using var db = FreeParkingConnection(); using var command = db.CreateCommand();
        command.CommandText = "SELECT metadata FROM free_parking WHERE phase='pending_sale'";
        using var reader = command.ExecuteReader(); var snapshots = new List<FreeParkingSnapshot>();
        while (reader.Read()) snapshots.Add(JsonSerializer.Deserialize<FreeParkingSnapshot>(reader.GetString(0))!);
        return snapshots.ToArray();
    });

    public Task MarkFreeParkingSalesAsync(FreeParkingSnapshot[] snapshots) =>
        MarkFreeParkingDispositionsAsync(snapshots.Select(s => new FreeParkingSettlement(s, FreeParkingDisposition.Sale)).ToArray());

    public Task CommitFreeParkingSaleAsync(FreeParkingSnapshot snapshot, ParkingPayout payout) => FreeParkingWrite(db =>
    {
        if (payout.Id != snapshot.Identity || payout.Owner != snapshot.Owner || payout.Character != snapshot.Character ||
            payout.ProfileId != snapshot.Profile || payout.Amount < 0) throw new InvalidOperationException("Invalid recovered parking sale receipt.");
        using var transaction = db.BeginTransaction(); using var command = db.CreateCommand(); command.Transaction = transaction;
        command.Parameters.AddWithValue("$id", snapshot.Identity.ToString()); command.Parameters.AddWithValue("$revision", snapshot.Revision.ToString());
        command.CommandText = "SELECT metadata FROM free_parking WHERE identity=$id AND revision=$revision AND phase='pending_sale'";
        if (command.ExecuteScalar() is not string json) throw new InvalidOperationException("Recovered parking sale changed.");
        var stored = JsonSerializer.Deserialize<FreeParkingSnapshot>(json)!;
        if (stored.Owner != snapshot.Owner || stored.Profile != snapshot.Profile) throw new InvalidOperationException("Recovered parking sale owner changed.");
        command.CommandText = "INSERT INTO parking_payouts(id,owner,character,amount,metadata) VALUES($id,$owner,$character,$amount,$metadata) ON CONFLICT(id) DO NOTHING";
        command.Parameters.AddWithValue("$owner", payout.Owner.ToString()); command.Parameters.AddWithValue("$character", payout.Character);
        command.Parameters.AddWithValue("$amount", payout.Amount); command.Parameters.AddWithValue("$metadata", JsonSerializer.Serialize(payout)); command.ExecuteNonQuery();
        command.CommandText = "DELETE FROM free_parking_assets WHERE identity=$id AND revision=$revision; DELETE FROM free_parking_pending WHERE identity=$id; DELETE FROM free_parking WHERE identity=$id AND revision=$revision";
        command.ExecuteNonQuery();
        RetireCrashIdentity(db, transaction, snapshot.Identity, snapshot.Owner);
        transaction.Commit();
        if (_freeParkingDirectory.Length > 0) File.Delete(FreeParkingFile(stored));
        return true;
    });
}
