using System.IO;
using System.Security.Cryptography;

namespace Content.Server._DeepLagoon.Performance;

/// <summary>Disk operations for round-local space and surface snapshots.</summary>
internal static class RuntimeSnapshotFiles
{
    // The retirement queue can take minutes to drain. Keep the second copy
    // until the replacement graph is completely published, not just parsed.
    internal static void VerifyAndBackUp(string path, string hash)
    {
        var backup = path + ".bak";
        using (var source = File.OpenRead(path))
        using (var target = new FileStream(backup, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            source.CopyTo(target);
            target.Flush(true);
        }
        using var check = OpenVerified(backup, hash);
    }

    internal static TextReader Open(string path, string hash)
    {
        try { return OpenVerified(path, hash); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return OpenVerified(path + ".bak", hash);
        }
    }

    internal static TextReader OpenVerified(string path, string hash)
    {
        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        try
        {
            if (Convert.ToHexString(SHA256.HashData(file)) != hash)
                throw new InvalidDataException($"Snapshot checksum mismatch: {Path.GetFileName(path)}.");
            file.Position = 0;
            return new StreamReader(file);
        }
        catch { file.Dispose(); throw; }
    }

    internal static void Delete(string path)
    {
        File.Delete(path);
        File.Delete(path + ".bak");
        File.Delete(path + ".json");
        File.Delete(path + ".tmp");
        File.Delete(path + ".json.tmp");
    }
}
