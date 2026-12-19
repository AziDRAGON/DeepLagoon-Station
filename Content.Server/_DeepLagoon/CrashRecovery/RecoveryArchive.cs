using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using Content.Server.Database;
using Microsoft.Data.Sqlite;

namespace Content.Server._DeepLagoon.CrashRecovery;

/// <summary>Read the offline Main backup without attaching it to the live journal or reopening a completed run.</summary>
public static class RecoveryArchive
{
    public const int Round = 236;
    public const string FileName = "manual-items-236.db";

    public static byte[] Pack(RecoveryAsset[] assets)
    {
        using var buffer = new MemoryStream();
        using (var compression = new BrotliStream(buffer, CompressionLevel.Fastest))
            JsonSerializer.Serialize(compression, assets);
        return buffer.ToArray();
    }

    public static RecoveryAsset[] Unpack(byte[]? packed)
    {
        if (packed == null) return [];
        using var buffer = new MemoryStream(packed, writable: false);
        using var stream = new BrotliStream(buffer, CompressionMode.Decompress);
        return JsonSerializer.Deserialize<RecoveryAsset[]>(stream) ?? throw new InvalidDataException();
    }

    private static SqliteConnection Open(string path, out RecoveryRun run)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false,
        }.ToString());
        try
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT value FROM metadata WHERE key='source_head' AND (SELECT value FROM metadata WHERE key='scope')='main'";
            run = JsonSerializer.Deserialize<RecoveryRun>((string?) cmd.ExecuteScalar() ?? "") ?? throw new InvalidDataException();
            if (run.Round != Round || run.Identity == Guid.Empty) throw new InvalidDataException("Неверный архив Main.");
            return db;
        }
        catch { db.Dispose(); throw; }
    }

    public static Dictionary<int, int> List(string path, Guid user)
    {
        using var db = Open(path, out _);
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT profile,count(*) FROM assets WHERE owner=$user AND location=0 AND kind IN ('item','research') GROUP BY profile";
        cmd.Parameters.AddWithValue("$user", user.ToString());
        using var reader = cmd.ExecuteReader();
        var result = new Dictionary<int, int>();
        while (reader.Read()) result.Add(reader.GetInt32(0), reader.GetInt32(1));
        return result;
    }

    public static (RecoveryRun Run, RecoveryAsset[] Assets, Dictionary<Guid, string> Bases) Load(
        string path, Guid user, int profile, HashSet<Guid> persisted)
    {
        using var db = Open(path, out var run);
        using var cmd = db.CreateCommand();
        // An ancestor may have changed owner after a child was last captured. Read the connected
        // trees, normalize first, then select only this account's currently carried property.
        cmd.CommandText = """
            WITH RECURSIVE wanted(identity) AS (
                SELECT identity FROM assets WHERE owner=$user AND profile=$profile AND location=0
                UNION SELECT a.identity FROM assets a JOIN wanted w ON a.parent=w.identity
                UNION SELECT a.parent FROM assets a JOIN wanted w ON a.identity=w.identity WHERE a.parent IS NOT NULL
            )
            SELECT a.payload FROM wanted w JOIN assets a USING(identity) LIMIT 32769
            """;
        cmd.Parameters.AddWithValue("$user", user.ToString());
        cmd.Parameters.AddWithValue("$profile", profile);
        var rows = new List<RecoveryAsset>();
        using (var reader = cmd.ExecuteReader())
            while (reader.Read())
            {
                var asset = JsonSerializer.Deserialize<RecoveryAsset>(reader.GetString(0)) ?? throw new InvalidDataException();
                rows.Add(persisted.Contains(asset.Identity) ? asset with { Location = RecoveryLocation.Persistent } : asset);
            }
        if (rows.Count > 32768) throw new InvalidDataException("Слишком большой граф имущества.");
        var selected = CrashRecoveryOperations.Normalize(rows.ToArray()).Where(a => a.User == user && a.Profile == profile &&
            a.Insured && a.Location == RecoveryLocation.Carried && a.Kind is "item" or "research").ToArray();
        using var find = db.CreateCommand();
        find.CommandText = "SELECT payload FROM assets WHERE identity=$id AND location IN (1,2)";
        var id = find.Parameters.Add("$id", SqliteType.Text);
        var bases = RecoverySuitRepair.MissingBases(selected, identity =>
        {
            id.Value = identity.ToString();
            return !persisted.Contains(identity) && find.ExecuteScalar() is string json ? JsonSerializer.Deserialize<RecoveryAsset>(json) : null;
        });
        return (run, selected, bases);
    }
}
