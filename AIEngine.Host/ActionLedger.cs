using AIEngine.Core;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace AIEngine.Host;

public sealed record ReceiptResult(string Code, long Revision, string State);
public sealed record ActionEvidence(string Receipt, string Status, long Revision, string Body);
public sealed record ActionHistory(string Request, string Action, Candidate Intent, string Status, long Revision,
    ActionEvidence[] Evidence, int Conflicts);

public sealed partial class ControlStore
{
    // Existing synchronous host calls resolve their expected revision in the same write transaction.
    public bool Record(Binding b, string action, string receipt, string state, string body) =>
        RecordCore(b, action, receipt, state, body, null).Code == "Applied";

    public ReceiptResult RecordAt(Binding b, string action, string receipt, string state, string body, long expectedRevision) =>
        RecordCore(b, action, receipt, state, body, expectedRevision);

    bool OriginalBinding(SqliteTransaction tx, Binding b, string action)
    {
        var stored = Get(tx, "SELECT binding FROM action_origin WHERE project=$0 AND action_id=$1", b.Project, action);
        // Older ledgers have only their original scope, session and epoch.
        return stored == null || Equals(stored, JsonSerializer.Serialize(b));
    }

    ReceiptResult RecordCore(Binding b, string action, string receipt, string state, string body, long? expected)
    {
        if (state is not ("Submitted" or "Unknown" or "Confirmed" or "Failed" or "Cancelled") ||
            expected < 0 || string.IsNullOrWhiteSpace(receipt) || string.IsNullOrWhiteSpace(action) || string.IsNullOrWhiteSpace(body))
            return new("Invalid", -1, "");
        lock (sync)
        {
            using var tx = db.BeginTransaction();
            if (!OriginalBinding(tx, b, action)) return new("Stale", -1, "");
            var version = Get(tx, """
                SELECT revision FROM ledger WHERE project=$0 AND instance=$1 AND session=$2 AND action_id=$3 AND scope=$4 AND epoch=$5
                """, b.Project, b.Instance, b.Session, action, Scope(b), b.Epoch);
            if (version is not long rev) return new("Stale", -1, "");
            if (Get(tx, "SELECT action_id FROM evidence WHERE project=$0 AND receipt=$1", b.Project, receipt) != null)
            {
                if (Get(tx, """
                    SELECT s.revision FROM receipt_states s JOIN evidence e USING(project,receipt,action_id)
                    WHERE s.project=$0 AND s.receipt=$1 AND s.action_id=$2 AND s.state=$3 AND e.body=$4
                    """, b.Project, receipt, action, state, body) is long original) return new("Duplicate", original, state);
                Write(tx, "INSERT OR IGNORE INTO receipt_conflicts VALUES($0,$1,$2,$3,$4)", b.Project, receipt, action, state,
                    Bundle.Digest(System.Text.Encoding.UTF8.GetBytes(body)));
                tx.Commit();
                return new("Conflict", rev, "");
            }
            if (expected.HasValue && expected != rev) return new("Stale", rev, "");
            if (Write(tx, """
              UPDATE ledger SET status=$4,revision=revision+1 WHERE project=$0 AND instance=$1 AND session=$2 AND action_id=$3
              AND scope=$5 AND epoch=$6 AND revision=$7
              AND (status='Submitting' OR status='Submitted' AND $4!='Submitted' OR status='Unknown' AND $4 IN ('Confirmed','Failed','Cancelled'))
              """, b.Project, b.Instance, b.Session, action, state, Scope(b), b.Epoch, rev) != 1) return new("InvalidTransition", rev, "");
            Write(tx, "INSERT INTO evidence VALUES($0,$1,$2,$3)", b.Project, receipt, action, body);
            Write(tx, "INSERT INTO receipt_states VALUES($0,$1,$2,$3,$4)", b.Project, receipt, action, state, rev + 1);
            if (state == "Confirmed") Write(tx, "UPDATE action_origin SET confirmed_by=$2 WHERE project=$0 AND action_id=$1", b.Project, action, receipt);
            if (state is "Confirmed" or "Failed" or "Cancelled")
                Write(tx, "DELETE FROM held WHERE project=$0 AND action_id=$1", b.Project, action);
            tx.Commit();
            return new("Applied", rev + 1, state);
        }
    }

    // Read-only recovery when a host confirmed a submission but its optional log failed.
    public ActionHistory? History(Binding b, string action)
    {
        lock (sync)
        {
            using var tx = db.BeginTransaction(deferred: true);
            if (!OriginalBinding(tx, b, action)) return null;
            using var q = Command(tx, """
              SELECT request,intent_json,status,revision FROM ledger WHERE project=$0 AND instance=$1 AND session=$2
              AND action_id=$3 AND scope=$4 AND epoch=$5
              """, b.Project, b.Instance, b.Session, action, Scope(b), b.Epoch);
            string request, status;
            Candidate intent;
            long revision;
            using (var row = q.ExecuteReader())
            {
                if (!row.Read()) return null;
                request = row.GetString(0);
                intent = JsonSerializer.Deserialize<Candidate>(row.GetString(1))!;
                status = row.GetString(2); revision = row.GetInt64(3);
            }
            int conflicts = Convert.ToInt32(Get(tx, "SELECT count(*) FROM receipt_conflicts WHERE project=$0 AND action_id=$1", b.Project, action));
            var evidence = new List<ActionEvidence>();
            using var items = Command(tx, """
                SELECT e.receipt,s.state,s.revision,e.body FROM evidence e LEFT JOIN receipt_states s USING(project,receipt,action_id)
                WHERE e.project=$0 AND e.action_id=$1 ORDER BY e.rowid
                """, b.Project, action);
            using var r = items.ExecuteReader();
            while (r.Read()) evidence.Add(new(r.GetString(0), r.IsDBNull(1) ? "Unclassified" : r.GetString(1),
                r.IsDBNull(2) ? -1 : r.GetInt64(2), r.GetString(3)));
            return new(request, action, intent, status, revision, evidence.ToArray(), conflicts);
        }
    }
}
