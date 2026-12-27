using System.Text.Json;
using Wow.Core.Skills;

namespace Wow.Core.Hunting;

// No runtime handles or account identifiers in this payload. One envelope per role.
internal sealed class CombatProgress
{
    internal static readonly string BuiltInVersion = VersionTag();
    internal static string BaselineVersion => ModelLibrary.Current?.Manifest.Files.GetValueOrDefault("Combat") is {} hash
        ? CombatEvolution.Version + "-" + hash[..16] : BuiltInVersion;

    private static string VersionTag()
    {
        using var resource = typeof(RogueLearningModel).Assembly.GetManifestResourceStream(RogueLearningModel.ResourceName);
        return CombatEvolution.Version + "-" + (resource is null ? "none" :
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(resource))[..16]);
    }

    public int Format { get; init; } = 1;
    public byte[] Policy { get; set; } = [];
    public long Battles { get; set; }
    public long Kills { get; set; }
    public long Deaths { get; set; }
    public long Trained { get; set; }
    public CombatSequenceModel? Sequences { get; set; }
    public bool YieldSequenceTurn { get; set; }
    public long Proposed { get; set; }
    public long Changed { get; set; }
    public long Confirmed { get; set; }
    public long ActiveMs { get; set; }
    public long Cycles { get; set; }
    public long ControlMs { get; set; }
    public long ControlCount { get; set; }
    public long AlternativeMs { get; set; }
    public long AlternativeCount { get; set; }
    public Dictionary<string, SkillExperience> Skills { get; init; } = [];
    public Dictionary<string, EnemyExperience> Enemies { get; init; } = [];
    public Dictionary<string, EnemyExperience> Families { get; init; } = [];

    internal byte[] Save(CombatEvolution evolution)
    {
        Policy = evolution.Save();
        return JsonSerializer.SerializeToUtf8Bytes(this);
    }

    internal static CombatProgress Read(byte[]? data)
    {
        if (data is null) return new();
        if (data.Length > 4 * 1024 * 1024 ||
            JsonSerializer.Deserialize<CombatProgress>(data) is not
                { Format: 1, Battles: >= 0, Policy.Length: > 0, Skills.Count: <= 96,
                    Enemies.Count: <= 128, Families.Count: <= 64 } result ||
            result.Skills.Values.Any(x => x is null) || result.Enemies.Values.Any(x => x is null) ||
            result.Families.Values.Any(x => x is null))
            throw new InvalidDataException("Invalid combat progress.");
        result.Sequences?.Validate();
        return result;
    }

    internal static byte[] Previous(byte[] data)
    {
        var saved = Read(data);
        var policy = CombatEvolution.Restore(saved.Policy);
        if (policy.LoadFailed) throw new InvalidDataException("Invalid combat policy.");
        policy.Rollback();
        return saved.Save(policy);
    }

    internal static string Family(int? level, int? target, long max, bool aggressive) =>
        $"{(level.HasValue && target.HasValue ? Math.Clamp(target.Value-level.Value,-3,3) : 9)}-{max/100}-{(aggressive?1:0)}";

    internal EnemyExperience? KnownEnemy(CombatRecord record, bool aggressive)
        => Prior(record.EntryId, record.PlayerLevel, record.TargetLevel, record.MaxHealth, aggressive);

    internal EnemyExperience? Prior(uint entry, int? level, int? target, long maxHealth, bool aggressive)
    {
        if (entry != 0 && Enemies.GetValueOrDefault($"{entry}-{target}-{level}") is { Battles: >= 5 } known)
            return known;
        return Families.GetValueOrDefault(Family(level, target, maxHealth, aggressive));
    }
    private static string EnemyKey(CombatRecord b) => $"{b.EntryId}-{b.TargetLevel}-{b.PlayerLevel}";

    internal void Learn(CombatRecord battle, BattleTimeline t)
    {
        Battles++;
        if (battle.Outcome == "death") Deaths++;
        if (battle.Outcome == "kill") Kills++;
        Proposed += t.Actions.Count(x => x.Choice.Stage!="sequence" && x.Choice.Suggested != x.Choice.Baseline)
            + t.Sequences.Count(x=>x.Suggested!=0 && x.Suggested!=x.Baseline);
        Changed += t.Actions.Count(x => x.Changed && x.Result is "pending" or "confirmed" or "no_effect" or "kill_pending");
        Confirmed += t.Actions.Count(x => x.Changed && x.Result == "confirmed");
        if (!t.Clean) return;
        if (t.Complete)
        {
            Cycles++;
            ActiveMs += t.CycleMs;
            if (t.Actions.Any(x => x.Changed && x.Result == "confirmed"))
            {
                AlternativeMs += t.CycleMs;
                AlternativeCount++;
            }
            else if (t.Actions.All(x => !x.Changed))
            {
                ControlMs += t.CycleMs;
                ControlCount++;
            }
        }
        if (battle.EntryId != 0) Touch(Enemies, EnemyKey(battle), 128).Add(battle, t);
        Touch(Families, Family(battle.PlayerLevel, battle.TargetLevel, battle.MaxHealth, t.Aggressive), 64).Add(battle, t);
        foreach (var s in battle.Steps.Where(x => x.SpellId != 0))
        {
            var key = $"{t.Loadout}{t.Equipment}-{s.SpellId}-{(s.Finisher == s.SpellId ? s.Points : 0)}";
            var exp = Touch(Skills, key, 96);
            exp.Attempts++;
            if (s.Feedback == "confirmed")
            {
                exp.Confirmed++;
                if (s.FeedbackMs is >= 0 and <= 10000)
                {
                    exp.DelayMs += s.FeedbackMs.Value;
                    exp.Timed++;
                }
            }
            // Health deltas can include white swings and external damage.
            // Store subsequent outcomes, never manufacture individual hit damage.
            if (s.Feedback is "confirmed" or "kill_pending")
            {
                exp.Outcomes++;
                long remaining = Math.Max(0, battle.DurationMs - s.OffsetMs);
                exp.RemainingMs += Math.Min(8000, remaining);
                if (remaining <= 1000) exp.KillWithinSecond++;
            }
        }
        T Touch<T>(Dictionary<string,T> table, string key, int cap) where T : Experience, new()
        {
            if (!table.TryGetValue(key, out var row))
            {
                if (table.Count >= cap) table.Remove(table.MinBy(p => p.Value.Last).Key);
                table.Add(key, row = new());
            }
            row.Last = Battles;
            return row;
        }
    }
}

internal abstract class Experience { public long Last { get; set; } }
internal sealed class SkillExperience : Experience
{
    public long Attempts { get; set; }
    public long Confirmed { get; set; }
    public long DelayMs { get; set; }
    public long Timed { get; set; }
    public long Outcomes { get; set; }
    public long RemainingMs { get; set; }
    public long KillWithinSecond { get; set; }
}
internal sealed class EnemyExperience : Experience
{
    public long Battles { get; set; }
    public long TimeMs { get; set; }
    public long FollowMs { get; set; }
    public long FlightOpportunities { get; set; }
    public long GapOpportunities { get; set; }
    public long DamageTaken { get; set; }
    public long DamageObservations { get; set; }
    public long MaximumHealthSum { get; set; }
    public long Retreats { get; set; }
    public double RetreatFractionSum { get; set; }
    public double RetreatSpeedSum { get; set; }
    public double PursuitYards { get; set; }
    public DateTimeOffset? LastSeen { get; set; }
    internal bool ExcessiveLoss(long maximum) => maximum > 0 && DamageObservations >= 5 &&
        DamageTaken / (double)DamageObservations >= .40 * maximum;
    internal void Add(CombatRecord battle, BattleTimeline t)
    {
        Battles++;
        LastSeen = battle.EndedAt;
        MaximumHealthSum += battle.MaxHealth;
        PursuitYards += t.PursuitYards;
        if (t.Retreat is { MaximumHealth: > 0 } retreat)
        {
            Retreats++;
            RetreatFractionSum += retreat.Health / (double)retreat.MaximumHealth;
            RetreatSpeedSum += retreat.Speed;
        }
        TimeMs += battle.DurationMs;
        FollowMs += battle.Steps.Sum(x => (long)x.ChaseMs);
        if (t.Actions.Any(x => x.Choice.Stage == "pursuit" && x.Choice.Candidates.Length > 1))
        {
            if (t.ThrowGap is null) FlightOpportunities++;
            else GapOpportunities++;
        }
        if (t.HealthLoss is { } loss) { DamageTaken += loss; DamageObservations++; }
    }
}

internal sealed record SequenceComparison(int TrialCount, int ControlCount, bool Accepted, bool Promoted, bool Rejected);

internal sealed record StageDecision(EvolutionChoice Choice, int AtMs, uint Tick, long? Health,
    int? Points, int? Energy, double? Distance)
{
    public string Result { get; set; } = "planned";
    public double? ObservedMs { get; set; }
    public long Publication { get; init; }
    public double InferenceMs { get; init; }
    public int? ResolvedMs { get; set; }
    public bool Changed => Choice.Selected != Choice.Baseline;
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public SequenceComparison? Comparison { get; set; }
}

internal sealed record CombatSearchOption(uint EntryId, int? Level, bool Aggressive, double? Distance, string Eligibility);
internal sealed record CharacterSkill(uint Id, string Role, int? EnergyCost, bool Bound, bool Enabled)
{
    public string? SelectionSource { get; init; }
    public CombatSkillFacts? Description { get; init; }
    public bool? Learned { get; init; }
    public bool CatalogAvailable { get; init; }
}

// Configured costs belong to CharacterSkill. Facts describe the verified planner
// contract. The live action state always decides range, GCD and availability.
internal sealed record CombatSkillFacts(string Family, string Target, string? Points, string RangeCheck,
    bool? Stationary, bool? RequiresEquipment, string Source)
{
    public string Revision { get; init; } = "1.60.1.71619/v1";
    public static CombatSkillFacts? For(byte classId, uint spell) => classId != 4 ? null : spell switch
    {
        53 => new("builder","hostile","increase","rear",null,null,"RoguePlanner/feedback"),
        1752 or 1757 => new("builder","hostile","increase","action",null,null,"RoguePlanner/feedback"),
        2098 or 6760 => new("finisher","hostile","consume","action",null,null,"RoguePlanner/feedback"),
        14251 => new("riposte","hostile",null,"action",null,null,"RoguePlanner/feedback"),
        2764 => new("throw","hostile",null,"opening",true,true,"SkillRotation/OpeningSkills"),
        6603 => new("swing","hostile",null,"melee",null,null,"MeleeStart"),
        _ => null
    };
}
internal sealed partial class BattleTimeline
{
    public int Format { get; init; } = 1;
    public string Version { get; init; } = CombatEvolution.Version;
    public string Loadout { get; set; } = "";
    public string? Equipment { get; set; }
    public uint? Map { get; set; }
    public string? Mode { get; set; }
    public int? MainPage { get; set; }
    public bool HighHistoricalLoss { get; set; }
    public int ObstructedFrames { get; set; }
    public long? InRangeMs { get; set; }
    public string? SkillMode { get; set; }
    public CharacterSkill[] Skills { get; set; } = [];
    public long Publication { get; set; }
    public int Nearby { get; set; }
    public int Eligible { get; set; }
    public CombatSearchOption[] Options { get; set; } = [];
    public int Abandoned { get; set; }
    public int EmptySearches { get; set; }
    public long SearchMs { get; set; }
    public long SelectionMs { get; set; }
    public long LootMs { get; set; }
    public long CareMs { get; set; }
    public long PostMs { get; set; }
    public long CycleMs { get; set; }
    public long? HealthLoss { get; set; }
    public long? InitialHealth { get; set; }
    public long? MaximumHealth { get; set; }
    public long? FinalHealth { get; set; }
    public bool Aggressive { get; set; }
    public bool AddedEnemy { get; set; }
    public bool Complete { get; set; }
    public bool Clean { get; set; }
    public int? Finisher { get; set; }
    public int? Opener { get; set; }
    public string? Exclusion { get; set; }
    public int Learned { get; set; }
    public long WaitMs { get; set; }
    public double TravelYards { get; set; }
    public List<StageDecision> Actions { get; init; } = [];
    public List<CombatSequenceTrace> Sequences { get; init; } = [];
    public Dictionary<string,int> Skipped { get; init; } = [];
}
