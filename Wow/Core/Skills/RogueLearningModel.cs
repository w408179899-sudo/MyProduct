using System.Text.Json;
using Wow.Core.Hunting;

namespace Wow.Core.Skills;

internal readonly record struct RogueObservation(long Health, long MaximumHealth, int Energy, int Points,
    uint Builder, uint Finisher);
internal readonly record struct RoguePrediction(uint SpellId, bool Trusted, int BuildCount, int FinishCount,
    double BuildMs, double FinishMs, string Reason);

// Estimate residual encounter time following a submitted action. Includes subsequent actions
// and auto-attacks. Observational differences do not identify damage or causal effects.
internal sealed class RogueLearningModel
{
    // These are the serialized arm labels in existing v2 checkpoints, never a binding filter.
    private const uint Build = 1757, Finish = 6760;
    internal const string ModelName = "rogue-linear-v2";
    internal const string ResourceName = "Wow.RogueBaseline.json";
    private const int Version = 2, MaxSamples = 10_000_000;
    internal const int CapMs = 8000;
    internal const int MinimumArmSamples = 8;
    private readonly record struct Cell(int Points, int Health, int Maximum, int Energy, uint Spell);
    private readonly record struct Stats(int Count, double Mean, double M2)
    {
        public Stats Next(double ms)
        {
            var mean = Mean + (ms - Mean) / (Count + 1);
            return new(Count + 1, mean, M2 + (ms - Mean) * (ms - mean));
        }

        // Do not let a few almost identical timings look perfectly precise.
        public double VarianceOfMean => Math.Max(100 * 100, M2 / (Count - 1)) / Count;
    }

    private readonly Dictionary<Cell, Stats> _cells = new();
    private readonly Regressor _builder = new(), _finisher = new();
    public int Samples { get; private set; }

    // Two independent ridge regressions. Their small normal equations let each worker
    // resume training from the embedded fit without shipping previous encounters.
    private sealed class Regressor
    {
        private const int N = 6;
        private readonly double[] _gram = new double[N * N], _rhs = new double[N], _weights = new double[N];

        private static void Features(RogueObservation s, Span<double> x)
        {
            x[0] = 1;
            x[1] = Math.Min(s.Health / 200d, 4);
            x[2] = (double)s.Health / s.MaximumHealth;
            x[3] = Math.Min(s.MaximumHealth / 400d, 4);
            x[4] = s.Energy / 100d;
            x[5] = s.Points / 5d;
        }

        public void Train(RogueObservation s, double ms)
        {
            Span<double> x = stackalloc double[N];
            Features(s, x);
            for (int i = 0; i < N; i++)
            {
                _rhs[i] += ms * x[i];
                for (int j = 0; j <= i; j++) _gram[i * N + j] += x[i] * x[j];
            }
            if (!Solve()) throw new InvalidDataException("Invalid combat regression coefficients.");
        }

        public double Predict(RogueObservation s)
        {
            if (_gram[0] == 0) return 0;
            Span<double> x = stackalloc double[N];
            Features(s, x);
            double ms = 0;
            for (int i = 0; i < N; ++i) ms += x[i] * _weights[i];
            return Math.Clamp(ms, 1, CapMs);
        }

        // Cholesky factorization of X'X + diagonal regularization.
        private bool Solve()
        {
            Span<double> lower = stackalloc double[N * N];
            for (int i = 0; i < N; ++i)
            {
                for (int j = 0; j <= i; ++j)
                {
                    double v = _gram[i * N + j];
                    if (i == j) v += i == 0 ? 0.05 : 1;
                    for (int k = 0; k < j; ++k) v -= lower[i * N + k] * lower[j * N + k];
                    if (i == j && !(v > 0)) return false;
                    lower[i * N + j] = i == j ? Math.Sqrt(v) : v / lower[j * N + j];
                }
                double y = _rhs[i];
                for (int j = 0; j < i; ++j) y -= lower[i * N + j] * _weights[j];
                _weights[i] = y / lower[i * N + i];
            }
            for (int i = N - 1; i >= 0; --i)
            {
                double w = _weights[i];
                for (int j = i + 1; j < N; j++) w -= lower[j * N + i] * _weights[j];
                _weights[i] = w / lower[i * N + i];
                if (!double.IsFinite(_weights[i])) return false;
            }
            return true;
        }

        public double[] Export(uint spell) => [spell, .. _gram, .. _rhs, .. _weights];

        public bool Import(double[] row, uint spell, int count)
        {
            if (row is null || row.Length != 1 + N * N + 2 * N || row[0] != spell || row[1] != count ||
                !row.All(double.IsFinite)) return false;
            Array.Copy(row, 1, _gram, 0, _gram.Length);
            Array.Copy(row, 1 + _gram.Length, _rhs, 0, N);
            if (_gram.Any(x => x < 0 || x > count * 16d) || _rhs.Any(x => x < 0 || x > count * 4d * CapMs) ||
                !Solve()) return false;
            var learned = row.AsSpan(row.Length - N);
            for (int i = 0; i < N; i++)
                if (Math.Abs(learned[i] - _weights[i]) > 1e-7 * Math.Max(1, Math.Abs(_weights[i]))) return false;
            learned.CopyTo(_weights);
            return true;
        }
    }

    private static bool Valid(RogueObservation s) =>
        s.Builder != s.Finisher && s is { Builder: > 0, Finisher: > 0, Points: >= 0 and <= 5, Energy: >= 0 and <= 200,
            Health: > 0, MaximumHealth: > 0 and <= 10000000 } && s.Health <= s.MaximumHealth;

    // Fixed partition bounds the working set. Keep energy gaps and the two-point
    // finisher window separate from situations where both ranks are affordable.
    private static Cell Key(RogueObservation s, uint spell) =>
        new(s.Points, s.Health <= 48 ? (int)((s.Health - 1) / 24) : Math.Min(11, 2 + (int)((s.Health - 49) / 48)),
            Math.Min(5, (int)(s.MaximumHealth / 200)), s.Energy switch { < 45 => 0, < 80 => 1, _ => 2 }, spell);

    internal static bool Accepts(RogueObservation state, uint spellId, double remainingMs) =>
        Valid(state) && remainingMs is > 0 and <= 60000 &&
        (spellId == state.Finisher && state.Points > 0 && state.Energy >= 35 ||
         spellId == state.Builder && state.Points < 5 && state.Energy >= 45);

    // The trainer and the live worker must select the same set of actions from every battle.
    internal static IEnumerable<(RogueObservation State, uint SpellId, uint Tick, long RemainingMs)> TrainingRows(
        CombatStep[] steps, long durationMs)
    {
        if (durationMs is <=0 or >600000 || steps.Length>128 || steps.Any(s=>s is null || s.Exclusion!=null)) yield break;
        var seen = new HashSet<uint>();
        for (int i=0; i<steps.Length; i++)
        {
            var s=steps[i];
            if (s is not { Acknowledged:not false, Exclusion:null, Feedback: "confirmed" or "kill_pending", OffsetMs: >= 0, Tick: > 0 } ||
                s.Candidates?.Contains(s.SpellId) != true ||
                (s.Feedback=="kill_pending" ? !CombatSequenceModel.TimingOnly(steps,i,durationMs)
                                            : !CombatSequenceModel.Fresh(steps,i))) continue;
            var state = new RogueObservation(s.Health, s.MaxHealth, s.Energy, s.Points, s.Builder, s.Finisher);
            long ms = durationMs - s.OffsetMs;
            if (!Accepts(state, s.SpellId, ms)) continue;
            // A forced action is not a comparison. Exclude it from cells which can affect a choice.
            if (InWindow(s.Health, s.MaxHealth, s.Points, s.Energy) &&
                (s.Candidates.Count(id => id != 6603) != 2 || !s.Candidates.Contains(s.Builder) || !s.Candidates.Contains(s.Finisher))) continue;
            if (seen.Add(s.Tick)) yield return (state, s.SpellId, s.Tick, ms);
        }
    }

    public void Observe(RogueObservation state, uint spellId, double remainingMs)
    {
        if (!Accepts(state, spellId, remainingMs) || Samples >= MaxSamples) return;
        var key = Key(state, spellId == state.Builder ? Build : Finish);
        var ms = Math.Min(remainingMs, CapMs);
        (spellId == state.Builder ? _builder : _finisher).Train(state, ms);
        _cells[key] = _cells.GetValueOrDefault(key).Next(ms);
        Samples++;
    }

    internal static bool InWindow(long health, long maximum, int points, int energy) =>
        points is 2 or 3 && energy >= 45 && health > 0 && health <= maximum / 3;

    public RoguePrediction Predict(RogueObservation state)
    {
        if (!Valid(state)) return new(0, false, 0, 0, 0, 0, "unsupported");
        var b = _cells.GetValueOrDefault(Key(state, Build));
        var f = _cells.GetValueOrDefault(Key(state, Finish));
        var buildMs = _builder.Predict(state);
        var finishMs = _finisher.Predict(state);
        var choice = b.Count == 0 || f.Count == 0 ? 0u : buildMs < finishMs ? state.Builder : state.Finisher;
        var reason = choice == 0 ? "missing_arm" :
            !InWindow(state.Health, state.MaximumHealth, state.Points, state.Energy) ? "outside_window" :
            Math.Min(b.Count, f.Count) < MinimumArmSamples ? "sparse" :
            (buildMs - finishMs) * (b.Mean - f.Mean) <= 0 || Math.Abs(buildMs - finishMs) <= 100 ? "disagreement" :
            Math.Abs(b.Mean - f.Mean) <= 100 + 2 * Math.Sqrt(b.VarianceOfMean + f.VarianceOfMean)
                ? "uncertain" : "supported";
        return new(choice, reason == "supported", b.Count, f.Count, buildMs, finishMs, reason);
    }

    public static RogueLearningModel Load()
    {
#if WINDOWS
        if (Wow.Core.Hunting.ModelLibrary.Current?.Files.GetValueOrDefault("Combat") is {} bytes)
            return Read(new MemoryStream(bytes,false));
#endif
        using var stream = typeof(RogueLearningModel).Assembly.GetManifestResourceStream(ResourceName);
        return stream is null ? new() : Read(stream);
    }

    // Numeric tuples survive assembly renaming. Keep the two regressors together
    // with the contextual observations used to restrict intervention.
    internal void Save(Stream output)
    {
        var rows = new List<double[]> { new double[] { Version, Build, Finish, Samples },
            _builder.Export(Build), _finisher.Export(Finish) };
        foreach (var (k, v) in _cells.OrderBy(p => p.Key.Points).ThenBy(p => p.Key.Health)
                     .ThenBy(p => p.Key.Maximum).ThenBy(p => p.Key.Energy).ThenBy(p => p.Key.Spell))
            rows.Add([k.Points, k.Health, k.Maximum, k.Energy, k.Spell, v.Count, v.Mean, v.M2]);
        JsonSerializer.Serialize(output, rows);
    }

    internal static RogueLearningModel Read(Stream stream)
    {
        try
        {
            var rows = JsonSerializer.Deserialize<double[][]>(stream);
            if (rows is not { Length: > 3 } || rows[0] is not [Version, Build, Finish, > 0 and <= MaxSamples])
                return new();
            var model = new RogueLearningModel();
            int builders = 0;
            foreach (var r in rows.Skip(3))
            {
                if (r is not [>= 0 and <= 5, >= 0 and <= 11, >= 0 and <= 5, >= 0 and <= 2, Build or Finish,
                            >= 1 and <= MaxSamples, > 0 and <= CapMs, >= 0] ||
                    r.Take(6).Any(x => x != Math.Truncate(x)) ||
                    (r[4] == Finish ? r[0] == 0 : r[0] == 5) ||
                    r[7] > r[5] * r[6] * (CapMs - r[6]) + 0.01 || r[5] == 1 && r[7] != 0 ||
                    model.Samples + r[5] > MaxSamples) return new();
                var key = new Cell((int)r[0], (int)r[1], (int)r[2], (int)r[3], (uint)r[4]);
                if (!model._cells.TryAdd(key, new((int)r[5], r[6], r[7]))) return new();
                model.Samples += (int)r[5];
                if (key.Spell == Build) builders += (int)r[5];
            }
            return model.Samples == rows[0][3] && model._builder.Import(rows[1], Build, builders) &&
                model._finisher.Import(rows[2], Finish, model.Samples - builders) ? model : new();
        }
        catch (Exception e) when (e is JsonException or IOException or NotSupportedException)
        {
            return new();
        }
    }
}
