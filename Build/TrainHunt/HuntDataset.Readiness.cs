using Wow.Core.Hunting;

namespace Wow.Training;

internal static partial class HuntDataset
{
    internal sealed record SourceReadiness(string Source, int Labelled, int Adverse, int Unknown)
    {
        public bool BothOutcomes => Adverse > 0 && Adverse < Labelled;
    }

    internal sealed record ModelReadiness(string Model, int Labelled, int Unknown, int LabelledSources,
        int MixedSources, bool HasInstallationIds, bool CanSplit, SourceReadiness[] Sources);

    internal static IEnumerable<ModelReadiness> Readiness(string dataset)
    {
        CheckPartitions(dataset);
        var owners = new SortedSet<string>(StringComparer.Ordinal);
        bool identified = true;
        foreach (var (owner, frame) in PartitionRows(dataset))
        {
            owners.Add(owner);
            if (frame.Origin == null) identified = false;
        }
        if (owners.Count == 0 || owners.Distinct(StringComparer.OrdinalIgnoreCase).Count() != owners.Count)
            throw new InvalidDataException("Expected nonempty, unambiguous customer sources.");
        foreach (var model in Tasks)
        {
            var counts = owners.ToDictionary(owner => owner, owner => new SourceReadiness(owner, 0, 0, 0));
            foreach (var (source, frame, loss) in Outcomes(dataset, model))
            {
                if (model == ReturnForecast.Family && frame.ReturnPath?.Choice is { Trial: false }) continue;
                var row = counts[source];
                counts[source] = loss == null
                    ? row with { Unknown = row.Unknown + 1 }
                    : row with { Labelled = row.Labelled + 1, Adverse = row.Adverse + (loss.Value ? 1 : 0) };
            }
            var sources = counts.Values.ToArray();
            int labelled = sources.Sum(row => row.Labelled);
            int mixed = sources.Count(row => row.BothOutcomes);
            int labelledSources = sources.Count(row => row.Labelled > 0);
            // Two mixed sources are needed for screening and final testing. The remaining
            // training pool also needs both outcomes, which may come from different sources.
            bool trainingVariation = mixed >= 3 || mixed == 2 &&
                sources.Any(row => !row.BothOutcomes && row.Adverse > 0) &&
                sources.Any(row => !row.BothOutcomes && row.Labelled > row.Adverse);
            yield return new(model, labelled, sources.Sum(row => row.Unknown), labelledSources,
                mixed, identified, identified && trainingVariation, sources);
        }
    }
}
