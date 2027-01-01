using Microsoft.Data.Sqlite;
using AIEngine.Core;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AIEngine.Data;

public sealed record ImportStats(int Read, int Inserted, int Duplicate, int Quarantined, long Watermark, int Gaps = 0);
public sealed partial class ExperienceStore : IDisposable
{
    static readonly UTF8Encoding Utf8 = new(false, true);
    readonly SqliteConnection db;
    public ExperienceStore(string root, bool readOnly = false)
    {
        if (!readOnly) Directory.CreateDirectory(root);
        db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(root, "experience.db"),
            Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWriteCreate,
            ForeignKeys = true,
            Pooling = false,
            DefaultTimeout = 5
        }.ToString());
        try
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "PRAGMA user_version";
            long v = (long)cmd.ExecuteScalar()!;
            if (v is not (0 or 3) || readOnly && v != 3) throw new InvalidDataException("Unsupported DB version");
            if (readOnly) return;
            cmd.CommandText = "PRAGMA journal_mode=WAL";
            cmd.ExecuteNonQuery();
            using var tx = db.BeginTransaction();
            if ((long)Scalar(tx, "PRAGMA user_version")! == 0)
            {
                using var stream = typeof(ExperienceStore).Assembly.GetManifestResourceStream("experience.sql")!;
                using var reader = new StreamReader(stream);
                Execute(tx, reader.ReadToEnd());
            }
            Execute(tx, """
              CREATE TABLE IF NOT EXISTS segments(project TEXT, gen TEXT, prefix TEXT NOT NULL,
                  PRIMARY KEY(project,gen));
              CREATE TABLE IF NOT EXISTS conflicts(project TEXT,eid TEXT,PRIMARY KEY(project,eid));
              """);
            tx.Commit();
        }
        catch { db.Dispose(); throw; }
    }
    // A conflict may involve an event outside the four transition IDs, such as an episode boundary.
    void InvalidateEpisode(SqliteTransaction tx, string project, string eid)
    {
        using var q = Cmd(tx, """
            SELECT DISTINCT l.dataset FROM events e JOIN events t USING(project,instance,session,episode)
            JOIN lineage l ON l.project=t.project AND l.eid=t.eid WHERE e.project=$p0 AND e.eid=$p1
            """, project, eid);
        var affected = new List<string>();
        using (var r = q.ExecuteReader()) while (r.Read()) affected.Add(r.GetString(0));
        foreach (var id in affected)
        {
            Execute(tx, "INSERT OR IGNORE INTO revisions VALUES($p0,'stale-dataset/' || $p1,1,$p2)", project, id, eid);
            Execute(tx, """
                UPDATE releases SET revision=revision+1,current_bundle='mechanical',previous_bundle=NULL
                WHERE project=$p0 AND EXISTS(SELECT 1 FROM evaluations v WHERE v.project=$p0 AND v.dataset=$p1
                    AND v.scope=releases.scope AND v.candidate=releases.current_bundle AND v.verdict='pass');
                UPDATE releases SET revision=revision+1,previous_bundle=NULL
                WHERE project=$p0 AND EXISTS(SELECT 1 FROM evaluations v WHERE v.project=$p0 AND v.dataset=$p1
                    AND v.scope=releases.scope AND v.candidate=releases.previous_bundle AND v.verdict='pass');
                UPDATE evaluations SET verdict='stale' WHERE project=$p0 AND dataset=$p1;
                """, project, id);
        }
    }
    public void Dispose() => db.Dispose();
    SqliteCommand Cmd(SqliteTransaction tx, string sql, params object[] args)
    {
        var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        for (int i = 0; i < args.Length; i++) cmd.Parameters.AddWithValue("$p" + i, args[i]);
        return cmd;
    }
    object? Scalar(SqliteTransaction tx, string sql, params object[] args)
    { using var cmd = Cmd(tx, sql, args); return cmd.ExecuteScalar(); }
    void Execute(SqliteTransaction tx, string sql, params object[] args)
    { using var cmd = Cmd(tx, sql, args); cmd.ExecuteNonQuery(); }
    static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    public ImportStats Import(string project, string manifest, string path, string? generation = null) =>
        ImportFile(project, manifest, path, generation, null);

    ImportStats ImportFile(string project, string manifest, string path, string? generation, string? expected)
    {
        var catalog = new SchemaCatalog(manifest);
        if (catalog.Project != project) throw new InvalidDataException("project:mismatch");
        var digest = Hash(Utf8.GetBytes(manifest));
        bool open = path.EndsWith(".open", StringComparison.OrdinalIgnoreCase);
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, expected == null ? FileShare.ReadWrite | FileShare.Delete : FileShare.Read);
        if (expected != null && Convert.ToHexString(SHA256.HashData(file)) != expected) throw new InvalidDataException("segment:changed");
        long length = file.Length;
        string writerId = Path.GetFileNameWithoutExtension(path);
        var gen = generation ?? (open || Guid.TryParseExact(writerId, "N", out _) ? writerId :
            Convert.ToHexString(SHA256.HashData(file)));
        int read = 0, inserted = 0, duplicate = 0, bad = 0, gaps = 0;
        long offset;
        using (var tx = db.BeginTransaction())
        {
            var old = Scalar(tx, "SELECT digest FROM manifests WHERE project=$p0 AND manifest=$p1", project, catalog.Id);
            if (old != null && !Equals(old, digest)) throw new InvalidDataException("manifest:changed without new ID");
            if (old == null) Execute(tx, "INSERT INTO manifests VALUES($p0,$p1,$p2,$p3)", project, catalog.Id, manifest, digest);
            offset = (long?)Scalar(tx, "SELECT offset_bytes FROM cursors WHERE project=$p0 AND file_generation=$p1", project, gen) ?? 0;
            var last = Scalar(tx, "SELECT prefix FROM segments WHERE project=$p0 AND gen=$p1", project, gen);
            if (length < offset || offset > 0 && !Equals(last, Prefix(file, offset)))
                throw new InvalidDataException("segment:truncated or rewritten");
            tx.Commit();
        }
        file.Position = offset;
        var lines = new List<(long Start, byte[] Raw, string? Error)>();
        long end = offset;
        void Flush()
        {
            if (lines.Count == 0) return;
            using var tx = db.BeginTransaction();
            long cursor = (long?)Scalar(tx, "SELECT offset_bytes FROM cursors WHERE project=$p0 AND file_generation=$p1", project, gen) ?? 0;
            if (cursor != offset) throw new InvalidOperationException("cursor:concurrent import");
            var rules = CurrentKnowledge(tx, project, catalog.Id).Items.Where(i => i.Status == "Verified" && i.Rule.Range != null).ToArray();
            var counterexamples = new Dictionary<string, string>();
            foreach (var line in lines)
            {
                read++;
                var hash = Hash(line.Raw);
                try
                {
                    if (line.Error != null) throw new InvalidDataException(line.Error);
                    var raw = Utf8.GetString(line.Raw);
                    var e = catalog.Validate(raw);
                    var eid = e.S("eid");
                    var existing = Scalar(tx, "SELECT digest FROM events WHERE project=$p0 AND eid=$p1", project, eid);
                    if (Equals(existing, hash)) { duplicate++; continue; }
                    var other = Scalar(tx, "SELECT eid FROM events WHERE project=$p0 AND instance=$p1 AND session=$p2 AND stream=$p3 AND seq=$p4",
                        project, e.S("instance"), e.S("session"), e.S("stream"), e.GetProperty("seq").GetInt64());
                    if (existing != null || other != null)
                    {
                        if (existing != null) Execute(tx, "INSERT OR IGNORE INTO conflicts VALUES($p0,$p1)", project, eid);
                        if (other != null) Execute(tx, "INSERT OR IGNORE INTO conflicts VALUES($p0,$p1)", project, other);
                        if (existing != null) InvalidateEpisode(tx, project, eid);
                        if (other is string conflicting && conflicting != eid) InvalidateEpisode(tx, project, conflicting);
                        throw new InvalidDataException(existing != null ? "eid:conflict" : "seq:conflict");
                    }
                    Execute(tx, "INSERT INTO events VALUES($p0,$p1,$p2,$p3,$p4,$p5,$p6,$p7,$p8,$p9)",
                        project, eid, e.S("instance"), e.S("session"), e.S("stream"), e.GetProperty("seq").GetInt64(),
                        e.S("episode"), e.S("event"), raw, hash);
                    inserted++;
                    if (e.S("event") is "Feedback" or "EpisodeEnd" or "Reward" or "Gap")
                        InvalidateEpisode(tx, project, eid);
                    if (e.S("event") == "Gap") gaps++;
                    if (rules.Length > 0 && e.S("event") == "Observation")
                    {
                        var payload = e.GetProperty("payload");
                        if (payload.GetProperty("valid").GetBoolean())
                            foreach (var item in rules)
                            {
                                var range = item.Rule.Range!;
                                var value = payload.GetProperty("state").GetProperty(range.Feature).GetDouble();
                                if (value < range.Minimum || value > range.Maximum) counterexamples.TryAdd(item.Rule.Id, eid);
                            }
                    }
                }
                catch (Exception ex) when (ex is JsonException or InvalidDataException or DecoderFallbackException or FormatException)
                {
                    bad++;
                    Execute(tx, "INSERT INTO quarantine(project,source_ref,reason,observed_digest) VALUES($p0,$p1,$p2,$p3)",
                        project, gen + "@" + line.Start, ex.Message, hash);
                }
            }
            foreach (var (id, eid) in counterexamples)
            {
                var state = CurrentKnowledge(tx, project, catalog.Id);
                Review(tx, project, catalog.Id, id, state.Revision, "dispute", "event:" + eid);
            }
            Execute(tx, "INSERT OR REPLACE INTO cursors VALUES($p0,$p1,$p2)", project, gen, end);
            Execute(tx, "INSERT OR REPLACE INTO segments VALUES($p0,$p1,$p2)", project, gen, Prefix(file, end));
            tx.Commit();
            offset = end; lines.Clear();
        }
        var buf = new byte[Wire.MaxBytes + 1];
        int count = 0;
        bool oversized = false;
        long start = offset;
        while (file.Position < length)
        {
            int ch = file.ReadByte();
            if (ch < 0) throw new IOException("segment:short read");
            if (ch != 10)
            {
                if (count < buf.Length) buf[count++] = (byte)ch;
                else oversized = true;
                continue;
            }
            if (count > 0 && buf[count - 1] == 13) count--;
            lines.Add((start, buf[..count], oversized || count > Wire.MaxBytes ? "oversize" : null));
            end = start = file.Position;
            count = 0; oversized = false;
            if (lines.Count >= 128) Flush();
        }
        if (count > 0 && !open)
        {
            lines.Add((start, buf[..count], "sealed:partial line"));
            end = file.Position;
        }
        Flush();
        return new(read, inserted, duplicate, bad, offset, gaps);
    }

    static string Prefix(FileStream f, long offset)
    {
        // Check the cursor boundary on append without rescanning a whole active segment.
        long saved = f.Position;
        var bytes = new byte[(int)Math.Min(4096, offset)];
        f.Position = offset - bytes.Length;
        f.ReadExactly(bytes);
        f.Position = saved;
        return Hash(bytes);
    }

    public ReplayReport Replay(string project, string session, string episode, string? instance = null)
    {
        using var tx = db.BeginTransaction(deferred: true);
        return ReplayAt(tx, project, session, episode, instance);
    }

    ReplayReport ReplayAt(SqliteTransaction tx, string project, string session, string episode, string? instance, List<JsonElement>? evidence = null)
    {
        using var cmd = Cmd(tx, """
        SELECT e.payload,m.content,c.eid FROM events e
        JOIN manifests m ON m.project=e.project AND m.manifest=json_extract(e.payload,'$.manifest')
        LEFT JOIN conflicts c ON c.project=e.project AND c.eid=e.eid
        WHERE e.project=$p0 AND e.session=$p1 AND e.episode=$p2 AND ($p3='' OR e.instance=$p3)
        ORDER BY e.stream,e.seq
        """, project, session, episode, instance ?? "");
        using var r = cmd.ExecuteReader();
        List<JsonElement> rows = evidence ?? [];
        JsonElement? manifest = null;
        while (r.Read())
        {
            if (!r.IsDBNull(2)) throw new InvalidDataException("episode:conflicting events");
            rows.Add(Wire.Parse(r.GetString(0)));
            manifest ??= Wire.Parse(r.GetString(1));
        }
        if (manifest == null) throw new InvalidDataException("episode:not found");
        if (rows.Select(e => e.S("instance")).Distinct().Count() != 1 || rows.Select(e => e.S("manifest")).Distinct().Count() != 1)
            throw new InvalidDataException("episode:ambiguous instance or manifest");
        return Correlator.Build(rows, manifest.Value.GetProperty("maxTransitionMs").GetInt64());
    }
}
