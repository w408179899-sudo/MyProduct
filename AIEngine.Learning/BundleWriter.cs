using AIEngine.Core;
using AIEngine.Data;
using System.Text.Json;
namespace AIEngine.Learning;

public static class BundleWriter
{
    public static string Seal(string root, CountPolicy model, string digest, Dataset train, string source, Score metrics, RegistryState parent, long knowledgeRevision = 0)
    {
        var schema = new SchemaCatalog(source);
        if (model.Encoder?.SpecDigest != FeatureMap.Digest(FeatureSpec.From(schema.Manifest)) || schema.Project != model.Project || schema.Id != model.Manifest || train.Project != model.Project ||
           train.Manifest != model.Manifest || train.Id != model.DatasetId || train.Rows.Length == 0 ||
           train.Rows.Any(r => !model.TrainingRoots.Contains(r.Root)))
            throw new InvalidDataException("Incompatible training context");
        var examples = train.Rows.Select(row =>
        {
            var p = model.Predict(row.State, row.Candidates);
            return new GoldenCase(row.State, row.Candidates, p.Action, p.Probability);
        }).OrderByDescending(p => p.Answer != null).Take(16).ToArray();
        var folder = Path.GetDirectoryName(Bundle.DirectoryFor(root, model.Project, digest))!;
        var stage = Directory.CreateDirectory(Path.Combine(folder, ".tmp-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var files = new Dictionary<string, BundleFile>();
            void Put(string name, byte[] bytes)
            {
                File.WriteAllBytes(Path.Combine(stage, name), bytes);
                files.Add(name, new(bytes.LongLength, Bundle.Digest(bytes)));
            }
            Put("model", File.ReadAllBytes(CountPolicy.ModelPath(root, model.Project, model.DatasetId)));
            Put("features.json", JsonSerializer.SerializeToUtf8Bytes(schema.Manifest.GetProperty("features")));
            Put("actions.json", JsonSerializer.SerializeToUtf8Bytes(schema.Manifest.GetProperty("actions")));
            Put("metrics.json", JsonSerializer.SerializeToUtf8Bytes(metrics));
            Put("golden-predictions.json", JsonSerializer.SerializeToUtf8Bytes(examples));
            var manifest = new BundleManifest(1, model.Project, schema.Manifest.S("environment"), schema.Id, train.Id,
                "clone-v1", digest, parent.Revision, parent.Bundle, files, knowledgeRevision);
            var raw = JsonSerializer.SerializeToUtf8Bytes(manifest);
            var revision = Bundle.Digest(raw);
            File.WriteAllBytes(Path.Combine(stage, "manifest.json"), raw);
            Bundle.Verify(stage, revision);
            var target = Bundle.DirectoryFor(root, model.Project, revision);
            try { Directory.Move(stage, target); }
            catch (IOException) when (Directory.Exists(target)) { Bundle.Verify(target, revision); }
            return revision;
        }
        finally { if (Directory.Exists(stage)) Directory.Delete(stage, true); }
    }
}
