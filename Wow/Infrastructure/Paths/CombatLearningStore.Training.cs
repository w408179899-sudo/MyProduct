using System.IO.Compression;
using System.Text.Json;
using Wow.Core.Hunting;

namespace Wow.Infrastructure.Paths;

internal sealed partial class CombatLearningStore
{
    // Export on demand from the same committed battle/timeline pair. No new
    // gameplay reads, persistent second log or external transport.
    internal int ExportTraining(string key, string destination)
    {
        if (!ValidKey(key) || !destination.EndsWith(".jsonl.gz", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Expected a training log destination.");
        string temp = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            int count = Inspect(db =>
            {
                using var cmd = db.CreateCommand();
                cmd.CommandText = """
                    SELECT b.BattleId,b.EndedAt,b.ClassId,b.PlayerLevel,b.EntryId,b.TargetLevel,
                           b.MaxHealth,b.DurationMs,b.Outcome,b.Contested,b.Steps,t.Data,p.Version
                    FROM CombatTimeline t JOIN Battles b ON t.BattleId=b.BattleId AND t.EndedAt=b.EndedAt
                    JOIN CombatProfiles p ON p.Scope=t.Scope AND p.ClassId=b.ClassId
                    WHERE t.Scope=$key AND t.EndedAt BETWEEN $cutoff AND $now
                    ORDER BY t.EndedAt,t.BattleId
                    """;
                var now = DateTimeOffset.UtcNow;
                cmd.Parameters.AddWithValue("$key",key);
                cmd.Parameters.AddWithValue("$cutoff",now.AddDays(-7).ToUnixTimeMilliseconds());
                cmd.Parameters.AddWithValue("$now",now.ToUnixTimeMilliseconds());
                using var rows = cmd.ExecuteReader();
                using var file = new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None);
                using var zip = new GZipStream(file, CompressionLevel.Fastest);
                var version=typeof(CombatLearningStore).Assembly.GetName().Version?.ToString();
                // Per-file ordinals allow grouping without shipping persistent gear fingerprints.
                var groups=new Dictionary<string,int>(StringComparer.Ordinal);
                int? Group(string? value)
                {
                    if (string.IsNullOrEmpty(value)) return null;
                    if (!groups.TryGetValue(value,out var id)) groups.Add(value,id=groups.Count+1);
                    return id;
                }
                long bytes=0;
                void WriteRow<T>(T value,bool battle=false)
                {
                    var data=JsonSerializer.SerializeToUtf8Bytes(value);
                    bytes+=data.Length+1;
                    if(data.Length>1024*1024 || bytes>512L*1024*1024)
                        throw new InvalidDataException("Training export exceeds the import limit.");
                    if(battle)
                    {
                        using var doc=JsonDocument.Parse(data);
                        CombatTrainingValidation.ValidateObservations(doc.RootElement);
                    }
                    zip.Write(data);
                    zip.WriteByte((byte)'\n');
                }
                int n=0;
                while (rows.Read())
                {
                    using var source=rows.IsDBNull(11) ? null : JsonDocument.Parse(rows.GetFieldValue<byte[]>(11));
                    bool observed=source!=null && CombatTrainingValidation.HasStoredObservations(source.RootElement);
                    var t = source?.RootElement.Deserialize<BattleTimeline>();
                    if (t is { Format: not 1 }) throw new InvalidDataException();
                    var steps=CombatTrainingValidation.StoredSteps(rows.GetString(10),t?.ObservationVersion==2);
                    if(steps.Any(s=>s.Candidates is null || s.Candidates.Length>128 || s.Feedback is null ||
                        (t?.Clean==true && s.Feedback is ("confirmed" or "kill_pending") &&
                         !s.Candidates.Contains(s.SpellId)))) throw new InvalidDataException("Invalid combat step.");
                    // Explicit allowlist. Keep battle time and action ticks for
                    // ordering and deduplication, never copy a raw profile or timeline.
                    bool rogue=rows.GetInt32(2)==4;
                    var line = new
                    {
                        Format="combat-training-v2", BattleId=Guid.Parse(rows.GetString(0)),
                        ExportVersion=version,
                        BaselineVersion=rows.GetString(12)==(rogue?CombatProgress.BaselineVersion:CombatProgress.BuiltInVersion)
                            ? rows.GetString(12) : null,
                        Policy=t?.Version==CombatEvolution.Version ? CombatEvolution.Version : null,
                        EndedAt=rows.GetInt64(1), ClassId=rows.GetInt32(2),
                        PlayerLevel=rows.IsDBNull(3)?(int?)null:rows.GetInt32(3), EntryId=rows.GetInt64(4),
                        TargetLevel=rows.IsDBNull(5)?(int?)null:rows.GetInt32(5),
                        MaxHealth=rows.GetInt64(6), DurationMs=rows.GetInt64(7),
                        Outcome=Code(rows.GetString(8)), Contested=rows.GetBoolean(9),
                        Clean=t is { Clean:true, AddedEnemy:false, Exclusion:null },
                        Steps=steps.Select(s=>new
                        {
                            s.OffsetMs,s.Tick,Health=rogue || s.MaxHealth>0 ? s.Health : (long?)null,
                            MaxHealth=rogue || s.MaxHealth>0 ? s.MaxHealth : (long?)null,
                            Energy=rogue ? s.Energy : (int?)null,Points=rogue ? s.Points : (int?)null,s.Builder,s.Finisher,
                            s.Baseline,s.Suggested,s.SpellId,Rank=Rank(s.SpellId),s.Candidates,s.Acknowledged,s.PlayerHealth,
                            s.MaxEnergy,s.GlobalCooldown,s.Busy,s.Distance,s.AfterHealth,s.AfterPoints,
                            s.AfterEnergy,s.FeedbackMs,s.ChaseMs,s.ChaseHealth,s.Intervened,
                            Prediction=Code(s.Prediction),Reason=Code(s.Reason),Feedback=Code(s.Feedback),Exclusion=Code(s.Exclusion)
                        }),
                        Timeline=t is null ? null : new
                        {
                            SkillMode=Code(t.SkillMode),t.ObservationVersion,t.InitialTargetHealth,t.EnemyRank,t.PetActive,t.PetAttacking,
                            t.Effects,t.Observations,t.TravelYards,t.InRangeMs,t.ObstructedFrames,
                            GearGroup=Group(t.Equipment),SkillsGroup=Group(t.Loadout),
                            t.Complete,t.AddedEnemy,t.Aggressive,t.Nearby,t.InitialHealth,t.MaximumHealth,
                            t.FinalHealth,t.HealthLoss,t.SearchMs,t.SelectionMs,t.CycleMs,t.PostMs,t.CareMs,
                            t.LootMs,t.WaitMs,t.PursuitMs,t.PursuitYards,Exclusion=Code(t.Exclusion),
                            Skills=t.Skills.Select(s=>new {s.Id,Rank=Rank(s.Id),s.EnergyCost,Bound=s.CatalogAvailable ? s.Bound : (bool?)null,s.Enabled,s.Learned,
                                s.CatalogAvailable,SelectionSource=Code(s.SelectionSource),Family=Code(s.Description?.Family)}),
                            Actions=t.Actions.Select(a=>new
                            {
                                DecisionGroup=Group(a.Choice.Context),Stage=Code(a.Choice.Stage),Baseline=Option(a.Choice.Baseline,a.Choice.Stage),
                                Selected=Option(a.Choice.Selected,a.Choice.Stage),Suggested=Option(a.Choice.Suggested,a.Choice.Stage),
                                Candidates=a.Choice.Candidates.Select(c=>Option(c,a.Choice.Stage)),Reason=Code(a.Choice.Reason),
                                a.Choice.Probability,a.Choice.Trial,a.Choice.Guided,a.Choice.Revision,
                                a.AtMs,a.Health,a.Points,a.Energy,a.Distance,Result=Code(a.Result),a.ObservedMs,
                                Compared=a.Comparison?.Accepted
                            }),
                            Sequences=t.Sequences.Select(s=>new {s.Prefix,s.Baseline,s.Suggested,s.Selected,
                                s.Actual,s.AtMs,Reason=Code(s.Reason),Result=Code(s.Result),s.ActionIndex,s.StepIndex,s.StateChanged,s.TimingOnly,s.ObservedMs}),
                            ThrowOpening=t.ThrowOpening is {} o ? new {o.InitialRange,o.Range,o.TravelYards,o.ApproachMs,o.Approached,o.Walking} : null,
                            Retreat=t.Retreat is {} r ? new {r.OffsetMs,r.Health,r.MaximumHealth,r.Distance,r.Speed,ThrowStatus=Code(r.ThrowStatus)} : null,
                            Gap=t.ThrowGap is {} g ? new {g.Frames,g.Prefix,g.Health,g.MaximumHealth,g.Points,g.Energy,g.Distance,g.ActionIndex} : null
                        }
                    };
                    // Deserialization can fill in absent fields and recompute health deltas.
                    // Check the original values separately from the allowlisted export.
                    if(observed)
                        CombatTrainingValidation.ValidateObservations(JsonSerializer.SerializeToElement(
                            new {line.ClassId,line.Clean,line.Steps}),source!.RootElement);
                    WriteRow(line,battle:true);
                    n++;
                }
                WriteRow(new { Format="combat-training-end-v2", Count=n });
                return n;
            },0,-1);
            if (count<0) throw new InvalidDataException("Could not read training data.");
            if (count>0) File.Move(temp,destination,overwrite:true);
            Log("combat.learning.training_export",new() { ["battles"]=count, ["days"]=7, ["format"]=2 });
            return count;
        }
        finally { File.Delete(temp); }
    }

    // Only exact ranks. A catalog position or a higher spell ID does not imply a rank.
    private static int? Rank(uint id) => CombatTrainingValidation.KnownRank(id);

    private static string? Code(string? value) => value switch
    {
        null => null,
        "Manual" or "Enhanced" or "Automatic" or "disabled" or "discovered" or "configured" or
        "observe" or "unbound" or "riposte" or "Riposte" or "Backstab" or "Shank" or "Slice" or
        "confirmed" or "kill_pending" or "no_effect" or "pending" or "blocked" or "aborted" or
        "planned" or "expired" or "kill" or "death" or "claimed" or "interrupted" or "cancelled" or
        "stalled" or "unsafe_area" or "defense_or_contest" or "deferred_defense" or "additional_attacker" or
        "input_unacknowledged" or "opening" or "target" or "approach" or "pursuit" or "melee" or
        "wait" or "sequence" or "closer" or "throw" or "chase" or "strike" or "brief_wait" or "trial" or "control" or
        "builder" or "finisher" or "swing" or "priority" or "defense_switch" or "elite" or "pet" or
        "retry_out_of_order" or "stale_feedback" or "missing_rogue_state" or "combination_throw" or "finishing_throw" or "equipment_changed" or "session_changed" or
        "build" or "finish" or "near" or "far" or "Build" or "Finish" or "execute" or "utility_trial" or "learned_sequence" or
        "sight_or_area" or "ready" or "excluded" or "not_configured" or "health_scale_changed" or
        "health_increase" or "step_limit" or "unsupported" or "missing_arm" or "outside_window" or
        "sparse" or "disagreement" or "uncertain" or "supported" or
        "holdout" or "stable" or "reserved" or "budget" or "shadow" or "warmup" or "unsafe" => value,
        _ => "other"
    };

    private static string? Option(string? value,string stage)
    {
        if (stage=="closer" && value is {Length:16} && value.All(char.IsAsciiHexDigitUpper)) return value;
        if (stage=="sequence" && uint.TryParse(value,out var spell) && spell>0)
            return spell.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (stage is "target" or "approach" && value?.StartsWith("type_",StringComparison.Ordinal)==true &&
            uint.TryParse(value.AsSpan(5),out var entry) && entry>0)
            return "type_"+entry.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return Code(value);
    }

}
