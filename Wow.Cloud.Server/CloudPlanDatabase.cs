using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Wow.Cloud.Server;

internal sealed class PlanConflict(string code) : Exception(code);

internal sealed class CloudPlanDatabase
{
    private readonly string _connectionString;

    public CloudPlanDatabase(string path)
    {
        SQLitePCL.Batteries_V2.Init();
        path = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = path }.ToString();
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS plans (
                id TEXT PRIMARY KEY, name_key TEXT NOT NULL UNIQUE, revision INTEGER NOT NULL
            );
            CREATE TABLE IF NOT EXISTS revisions (
                id TEXT NOT NULL, revision INTEGER NOT NULL, operation_id TEXT NOT NULL,
                name TEXT NOT NULL, schema_version INTEGER NOT NULL, updated_at TEXT NOT NULL, updated_by TEXT NOT NULL,
                settings TEXT NOT NULL, PRIMARY KEY(id, revision), UNIQUE(id, operation_id)
            );
            """;
        command.ExecuteNonQuery();
    }

    public CloudPlanInfo[] List() => ListCore(null);
    public CloudPlanInfo[] History(Guid id) => ListCore(id);

    private CloudPlanInfo[] ListCore(Guid? id)
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = id is null ? """
            SELECT r.id,r.name,r.revision,r.schema_version,r.updated_at,r.updated_by
            FROM plans p JOIN revisions r ON r.id=p.id AND r.revision=p.revision ORDER BY p.name_key
            """ : """
            SELECT id,name,revision,schema_version,updated_at,updated_by
            FROM revisions WHERE id=$id ORDER BY revision DESC
            """;
        if (id is { } planId) command.Parameters.AddWithValue("$id", planId.ToString("D"));
        using var reader = command.ExecuteReader();
        var result = new List<CloudPlanInfo>();
        while (reader.Read()) result.Add(ReadInfo(reader));
        return result.ToArray();
    }

    public CloudPlanDocument? Get(Guid id, long? revision = null)
    {
        using var db = Open();
        return ReadDocument(db, null, id, revision is null ?
            "revision=(SELECT revision FROM plans WHERE id=$id)" : "revision=$value", revision);
    }

    public CloudPlanDocument Save(Guid id, CloudPlanWrite change, string actor)
    {
        using var db = Open();
        using var transaction = db.BeginTransaction(deferred: false);
        var operation = change.OperationId.ToString("D");
        var submitted = ReadDocument(db, transaction, id, "operation_id=$value", operation);
        if (submitted is not null)
        {
            if (submitted.Info.Revision != change.ExpectedRevision + 1 || submitted.Info.Name != change.Name ||
                submitted.Info.SchemaVersion != change.SchemaVersion || submitted.Info.UpdatedBy != actor ||
                submitted.Settings.GetRawText() != change.Settings.GetRawText())
                throw new PlanConflict("operation_reused");
            return submitted;
        }

        var current = ReadDocument(db, transaction, id, "revision=(SELECT revision FROM plans WHERE id=$id)", null);
        if ((current?.Info.Revision ?? 0) != change.ExpectedRevision) throw new PlanConflict("revision_changed");
        if (current is not null && change.SchemaVersion < current.Info.SchemaVersion)
            throw new PlanConflict("schema_changed");

        var next = change.ExpectedRevision + 1;
        var nameKey = change.Name.ToUpperInvariant();
        using var writePlan = db.CreateCommand();
        writePlan.Transaction = transaction;
        writePlan.CommandText = """
            INSERT INTO plans (id,name_key,revision) VALUES ($id,$key,$revision)
            ON CONFLICT(id) DO UPDATE SET name_key=$key,revision=$revision
            """;
        writePlan.Parameters.AddWithValue("$id", id.ToString("D"));
        writePlan.Parameters.AddWithValue("$key", nameKey);
        writePlan.Parameters.AddWithValue("$revision", next);
        try { writePlan.ExecuteNonQuery(); }
        catch (SqliteException error) when (error.SqliteExtendedErrorCode == 2067) { throw new PlanConflict("name_exists"); }

        var updatedAt = DateTimeOffset.UtcNow;
        using var insert = db.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = """
            INSERT INTO revisions (id,revision,operation_id,name,schema_version,updated_at,updated_by,settings)
            VALUES ($id,$revision,$operation,$name,$schema,$time,$actor,$settings)
            """;
        insert.Parameters.AddWithValue("$id", id.ToString("D"));
        insert.Parameters.AddWithValue("$revision", next);
        insert.Parameters.AddWithValue("$operation", operation);
        insert.Parameters.AddWithValue("$name", change.Name);
        insert.Parameters.AddWithValue("$schema", change.SchemaVersion);
        insert.Parameters.AddWithValue("$time", updatedAt.ToString("O", CultureInfo.InvariantCulture));
        insert.Parameters.AddWithValue("$actor", actor);
        insert.Parameters.AddWithValue("$settings", change.Settings.GetRawText());
        insert.ExecuteNonQuery();
        transaction.Commit();
        return new(new(id, change.Name, next, change.SchemaVersion, updatedAt, actor), change.Settings);
    }

    private SqliteConnection Open()
    {
        var db = new SqliteConnection(_connectionString);
        db.Open();
        return db;
    }

    private static CloudPlanDocument? ReadDocument(SqliteConnection db, SqliteTransaction? transaction,
        Guid id, string predicate, object? value)
    {
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT id,name,revision,schema_version,updated_at,updated_by,settings FROM revisions WHERE id=$id AND " + predicate;
        command.Parameters.AddWithValue("$id", id.ToString("D"));
        if (value is not null) command.Parameters.AddWithValue("$value", value);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        using var json = JsonDocument.Parse(reader.GetString(6));
        return new(ReadInfo(reader), json.RootElement.Clone());
    }

    private static CloudPlanInfo ReadInfo(SqliteDataReader reader) => new(Guid.Parse(reader.GetString(0)),
        reader.GetString(1), reader.GetInt64(2), reader.GetInt32(3),
        DateTimeOffset.Parse(reader.GetString(4), CultureInfo.InvariantCulture), reader.GetString(5));
}
