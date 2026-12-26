using System.Text.Json;
using Microsoft.Data.Sqlite;
using Wow.Core.Hunting;
using Wow.Core.Skills;

// All inputs are raw batches. Never use an earlier aggregate as input to a new fit.
if (args.FirstOrDefault()=="--sequence-trials")
{
    try
    {
        if (args.Length!=3) throw new ArgumentException("TrainRogue --sequence-trials <combat-training.jsonl.gz> <hunt.db>");
        var trials=new SequenceTrials();
        foreach (var _ in TrainingLog.Read(args[1],true,new(){Trials=trials})) { }
        Console.WriteLine(JsonSerializer.Serialize(trials.Report(args[2])));
        return 0;
    }
    catch (Exception error) { Console.Error.WriteLine(error.Message); return 2; }
}
if (args.FirstOrDefault()=="--baseline-opportunities")
{
    try
    {
        if (args.Length<2 || args.Skip(1).Any(x=>x.EndsWith(".jsonl",StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("TrainRogue --baseline-opportunities <combat-training.jsonl.gz | combat-learning.db> ...");
        var report=new BaselineOpportunities();
        if (!Load(args[1..],false,out var rows,out _,out _,opportunities:report)) return 2;
        Console.WriteLine(JsonSerializer.Serialize(report.Summary(rows)));
        return 0;
    }
    catch (Exception error) { Console.Error.WriteLine(error.Message); return 2; }
}
if (args.FirstOrDefault()=="--baseline-coverage")
{
    try
    {
        if (args.Length!=2) throw new ArgumentException("TrainRogue --baseline-coverage <model.json>");
        using var input=File.OpenRead(args[1]);
        var loaded=RogueLearningModel.Read(input);
        if (loaded.Samples<=0) throw new InvalidDataException("Invalid or empty two-action model");
        Console.WriteLine(JsonSerializer.Serialize(BaselineAudit.Coverage(loaded)));
        return 0;
    }
    catch (Exception error) { Console.Error.WriteLine(error.Message); return 2; }
}
if (args.FirstOrDefault()=="--baseline-audit")
{
    try
    {
        if (args.Length<3) throw new ArgumentException("TrainRogue --baseline-audit <shipped-base.json> <raw logs and databases> ... [--later <fresh inputs> ...]");
        var history=new BaselineAudit();
        var split=Array.IndexOf(args,"--later",2);
        if (split==args.Length-1 || split==2) throw new ArgumentException("Expected historical inputs and later observations");
        if (!Load(args[2..(split<0?args.Length:split)],false,out var current,out _,out _,history)) return 2;
        Battle[] later=[];
        if (split>=0 && !Load(args[(split+1)..],false,out later,out _,out _)) return 2;
        if (split>=0 && later.Length==0) throw new InvalidDataException("No eligible later observations");
        return history.Verify(args[1],current,later);
    }
    catch (Exception error) { Console.Error.WriteLine(error.Message); return 2; }
}
if (args.FirstOrDefault()=="--sequence-compare")
{
    try
    {
        if (args.Length!=2) throw new ArgumentException("TrainRogue --sequence-compare <plan.json>");
        return SequenceComparison.Run(args[1],(files,legacy)=>
        {
            if (files.Length==0 || !legacy && files.Any(x=>x.EndsWith(".jsonl",StringComparison.OrdinalIgnoreCase)) ||
                !Load(files,true,out var rows,out _,out _)) throw new InvalidDataException("Invalid sequence inputs");
            return rows;
        });
    }
    catch (Exception e) { Console.Error.WriteLine(e.Message); return 2; }
}
if (args.FirstOrDefault()=="--class-stats") return ClassStats.Run(args);
if (args is ["--upgrade", "Combat" or "Sequence", var currentFile,var outputFile,.. var inputs] && inputs.Length>0)
{
    bool combo=args[1]=="Sequence";
    var sources=inputs.SelectMany(path=>Directory.Exists(path) ? Directory.GetFiles(path,"*.jsonl.gz") : new[]{path}).ToArray();
    if (!Load(sources,combo,out var history,out _,out _)) return 2;
    return ModelComparison.Upgrade(history,combo,currentFile,outputFile);
}
bool audit=args.FirstOrDefault()=="--sequence-audit";
bool sequences = audit || args.FirstOrDefault() == "--sequences";
if (sequences) args=args.Skip(1).ToArray();
string? index=null;
if (audit)
{
    if (args.Length<3 || !args[0].EndsWith(".json",StringComparison.OrdinalIgnoreCase) ||
        File.Exists(args[0]) || args.Skip(2).Any(x=>x.EndsWith(".jsonl",StringComparison.OrdinalIgnoreCase)))
    {
        Console.Error.WriteLine("TrainRogue --sequence-audit <new-private-index.json> <existing-model.json> <combat-training.jsonl.gz | combat-learning.db> ...");
        return 2;
    }
    index=args[0];
    args=args.Skip(1).ToArray();
}
if (args.Length < 2 || !args[0].EndsWith(".json", StringComparison.OrdinalIgnoreCase))
{
    Console.Error.WriteLine("TrainRogue [--sequences] <output.json> <combat-training.jsonl.gz | legacy-probe.jsonl | combat-learning.db> ...");
    return 2;
}

if (!Load(args.Skip(1).ToArray(),sequences,out var ordered,out var duplicates,out var excluded)) return 2;

static bool Load(string[] files,bool sequences,out Battle[] ordered,out int duplicates,out int excluded,BaselineAudit? history=null,BaselineOpportunities? opportunities=null)
{
    ordered=[];
    var identities=new TrainingIdentities {Opportunities=opportunities};
    var seen = new HashSet<string>(StringComparer.Ordinal);
    var matchLegacy = files.Any(p=>p.EndsWith(".jsonl",StringComparison.OrdinalIgnoreCase));
    var shots = new HashSet<(long, uint, uint, long)>();
    var battles = new List<Battle>();
    duplicates = excluded = 0;
    foreach (var input in files.OrderBy(p=>p.EndsWith(".jsonl",StringComparison.OrdinalIgnoreCase)).ThenBy(p=>p,StringComparer.Ordinal))
    {
        var extension = Path.GetExtension(input).ToLowerInvariant();
        try
        {
            using var archive = extension == ".jsonl" ? File.OpenRead(input) : null;
            IEnumerable<Battle> source = extension switch
            {
                ".jsonl" => Archive(archive!,history),
                ".gz" when input.EndsWith(".jsonl.gz",StringComparison.OrdinalIgnoreCase) => TrainingLog.Read(input,sequences,identities),
                ".db" => Database(input, sequences, identities,history),
                _ => throw new ArgumentException("Expected .jsonl.gz, .jsonl or .db input")
            };
            // Iterate inside the exception boundary. No output is opened until all
            // inputs, including gzip trailers and trailing legacy markers, pass.
            foreach (var battle in source)
            {
                if (!seen.Add(battle.Id)) { duplicates++; continue; }
                var unique = new HashSet<uint>();
                var clean = new List<Sample>();
                bool gap=false;
                foreach (var s in battle.Actions)
                {
                    if (s.Tick == 0 || !(sequences ? SequenceFit.Accepts(s) :
                            RogueLearningModel.Accepts(s.State, s.Spell, s.Ms)))
                    {
                        excluded++;
                        gap=true;
                        continue;
                    }
                    // A probe and a DB may describe the same published action. Match ticks
                    // within the same wall-clock window in addition to deduplicating battle IDs.
                    var second = battle.End / 1000;
                    if (!unique.Add(s.Tick) || archive is not null && Enumerable.Range(-1, 3).Any(delta =>
                            shots.Contains((second + delta, s.Tick, s.Spell, s.State.Health))))
                    {
                        duplicates++;
                        gap=true;
                        continue;
                    }
                    if (matchLegacy) shots.Add((second, s.Tick, s.Spell, s.State.Health));
                    clean.Add(s with { Gap=gap || s.Gap });
                    gap=false;
                }
                if (clean.Count > 0) battles.Add(battle with { Actions = clean });
            }
        }
        catch (Exception error) when (error is IOException or InvalidDataException or JsonException
            or SqliteException or KeyNotFoundException or FormatException or InvalidOperationException or ArgumentException
            or UnauthorizedAccessException or OverflowException)
        {
            Console.Error.WriteLine($"Cannot import {input}. {error.GetType().Name}. Existing output unchanged.");
            return false;
        }
    }

    ordered = battles.OrderBy(b => b.End).ThenBy(b => b.Id, StringComparer.Ordinal).ToArray();
    return true;
}

if (ordered.Length < 2)
{
    Console.Error.WriteLine("Too few eligible encounters. Existing output unchanged.");
    return 1;
}
var cut = ordered.Length * 4 / 5;
if (sequences)
{
    try { return SequenceFit.Export(ordered,cut,args[0],index); }
    catch (Exception e) when (audit && e is IOException or UnauthorizedAccessException or InvalidDataException)
    {
        Console.Error.WriteLine("Sequence audit failed. "+e.Message);
        return 2;
    }
}
var model = new RogueLearningModel();
var train = ordered.Take(cut).SelectMany(b => b.Actions).ToArray();
var validation = ordered.Skip(cut).SelectMany(b => b.Actions).ToArray();
foreach (var s in train) model.Observe(s.State, s.Spell, s.Ms);
var means = train.GroupBy(s => s.Spell == s.State.Builder).ToDictionary(g => g.Key, g => g.Average(s => Math.Min(s.Ms, RogueLearningModel.CapMs)));
int supported = 0, trusted = 0;
double abs = 0, naive = 0;
foreach (var s in validation)
{
    var p = model.Predict(s.State);
    if (p.Trusted) trusted++;
    var ms = s.Spell == s.State.Builder ? p.BuildMs : p.FinishMs;
    if (ms == 0) continue;
    supported++;
    abs += Math.Abs(ms - Math.Min(s.Ms, RogueLearningModel.CapMs));
    if (means.TryGetValue(s.Spell == s.State.Builder, out var mean))
        naive += Math.Abs(mean - Math.Min(s.Ms, RogueLearningModel.CapMs));
}
Console.WriteLine($"Chronological holdout: train={cut} battles/{train.Length} steps, test={ordered.Length-cut} battles/{validation.Length} steps, predicted={supported}, trusted={trusted}");
if (supported > 0)
    Console.WriteLine($"Known-context observed-arm MAE (capped ms): model={abs/supported:F1}, arm-average={naive/supported:F1}");

// Refit the release candidate including the validation encounters after evaluation.
foreach (var s in validation) model.Observe(s.State, s.Spell, s.Ms);
if (model.Samples != train.Length + validation.Length) throw new InvalidDataException("Unexpected training row count");
using var bytes = new MemoryStream();
model.Save(bytes);
bytes.Position = 0;
if (RogueLearningModel.Read(bytes).Samples != model.Samples) throw new InvalidDataException("Invalid model");
var temp = args[0] + "." + Guid.NewGuid().ToString("N") + ".tmp";
try
{
    File.WriteAllBytes(temp, bytes.ToArray());
    File.Move(temp, args[0], overwrite: true);
}
finally { File.Delete(temp); }
Console.WriteLine($"Fit: encounters={ordered.Length} samples={model.Samples} filteredInvalidSteps={excluded} duplicateRowsOrBattles={duplicates} bytes={bytes.Length}");
foreach (var group in train.Concat(validation).GroupBy(s => (s.Spell, s.State.Points)).OrderBy(x => x.Key))
    Console.WriteLine($"spell={group.Key.Spell} points={group.Key.Points} count={group.Count()}");
return 0;

static IEnumerable<Battle> Database(string input, bool sequences,TrainingIdentities identities,BaselineAudit? history)
{
    using var db = new SqliteConnection(new SqliteConnectionStringBuilder
    {
        DataSource = Path.GetFullPath(input), Mode = SqliteOpenMode.ReadOnly, Pooling = false
    }.ToString());
    db.Open();
    using var query = db.CreateCommand();
    query.CommandText="SELECT 1 FROM sqlite_master WHERE type='table' AND name='CombatTimeline'";
    bool profiles=query.ExecuteScalar()!=null;
    var join=profiles ? "LEFT JOIN CombatTimeline t ON t.BattleId=b.BattleId" : "";
    var fields=profiles ? ",t.EndedAt,t.Data" : "";
    query.CommandText = $"""
        SELECT b.BattleId,b.EndedAt,b.DurationMs,b.Steps{fields} FROM Battles b {join}
        WHERE b.ClassId=4 AND b.Contested=0 AND b.Outcome='kill' AND b.DurationMs BETWEEN 1 AND 600000
          AND b.EndedAt>0 AND length(CAST(b.Steps AS BLOB)) BETWEEN 2 AND 1048576
        ORDER BY b.EndedAt,b.BattleId
        """;
    using var reader = query.ExecuteReader();
    while (reader.Read())
    {
        if (!Guid.TryParse(reader.GetString(0), out var id) || id == Guid.Empty) continue;
        var duration = reader.GetInt64(2);
        var end=reader.GetInt64(1);
        bool linked=profiles && !reader.IsDBNull(4);
        if(linked && reader.GetInt64(4)!=end) continue;
        var steps=TrainingLog.ReadStoredBattle(reader.GetString(3),
            linked && !reader.IsDBNull(5) ? reader.GetFieldValue<byte[]>(5) : null,linked);
        if(steps is null) continue;
        identities.CheckRogue(id,end,duration,steps);
        if (TrainingLog.ConvertBattle(id,end,duration,steps,sequences) is {} battle)
        {
            identities.Opportunities?.Observe(id,steps,battle,duration);
            if (!linked && history!=null && steps.LastOrDefault() is
                {Feedback:"kill_pending",Acknowledged:null,Exclusion:null} last)
                history.Pending(battle.Id,end,new(new(last.Health,last.MaxHealth,last.Energy,last.Points,
                    last.Builder,last.Finisher),last.SpellId,last.Tick,duration-last.OffsetMs),false);
            yield return battle;
        }
    }
}

// Compatibility with the original diagnostic probe. Require both bound skill ranks,
// an uninterrupted hunt, same target and explicit confirmation. Death before a
// separate reply is a timing observation only. Never infer a missing maximum HP.
static IEnumerable<Battle> Archive(Stream stream,BaselineAudit? history)
{
    using var input = new StreamReader(stream, leaveOpen: true);
    var bound = false;
    var active = false;
    var target = Guid.Empty;
    var steps = new List<Sample>();
    Sample? pending = null;
    bool gap=false;
    while (input.ReadLine() is { } line)
    {
        if (string.IsNullOrWhiteSpace(line)) continue;
        using var row = JsonDocument.Parse(line);
        var e = row.RootElement;
        var name = e.GetProperty("eventName").GetString();
        if (name?.StartsWith("combat.learning.",StringComparison.Ordinal)==true)
        {
            Console.Error.WriteLine("Use combat-learning.db or a training export for learning sessions to preserve exclusions.");
            throw new InvalidDataException("Not a legacy probe.");
        }
        if (name is not ("skill.startup.catalog_ready" or "hunt.started" or "skill.rogue.decision" or "hunt.kill.confirmed"))
            continue;
        var f = e.GetProperty("fields");
        if (name is "skill.startup.catalog_ready" or "hunt.started")
        {
            if (name == "skill.startup.catalog_ready")
            {
                var ids = f.GetProperty("boundSpellIds").GetString()?.Split(',') ?? [];
                bound = ids.Contains("1757") && ids.Contains("6760");
            }
            active = bound && name == "hunt.started";
            target = Guid.Empty;
            steps.Clear();
            pending = null;
            gap=false;
            continue;
        }
        if (!active) continue;
        var t = e.GetProperty("t").GetDateTimeOffset().ToUnixTimeMilliseconds();
        var id = f.GetProperty("targetId").GetGuid();
        if (id == Guid.Empty || target != id)
        {
            steps.Clear();
            pending = null;
            gap=false;
            target = id;
            if (target == Guid.Empty) continue;
        }
        if (name == "hunt.kill.confirmed")
        {
            // A legacy submission has no acknowledgment and cannot establish a terminal label.
            if (pending!=null && target!=Guid.Empty)
                history?.Pending($"{target:N}/{t}",t,pending with {Ms=t-pending.Ms},true);
            yield return new($"{target:N}/{t}", t, steps.Select(s => s with { Ms = t - s.Ms }).ToArray());
            steps.Clear();
            pending = null;
            gap=false;
            target = Guid.Empty;
            continue;
        }
        var reason = f.GetProperty("reason").GetString();
        if (reason == "submitted")
        {
            gap |= pending is not null;
            pending = null;
            if (!f.TryGetProperty("maxHealth", out var max) || max.ValueKind != JsonValueKind.Number) {gap=true; continue;}
            pending = new(new(f.GetProperty("health").GetInt64(), max.GetInt64(), f.GetProperty("energy").GetInt32(),
                f.GetProperty("points").GetInt32(), 1757, 6760), f.GetProperty("spellId").GetUInt32(),
                f.GetProperty("gameTick").GetUInt32(), t, Gap:gap);
            gap=false;
        }
        else if (pending != null && reason is "confirmed" or "no_effect")
        {
            if (reason == "confirmed" && pending.Spell == f.GetProperty("spellId").GetUInt32() &&
                unchecked((int)(f.GetProperty("gameTick").GetUInt32() - pending.Tick)) > 0)
                steps.Add(pending);
            else gap=true;
            pending = null;
        }
    }
}

internal sealed record Battle(string Id, long End, IReadOnlyList<Sample> Actions);
internal sealed record Sample(RogueObservation State, uint Spell, uint Tick, long Ms, bool Confirmed=true, bool Gap=false,
    CombatStep? TimingStep=null,int OriginalStep=-1,int OriginalOffset=-1);
