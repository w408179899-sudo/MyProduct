using AIEngine.Core;
namespace AIEngine.Runtime;

public sealed class BundleLoader : IBundleLoader
{
    public async Task<IAdvisor> LoadAsync(string root, string bundle, SchemaCatalog schema, KnowledgeState knowledge, CancellationToken stop)
        => await CountAdvisor.LoadForHostAsync(root, bundle, schema, knowledge, stop).ConfigureAwait(false);
}
