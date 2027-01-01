using AIEngine.Core;
using Microsoft.Data.Sqlite;
using System.Security.Cryptography;
using System.Text.Json;
namespace AIEngine.Data;

public sealed partial class ExperienceStore
{
    sealed record SnapshotIndex(long Events, string ReplayInputs, Dictionary<string, BundleFile> Files);
    static (long Count, string Digest) Fingerprint(SqliteConnection c)
    {
        using var query = c.CreateCommand();
        query.CommandText = "SELECT project,eid,payload FROM events ORDER BY project,eid";
        using var reader = query.ExecuteReader();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long n = 0;
        while (reader.Read())
        {
            hash.AppendData(JsonSerializer.SerializeToUtf8Bytes(new[] { reader.GetString(0), reader.GetString(1), reader.GetString(2) }));
            n++;
        }
        return (n, Convert.ToHexString(hash.GetHashAndReset()));
    }
    static BundleFile Inspect(string file)
    {
        using var input = File.OpenRead(file);
        return new(input.Length, Convert.ToHexString(SHA256.HashData(input)));
    }
    static void VerifyReferences(SqliteConnection c, string dir)
    {
        using var query = c.CreateCommand();
        query.CommandText = """
          SELECT project,current_bundle FROM releases UNION SELECT project,previous_bundle FROM releases
          UNION SELECT project,candidate FROM evaluations WHERE scope LIKE 'clone-v1/%'
          """;
        using var reader = query.ExecuteReader();
        while (reader.Read())
        {
            if (reader.IsDBNull(1) || reader.GetString(1) == "mechanical") continue;
            var project = reader.GetString(0);
            var revision = reader.GetString(1);
            if (Bundle.Verify(Bundle.DirectoryFor(dir, project, revision), revision).Project != project)
                throw new InvalidDataException("Bundle project mismatch");
        }
    }

    public string BackupSnapshot(string destination)
    {
        var source = Path.GetDirectoryName(Path.GetFullPath(db.DataSource))!;
        var target = Path.Combine(Path.GetFullPath(destination), Guid.NewGuid().ToString("N"));
        foreach (string folder in new[] { "models", "bundles", "events", "manifests" })
            if (target.StartsWith(Path.Combine(source, folder) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Backup destination inside source subtree");
        var temp = Directory.CreateDirectory(target + ".partial").FullName;
        using var gate = db.BeginTransaction(deferred: false);
        using var origin = new SqliteConnection(db.ConnectionString);
        origin.Open();
        var files = new Dictionary<string, BundleFile>();
        var (count, digest) = Fingerprint(origin);
        var path = Path.Combine(temp, "experience.db");
        using (var dest = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
        {
            dest.Open(); origin.BackupDatabase(dest); Check(dest);
            if (Fingerprint(dest) != (count, digest)) throw new InvalidDataException("Snapshot mismatch");
        }
        files.Add("experience.db", Inspect(path));
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false };
        foreach (string folder in new[] { "models", "bundles", "events", "manifests" })
        {
            var dir = Path.Combine(source, folder);
            if (!Directory.Exists(dir)) continue;
            if (File.GetAttributes(dir).HasFlag(FileAttributes.ReparsePoint)) throw new IOException("Linked data root");
            foreach (var file in Directory.EnumerateFiles(dir, "*", options))
            {
                var key = Path.GetRelativePath(source, file).Replace('\\', '/');
                if (key.Contains("/.tmp-") || !(folder switch
                {
                    "events" => key.EndsWith(".jsonl"),
                    "bundles" => key.EndsWith(".json") || key.EndsWith("/model"),
                    _ => key.EndsWith(".json")
                })) continue;
                var copy = Path.Combine(temp, key);
                Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
                File.Copy(file, copy);
                files.Add(key, Inspect(copy));
            }
        }
        VerifyReferences(origin, temp);
        File.WriteAllBytes(Path.Combine(temp, "index.json"), JsonSerializer.SerializeToUtf8Bytes(new SnapshotIndex(count, digest, files)));
        gate.Commit();
        Directory.Move(temp, target);
        return target;
    }

    public static void RestoreSnapshot(string backup, string target)
    {
        if (Directory.Exists(target) || File.Exists(target)) throw new IOException("Fresh target required");
        var index = JsonSerializer.Deserialize<SnapshotIndex>(File.ReadAllBytes(Path.Combine(backup, "index.json")))
            ?? throw new InvalidDataException("Missing snapshot index");
        if (!index.Files.ContainsKey("experience.db")) throw new InvalidDataException("Missing database");
        var temp = Directory.CreateDirectory(Path.GetFullPath(target) + "." + Guid.NewGuid().ToString("N") + ".partial").FullName;
        try
        {
            foreach (var (key, expected) in index.Files)
            {
                if (key.Contains('\\') || key.Contains(':') || key.Split('/').Any(x => x is "." or ".." or "") ||
                   key != "experience.db" && key.Split('/')[0] is not ("models" or "events" or "bundles" or "manifests"))
                    throw new InvalidDataException("Invalid snapshot path");
                var copy = Path.Combine(temp, key);
                Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
                File.Copy(Path.Combine(backup, key), copy);
                if (Inspect(copy) != expected) throw new InvalidDataException("Backup checksum mismatch " + key);
            }
            using (var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(temp, "experience.db"), Pooling = false }.ToString()))
            {
                c.Open(); Check(c);
                if (Fingerprint(c) != (index.Events, index.ReplayInputs)) throw new InvalidDataException("Replay inputs changed");
                VerifyReferences(c, temp);
                using var reset = c.CreateCommand();
                reset.CommandText = "UPDATE jobs SET owner=NULL,generation=generation+1,status='Paused',lease_until=NULL WHERE status IN ('Ready','Retry','Running','Evaluating');";
                reset.ExecuteNonQuery();
            }
            Directory.Move(temp, target);
        }
        finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
    }
}
