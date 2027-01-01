using AIEngine.Host;
using AIEngine.Core;
using AIEngine.Data;

namespace AIEngine.Sandbox.Host;

// Called serially by the simulation's background observer. A changed host generation
// permanently retires this subscription, including on manual disable or local fallback.
public sealed class ReleaseFollower
{
    readonly Coordinator host;
    readonly string source, scope;
    readonly Func<IBundleLoader> loader;
    Binding expected;
    long seen = -1;
    long? knowledgeRevision;
    public ReleaseFollower(Coordinator host, string source, string scope, Func<IBundleLoader> loader)
    {
        this.host = host; this.source = source; this.scope = scope; this.loader = loader;
        expected = host.State.Binding;
        if (scope != "clone-v1/" + expected.Manifest) throw new ArgumentException("Unexpected release scope");
    }

    public async Task<bool> Refresh(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (host.State.Stopped || host.State.Binding != expected) return false;
        using var data = new ExperienceStore(source, readOnly: true);
        var current = data.ReadRelease(expected.Project, scope);
        if (current.Revision < seen) return false;
        if (knowledgeRevision != null)
        {
            var knowledge = data.Knowledge(expected.Project, expected.Manifest);
            if (!knowledge.Ready || knowledge.Revision != knowledgeRevision)
            {
                host.Withdraw(expected);
                return false;
            }
        }
        if (current.Revision == seen) return true;
        if (current.Bundle == "mechanical")
        {
            if (expected.Policy != "mechanical")
            {
                if (!host.Withdraw(expected)) return false;
                expected = expected with { Policy = "mechanical", Epoch = expected.Epoch + 1 };
            }
            seen = current.Revision;
            knowledgeRevision = null;
            return true;
        }
        long loadedRevision = 0;
        string? loadedPolicy = null;
        var loaded = await host.SwitchAsync(current.Bundle, async cancel =>
        {
            var schema = new SchemaCatalog(data.ManifestSource(expected.Project, expected.Manifest));
            if (schema.Manifest.S("environment") != expected.Scenario) throw new InvalidDataException("Scenario mismatch");
            var k = data.Knowledge(expected.Project, expected.Manifest);
            var model = await loader().LoadAsync(source, current.Bundle, schema, k, cancel);
            if (model is not IVersionedAdvisor versioned || string.IsNullOrWhiteSpace(versioned.PolicyId))
                throw new InvalidDataException("Missing policy identity");
            if (data.ReadRelease(expected.Project, scope) != current || data.Knowledge(expected.Project, expected.Manifest).Revision != k.Revision)
                throw new InvalidDataException("Release changed during load");
            loadedRevision = k.Revision;
            loadedPolicy = versioned.PolicyId;
            return model;
        }, token, expected);
        if (loaded)
        {
            seen = current.Revision;
            knowledgeRevision = loadedRevision;
            expected = expected with { Epoch = expected.Epoch + 1, Policy = loadedPolicy! };
        }
        return host.State.Binding == expected;
    }

    public async Task Watch(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try { if (!await Refresh(token)) return; }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception e) { Console.Error.WriteLine("Release read failed: " + e.GetType().Name); }
            await Task.Delay(TimeSpan.FromSeconds(1), token);
        }
    }
}
