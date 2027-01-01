using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;
using Wow.Core.Accounts;
using Wow.Core.Skills;

namespace Wow.Application.AIIntegration;

// A rotation owns the pending correlation. No game object, credential, key binding or address
// crosses the queue. The only inputs are the published dispatch baseline and settled feedback.
internal sealed class CombatExport(string folder)
{
    internal static readonly string Instance = Guid.NewGuid().ToString("N");
    private static readonly Channel<(string Folder, object Row)> Queue =
        Channel.CreateBounded<(string, object)>(new BoundedChannelOptions(1024) { SingleReader = true });
    private static long _lost;
    internal static long Lost => Interlocked.Read(ref _lost);
    private string? _root;
    private string? _session;
    private SkillGameSession? _scope;
    private string? _decision;

    // No background task or output file while the switch is off.
    private static readonly Lazy<Task> Drain = new(() => Task.Run(DrainAsync));

    internal static volatile string? Automatic;
    private readonly bool _automatic = folder == Automatic;

    internal static CombatExport? Open()
    {
        try
        {
            var path = Environment.GetEnvironmentVariable("WOW_AI_EXPORT") ?? Automatic;
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) return null;
            _ = Drain.Value;
            return new(path);
        }
        catch (Exception) { return null; }
    }

    private static async Task DrainAsync()
    {
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        await foreach (var item in Queue.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                Directory.CreateDirectory(item.Folder);
                var path = Path.Combine(item.Folder, Instance + ".wow.jsonl");
                await File.AppendAllTextAsync(path, JsonSerializer.Serialize(item.Row, json) + "\n").ConfigureAwait(false);
            }
            catch (Exception) { Interlocked.Increment(ref _lost); }
        }
    }

    private bool Emit(object row)
    {
        if (_automatic && Automatic != folder) return false;
        if (Queue.Writer.TryWrite((folder, row))) return true;
        Interlocked.Increment(ref _lost);
        return false;
    }

    internal void Submitted(SkillCombatFrame baseline, AccountSkillSettings settings, CombatPreferences original,
        RogueDecision chosen, CombatPreferences applied, IReadOnlySet<uint>? allowed, bool? acknowledged)
    {
        try
        {
            if (baseline.Rogue is not { } state || baseline.Target == Guid.Empty) return;
            if (_scope != baseline.Session)
            {
                _session = Guid.NewGuid().ToString("N");
                _scope = baseline.Session;
                _root = null;
            }
            _root ??= Guid.NewGuid().ToString("N");
            var decision = Guid.NewGuid().ToString("N");
            var tick = Stopwatch.GetTimestamp();
            var utc = DateTimeOffset.UtcNow;
            var mechanical = RoguePlanner.Choose(baseline, settings.Priority, settings.Rogue, original);
            var candidates = settings.Priority.Where(skill =>
                (allowed == null || allowed.Contains(skill.SpellId)) &&
                original.SpentUtility?.Contains(skill.SpellId) != true &&
                RoguePlanner.Available(baseline, skill, settings.Rogue))
                .Select(skill => skill.SpellId).Distinct().ToArray();
            if (Emit(new
            {
                version = 1, kind = "submitted", instance = Instance, session = _session, root = _root, decision,
                snapshot = Guid.NewGuid().ToString("N"), receipt = Guid.NewGuid().ToString("N"),
                origin = "provider-published", tick, hz = Stopwatch.Frequency, utc, baseline.GameTick,
                build = typeof(CombatExport).Assembly.ManifestModule.ModuleVersionId,
                rules = settings.Rogue, legacyAdvice = applied.Advice?.SpellId,
                restricted = allowed != null, playerHealth = baseline.PlayerHealth?.Current, playerMaximum = baseline.PlayerHealth?.Maximum,
                actions = settings.Priority.Select(s => s.SpellId).Distinct().ToArray(), candidates,
                state.Health, state.MaximumHealth, state.Points, state.Energy, state.SliceActive, baseline.TargetDistance,
                mechanical = mechanical.SpellId, skill = chosen.SpellId, chosen.Preference, acknowledged,
                lost = Interlocked.Read(ref _lost)
            })) _decision = decision;
        }
        catch (Exception) { Interlocked.Increment(ref _lost); }
    }

    internal void Finish(string kind, SkillCombatFrame? frame = null, int presses = 1)
    {
        var decision = _decision;
        _decision = null;
        if (decision == null) return;
        try
        {
            var state = frame?.Rogue;
            Emit(new
            {
                version = 1, kind, instance = Instance, session = _session, root = _root, decision, presses,
                tick = Stopwatch.GetTimestamp(), utc = DateTimeOffset.UtcNow, gameTick = frame?.GameTick,
                snapshot = frame == null ? null : Guid.NewGuid().ToString("N"),
                health = state?.Health, maximumHealth = state?.MaximumHealth, points = state?.Points, energy = state?.Energy, targetDistance = frame?.TargetDistance,
                origin = frame == null ? null : "provider-published", lost = Interlocked.Read(ref _lost)
            });
        }
        catch (Exception) { Interlocked.Increment(ref _lost); }
    }

    internal void Reset()
    {
        Finish("unknown");
        _root = null;
    }
}
