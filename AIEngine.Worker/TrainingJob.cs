using AIEngine.Data;
using AIEngine.Learning;
using System.Text.Json;

internal static class TrainingJob
{
    static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    // Development evaluation only. A pass on validation alone cannot change the live pointer.
    public static object Run(ExperienceStore store, string root, string project, string id, CancellationToken stop)
    {
        string key = JsonSerializer.Serialize(new { project, id, algorithm = "clone-v1", minGroups = 2 });
        var job = store.Enqueue(project, key, key);
        long now = Now();
        var lease = store.Claim(project, job, Guid.NewGuid().ToString("N"), now, now + 300000)
            ?? throw new InvalidOperationException("Job already running or paused: " + job);
        try
        {
            stop.ThrowIfCancellationRequested();
            var model = CountPolicy.Fit(store.Partition(project, id, "train"));
            string digest = model.Save(root);
            if (!store.Step(lease, Now(), "Evaluating", digest)) throw new InvalidOperationException("Lost lease");
            stop.ThrowIfCancellationRequested();
            var restored = CountPolicy.Load(root, project, id, digest);
            var metrics = restored.Evaluate(store.Partition(project, id, "validation"));
            var scope = "clone-v1/" + model.Manifest;
            var baseline = store.ReadRelease(project, scope);
            string report = Guid.NewGuid().ToString("N");
            store.AddEvaluation(project, scope, report, id, digest, baseline.Revision, metrics.Verdict, JsonSerializer.Serialize(metrics));
            if (!store.Step(lease, Now(), "Rejected", digest)) throw new InvalidOperationException("Lost lease");
            return new { job, report, dataset = id, digest, metrics, activated = false, reason = "No independent outcome comparison" };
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
