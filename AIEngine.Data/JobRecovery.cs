using System.Text.Json;
namespace AIEngine.Data;

public sealed partial class ExperienceStore
{
    public bool Renew(Lease lease, long now, long until)
    {
        using var tx = db.BeginTransaction();
        using var q = Cmd(tx, """
        UPDATE jobs SET lease_until=$p5 WHERE project=$p0 AND id=$p1 AND owner=$p2 AND generation=$p3 AND lease_until>$p4
        AND status IN ('Running','Evaluating') AND $p5>=lease_until
        """, lease.Project, lease.Job, lease.Owner, lease.Generation, now, until);
        if (q.ExecuteNonQuery() != 1) return false;
        tx.Commit();
        return true;
    }

    public string? Backoff(Lease lease, long now, string cause, string? inputDigest, int seed)
    {
        using var tx = db.BeginTransaction();
        var count = Scalar(tx, """
           SELECT attempt FROM jobs WHERE project=$p0 AND id=$p1 AND owner=$p2 AND generation=$p3 AND lease_until>$p4
           AND status IN ('Running','Evaluating')
           """, lease.Project, lease.Job, lease.Owner, lease.Generation, now);
        if (count is not long attempts) return null;
        bool retry = attempts is >= 1 and <= 3;
        long next = retry ? checked(now + (1000L << ((int)attempts - 1))) : 0;
        var state = retry ? "Retry" : "Paused";
        string body = JsonSerializer.Serialize(new { cause, inputDigest, algorithm = "clone-v1", restart = "from-start", seed, attempts, next });
        Execute(tx, "UPDATE jobs SET status=$p2,checkpoint=$p3,owner=NULL,lease_until=$p4 WHERE project=$p0 AND id=$p1",
            lease.Project, lease.Job, state, body, next);
        tx.Commit();
        return state;
    }
}
