using AIEngine.Data;
using AIEngine.Learning;
using System.Text.Json;

internal static class TrainingJob
{
    static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    // Development evaluation only. A pass on validation alone cannot change the live pointer.
    public static object Run(ExperienceStore store, string root, string project, string id, CancellationToken stop, int seed = 17, string? scheduled = null)
    {
        string key = JsonSerializer.Serialize(new AIEngine.Core.JobConfig(project, id, seed: seed));
        var job = scheduled ?? store.Enqueue(project, key, key);
        long now = Now();
        var lease = store.Claim(project, job, Guid.NewGuid().ToString("N"), now, now + 300000)
            ?? throw new InvalidOperationException("Job already running or paused: " + job);
        try
        {
            stop.ThrowIfCancellationRequested();
            var train = store.Partition(project, id, "train");
            var knowledge = store.Knowledge(project, train.Manifest);
            if (!knowledge.Ready)
            {
                if (!store.DeferForKnowledge(lease, Now())) throw new InvalidOperationException("Lost lease");
                return new { jobId = job, status = "WaitingForCapability", knowledge.Revision, activated = false };
            }
            var model = CountPolicy.Fit(train);
            string digest = model.Save(root);
            if (!store.Step(lease, Now(), "Evaluating", digest)) throw new InvalidOperationException("Lost lease");
            stop.ThrowIfCancellationRequested();
            var restored = CountPolicy.Load(root, project, id, digest);
            var metrics = restored.Evaluate(store.Partition(project, id, "validation"));
            var scope = "clone-v1/" + model.Manifest;
            var baseline = store.ReadRelease(project, scope);
            var bundle = BundleWriter.Seal(root, restored, digest, train, store.ManifestSource(project, model.Manifest), metrics, baseline, knowledge.Revision);
            string report = Guid.NewGuid().ToString("N");
            if (!store.RejectCandidate(lease, Now(), scope, report, id, digest, bundle, baseline.Revision, metrics.Verdict, JsonSerializer.Serialize(metrics)))
                throw new InvalidOperationException("Lost lease or stale baseline");
            var inputDigest = AIEngine.Core.Bundle.Digest(JsonSerializer.SerializeToUtf8Bytes(train));
            return new { job, jobId = job, artifactId = bundle, inputDigest, version = "clone-v1", seed, report, dataset = id, digest, bundle, metrics, activated = false, reason = "No independent outcome comparison" };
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
