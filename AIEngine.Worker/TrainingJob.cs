using AIEngine.Data;
using AIEngine.Learning;
using System.Text.Json;

internal static class TrainingJob
{
    static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    // Development evaluation only. A pass on validation alone cannot change the live pointer.
    public static object Run(ExperienceStore store, string root, string project, string id, CancellationToken stop, int seed = 17, string? scheduled = null, TrainingResources? resources = null)
    {
        string key = JsonSerializer.Serialize(new AIEngine.Core.JobConfig(project, id, seed: seed));
        var job = scheduled ?? store.Enqueue(project, key, key);
        var health = resources?.Sample();
        if (health is { Allowed: false }) return new { jobId = job, status = "Deferred", health, activated = false };
        long now = Now();
        var lease = store.Claim(project, job, Guid.NewGuid().ToString("N"), now, now + 300000, resources?.Limits.Concurrency ?? 1);
        if (lease == null)
        {
            if (scheduled != null || id.StartsWith("auto-", StringComparison.Ordinal))
                return new { jobId = job, status = "NotClaimed", activated = false };
            throw new InvalidOperationException("Job already running or paused: " + job);
        }
        string? inputDigest = null;
        void Check() { stop.ThrowIfCancellationRequested(); resources?.Check(); }
        long nextHeartbeat = now;
        void Renew()
        {
            Check();
            long time = Now();
            if (time < nextHeartbeat) return;
            if (!store.Renew(lease, time, time + 300000)) throw new InvalidOperationException("Lease no longer current");
            nextHeartbeat = time + 1000;
        }
        try
        {
            Check();
            var train = store.Partition(project, id, "train", Check);
            var knowledge = store.Knowledge(project, train.Manifest);
            if (!knowledge.Ready)
            {
                if (!store.DeferForKnowledge(lease, Now())) throw new InvalidOperationException("Lost lease");
                return new { jobId = job, status = "WaitingForCapability", knowledge.Revision, activated = false };
            }
            using (var hash = System.Security.Cryptography.SHA256.Create())
            {
                using var digestStream = new System.Security.Cryptography.CryptoStream(Stream.Null, hash, System.Security.Cryptography.CryptoStreamMode.Write);
                JsonSerializer.Serialize(digestStream, train);
                digestStream.FlushFinalBlock();
                inputDigest = Convert.ToHexString(hash.Hash!);
            }
            Renew();
            var model = CountPolicy.Fit(train, check: Renew);
            Renew();
            string digest = model.Save(root);
            if (!store.Step(lease, Now(), "Evaluating", digest)) throw new InvalidOperationException("Lost lease");
            stop.ThrowIfCancellationRequested();
            var restored = CountPolicy.Load(root, project, id, digest);
            var metrics = restored.Evaluate(store.Partition(project, id, "validation", Check), Renew);
            Renew();
            var scope = "clone-v1/" + model.Manifest;
            var baseline = store.ReadRelease(project, scope);
            var bundle = BundleWriter.Seal(root, restored, digest, train, store.ManifestSource(project, model.Manifest), metrics, baseline, knowledge.Revision);
            string report = Guid.NewGuid().ToString("N");
            if (!store.RejectCandidate(lease, Now(), scope, report, id, digest, bundle, baseline.Revision, metrics.Verdict, JsonSerializer.Serialize(metrics)))
                throw new InvalidOperationException("Lost lease or stale baseline");
            return new { job, jobId = job, artifactId = bundle, inputDigest, version = "clone-v1", seed, report, dataset = id, digest, bundle, metrics, activated = false, reason = "No independent outcome comparison" };
        }
        catch (Exception ex) when (ex is Pressure || ex is IOException and not (FileNotFoundException or DirectoryNotFoundException or PathTooLongException) ||
           ex is Microsoft.Data.Sqlite.SqliteException { SqliteErrorCode: 5 or 6 })
        {
            var cause = ex is Pressure ? ex.Message : "transient-io";
            var status = store.Backoff(lease, Now(), cause, inputDigest, seed) ?? throw new InvalidOperationException("Lost lease");
            return new { jobId = job, status, cause, inputDigest, activated = false };
        }
        catch (OperationCanceledException)
        {
            store.Step(lease, Now(), "Paused", key);
            throw;
        }
        catch
        {
            store.Step(lease, Now(), "Rejected", key);
            throw;
        }
    }
}
