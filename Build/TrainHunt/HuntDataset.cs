using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Wow.Core.Hunting;

namespace Wow.Training;

internal static partial class HuntDataset
{
    private static SqliteConnection Open(string path, SqliteOpenMode mode)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = Path.GetFullPath(path), Mode = mode, Pooling = false }.ToString());
        try
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "PRAGMA trusted_schema=OFF";
            cmd.ExecuteNonQuery();
            return db;
        }
        catch { db.Dispose(); throw; }
    }

    internal static IEnumerable<HuntTrainingFrame> Read(string path)
    {
        if (path.EndsWith(".db", StringComparison.OrdinalIgnoreCase))
        {
            using var db = Open(path, SqliteOpenMode.ReadOnly);
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT Data FROM HuntFrames ORDER BY Id";
            using var rows = cmd.ExecuteReader();
            while (rows.Read()) yield return HuntTrainingFrame.Unpack((byte[])rows[0]);
        }
        else if (path.EndsWith(".jsonl.gz", StringComparison.OrdinalIgnoreCase))
        {
            using var zip = new GZipStream(File.OpenRead(path), CompressionMode.Decompress);
            var buffer = new byte[8192];
            bool first = true;
            using var line = new MemoryStream();
            int count;
            while ((count = zip.Read(buffer)) > 0)
            {
                int start = 0;
                while (start < count)
                {
                    int end = Array.IndexOf(buffer, (byte)'\n', start, count - start);
                    int length = (end < 0 ? count : end) - start;
                    if (line.Length + length > HuntTrainingFrame.MaximumBytes + (first ? 4 : 1))
                        throw new InvalidDataException("Oversized hunt frame");
                    line.Write(buffer, start, length);
                    if (end < 0) break;
                    yield return ReadLine(line, first);
                    first = false;
                    line.SetLength(0);
                    start = end + 1;
                }
            }
            if (line.Length > 0) yield return ReadLine(line, first);
        }
        else throw new InvalidDataException("Expected .db or .jsonl.gz");
    }

    private static HuntTrainingFrame ReadLine(MemoryStream line, bool first)
    {
        var bytes = line.GetBuffer().AsSpan(0, (int)line.Length);
        if (bytes.Length > 0 && bytes[^1] == '\r') bytes = bytes[..^1];
        if (first && bytes.StartsWith("\uFEFF"u8)) bytes = bytes[3..];
        return HuntTrainingFrame.Parse(bytes);
    }

    internal static (int Added, int Duplicates) Import(string dataset, string source, string file)
    {
        var batch = Ingest(dataset,source,file,false);
        return (batch.Added,batch.Duplicates);
    }

    internal static Batch Ingest(string dataset, string source, string file, bool preview,bool requireOrigin=false)
    {
        if (string.IsNullOrWhiteSpace(source) || source.Length > 64 || source.Trim()!=source || source.Any(char.IsControl) ||
            Path.GetFullPath(file).Equals(Path.GetFullPath(dataset), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Use a customer alias and a separate dataset file");
        using var db = Open(dataset, preview && !File.Exists(dataset) ? SqliteOpenMode.Memory : SqliteOpenMode.ReadWriteCreate);
        using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS Runs(Run TEXT PRIMARY KEY, Source TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS Samples(Run TEXT NOT NULL, Seq INTEGER NOT NULL, Frame BLOB NOT NULL,
                PRIMARY KEY(Run,Seq)) WITHOUT ROWID;
            """;
        cmd.ExecuteNonQuery();
        using var batch = new BatchWriter(db,tx,source);
        cmd.CommandText = """
            INSERT INTO Samples VALUES($run,$seq,$data) ON CONFLICT(Run,Seq) DO NOTHING
            """;
        var run = cmd.Parameters.Add("$run", SqliteType.Text);
        var seq = cmd.Parameters.Add("$seq", SqliteType.Integer);
        var data = cmd.Parameters.Add("$data", SqliteType.Blob);
        var seen = new HashSet<Guid>();
        int added = 0, duplicates = 0;
        foreach (var sample in Read(file))
        {
            run.Value = sample.Run.ToString("N");
            seq.Value = sample.Seq;
            var bytes = JsonSerializer.SerializeToUtf8Bytes(sample);
            batch.Track(sample,bytes);
            data.Value = bytes;
            if (seen.Add(sample.Run))
            {
                using var check = db.CreateCommand();
                check.Transaction = tx;
                check.CommandText = """
                    INSERT OR IGNORE INTO Runs VALUES($run,$source);
                    SELECT Source FROM Runs WHERE Run=$run
                    """;
                check.Parameters.AddWithValue("$run", run.Value);
                check.Parameters.AddWithValue("$source", source);
                if ((string?)check.ExecuteScalar() != source)
                    throw new InvalidDataException("Run already belongs to another customer");
            }
            if (cmd.ExecuteNonQuery() == 1) { added++; continue; }
            using var match = db.CreateCommand();
            match.Transaction = tx;
            match.CommandText = "SELECT Frame FROM Samples WHERE Run=$run AND Seq=$seq";
            match.Parameters.AddWithValue("$run", run.Value);
            match.Parameters.AddWithValue("$seq", seq.Value);
            if (match.ExecuteScalar() is not byte[] old || !bytes.SequenceEqual(old))
                throw new InvalidDataException($"Conflicting event {run.Value}/{seq.Value}");
            duplicates++;
        }
        if (added + duplicates == 0) throw new InvalidDataException("No V3 observations");
        var report = batch.Finish(added,duplicates);
        if (requireOrigin && report.MissingOrigin!=0)
            throw new InvalidDataException("Missing installation identity");
        if (!preview) tx.Commit();
        return report;
    }

    internal static IEnumerable<string> Retreats(string dataset)
    {
        using var db = Open(dataset, SqliteOpenMode.ReadOnly);
        using var cmd = db.CreateCommand();
        // Id persists even if the recorder rotates its run when the token limit is hit.
        cmd.CommandText = """
            WITH flight AS (
                SELECT Source, json_extract(CAST(Frame AS TEXT),'$.Retreat') AS event
                FROM Samples JOIN Runs USING(Run)
                WHERE json_type(CAST(Frame AS TEXT),'$.Retreat')='object'
            ), episodes AS (
                SELECT Source, json_extract(event,'$.Id') AS id,
                    coalesce(max(json_extract(event,'$.PressureTrigger')),'none') AS triggerModel,
                    CASE WHEN count(DISTINCT nullif(json_extract(event,'$.Result'),'running'))=1
                         THEN max(nullif(json_extract(event,'$.Result'),'running')) ELSE 'unknown' END AS outcome,
                    max(json_type(event,'$.Clearance')='object') AS verified,
                    max(json_extract(event,'$.Potion.Sent')) AS sent,
                    max(json_extract(event,'$.Potion.Rise')) AS rise,
                    max(json_extract(event,'$.Pursuit.OnPet')) AS pet,
                    max(json_extract(event,'$.Pursuit.Redirected')) AS redirected,
                    max(json_extract(event,'$.Pursuit.CutOff')) AS cutoff,
                    max(json_extract(event,'$.Pursuit.DamageStops')) AS damage,
                    max(json_extract(event,'$.Pursuit.RiskStops')) AS risk,
                    max(json_extract(event,'$.FirstMotionMs')) AS firstMotion,
                    max(json_extract(event,'$.MaxPauseMs')) AS longestPause,
                    max(json_extract(event,'$.Decision.Battles')) AS support,
                    max(json_extract(event,'$.Decision.Survival')-json_extract(event,'$.Decision.Escape')) AS margin,
                    max(json_array_length(event,'$.Turns')) AS turns,
                    max(json_extract(event,'$.DurationMs')) AS duration,
                    max(json_extract(event,'$.Distinct')-json_extract(event,'$.Initial')) AS adds,
                    max(json_extract(event,'$.StartHealth')-json_extract(event,'$.MinimumHealth')) AS loss
                FROM flight GROUP BY Source,id
            )
            SELECT Source,outcome,count(*),sum(adds>0),round(avg(duration)),round(avg(loss),2),triggerModel,sum(case when outcome='safe' and verified then 1 else 0 end),
                count(pet),total(pet>0),total(redirected>0),total(cutoff>0),total(damage>0),total(risk>0),count(sent),total(sent),count(rise),
                count(margin),total(support>=20),total(margin<=0),count(firstMotion),round(avg(firstMotion)),max(longestPause),total(turns),total(turns>0)
            FROM episodes GROUP BY Source,outcome,triggerModel ORDER BY Source,outcome,triggerModel
            """;
        using var rows = cmd.ExecuteReader();
        while (rows.Read())
            yield return FormattableString.Invariant($"{rows[0]} result={rows[1]} episodes={rows[2]} withAdds={rows[3]} meanMs={rows[4]} meanDropPoints={rows[5]} pressureTrigger={rows[6]} confirmedSafe={rows[7]} tracked={rows[8]} withPet={rows[9]} redirected={rows[10]} cutOff={rows[11]} damageStops={rows[12]} riskStops={rows[13]} potionAttempts={rows[14]} potionSent={rows[15]} hpRose={rows[16]} estimates={rows[17]} learned={rows[18]} shortReserve={rows[19]} moved={rows[20]} meanStartMs={rows[21]} maxPauseMs={rows[22]} turns={rows[23]} redirectedFlights={rows[24]}");
    }

    internal static IEnumerable<string> Summary(string dataset)
    {
        using var db = Open(dataset, SqliteOpenMode.ReadOnly);
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT Source,count(DISTINCT Run),count(*),
                count(json_extract(CAST(Frame AS TEXT),'$.Health')),
                count(json_extract(CAST(Frame AS TEXT),'$.Visible')),
                sum(json_extract(CAST(Frame AS TEXT),'$.Escaping')),
                count(json_extract(CAST(Frame AS TEXT),'$.ShadowLoss'))
            FROM Samples JOIN Runs USING(Run) GROUP BY Source ORDER BY Source
            """;
        using var rows = cmd.ExecuteReader();
        while (rows.Read())
            yield return $"{rows[0]} runs={rows[1]} frames={rows[2]} health={rows[3]} surveys={rows[4]} dangerExitFrames={rows[5]} shadow={rows[6]}";
    }

    private static bool ContinuousWindow(HuntTrainingFrame p,HuntTrainingFrame f) =>
        f.Run==p.Run && f.Map==p.Map && f.ClassId==p.ClassId && f.Mode==p.Mode &&
        f.Policy==p.Policy && f.Rules==p.Rules && f.Origin==p.Origin &&
        f.Seq==p.Seq+1 && f.Publication>p.Publication && f.At>=p.At && f.At-p.At<=6000;

    // Predict an observed drop of 10 percentage points or death over the next ~5 seconds.
    // Adjacent windows overlap. All windows from the same customer stay on one side of the split.
    private static IEnumerable<(string Customer, HuntTrainingFrame Frame, bool? Loss)> Windows(string dataset,bool ordered=false)
    {
        using var db = Open(dataset, SqliteOpenMode.ReadOnly);
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT Source,Frame FROM Samples JOIN Runs USING(Run) ORDER BY Samples.Run,Seq";
        using var reader = cmd.ExecuteReader();
        var pending = new Queue<HuntTrainingFrame>();
        HuntTrainingFrame? previous = null;
        var owner = "";
        while (reader.Read())
        {
            var f = HuntTrainingFrame.Parse((byte[])reader[1]);
            if (previous is { } p && !ContinuousWindow(p,f))
            {
                while (pending.TryDequeue(out var incomplete)) yield return (owner, incomplete, null);
            }
            previous = f;
            owner = reader.GetString(0);
            var died = f.Life != "Alive";
            while (pending.TryPeek(out var start))
            {
                var elapsed = f.At - start.At;
                // Keep missing-health skill frames behind earlier pending steps in combo reports.
                if (ordered && start.Hp==null)
                {
                    yield return (owner,pending.Dequeue(),null);
                    continue;
                }
                if (elapsed < 4000 && !died) break;
                pending.Dequeue();
                if (elapsed > 6000 || !died && (f.Hp is null || start.MaxHealth != f.MaxHealth ||
                    f.ShadowModel != start.ShadowModel))
                {
                    yield return (owner, start, null);
                    continue;
                }
                // Compare integer units, avoiding cancellation at exactly ten percentage points.
                var loss = died || 10m * (start.Health!.Value - f.Health!.Value) >= start.MaxHealth!.Value;
                yield return (owner, start, loss);
            }
            if (!died && (f.Hp != null || ordered && pending.Count!=0)) pending.Enqueue(f);
            else yield return (owner, f, null);
        }
        while (pending.TryDequeue(out var tail)) yield return (owner, tail, null);
    }

    private static IEnumerable<(string Customer, HuntTrainingFrame Frame, bool? Loss)> FlightOutcomes(string dataset,bool legs=false,Action<string,HuntTrainingFrame,RetreatPlan?,string?>? report=null)
    {
        using var db = Open(dataset, SqliteOpenMode.ReadOnly);
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT Source,Frame FROM Samples JOIN Runs USING(Run)
            WHERE json_type(CAST(Frame AS TEXT),'$.Retreat')='object'
            ORDER BY json_extract(CAST(Frame AS TEXT),'$.Retreat.Id'),json_extract(CAST(Frame AS TEXT),'$.At'),Run,Seq
            """;
        using var rows = cmd.ExecuteReader();
        HuntTrainingFrame? first = null;
        string owner = "";
        string? result = null;
        HuntTrainingFrame? segment=null;
        FlightTurn[]? turns=null;
        RetreatEstimate? final=null;
        RetreatPlan? firstPlan=null;
        static bool? Failure(string? outcome) => outcome switch
        {
            "safe" => false, "died" or "stuck" or "timeout" => true, _ => null
        };
        while (rows.Read())
        {
            var f = HuntTrainingFrame.Parse((byte[])rows[1]);
            var current = f.Retreat!;
            if (first?.Retreat?.Id != current.Id)
            {
                if (first!=null) report?.Invoke(owner,first,firstPlan,result);
                if (legs && segment!=null) yield return (owner,segment,segment.Retreat!.Leg!.Failure);
                if (!legs && first!=null) yield return (owner,first with {FinalRetreatCost=final,FinalTurns=turns},Failure(result));
                first = f;
                segment=null;
                final=null;
                firstPlan=null;
                turns=null;
                owner = rows.GetString(0);
                result = null;
            }
            if (turns!=null && (current.Turns==null || !turns.SequenceEqual(current.Turns.Take(turns.Length))) ||
                result!=null && current.Turns?.Length!=turns?.Length)
                throw new InvalidDataException("Retreat turn history changed");
            turns=current.Turns;
            if (firstPlan!=null && firstPlan!=current.FirstPlan)
                throw new InvalidDataException("First retreat plan changed during the same flight");
            firstPlan??=current.FirstPlan;
            var start = first.Retreat!;
            if (owner != rows.GetString(0) || first.Mode!=f.Mode || first.Policy!=f.Policy ||
                first.Origin!=f.Origin || first.ClassId!=f.ClassId || first.Rules!=f.Rules || start.Initial != current.Initial ||
                start.StartHealth != current.StartHealth || start.Model != current.Model || start.RouteTrialId!=current.RouteTrialId ||
                start.TimePet!=current.TimePet || start.SafeTime!=current.SafeTime || start.TimeTrigger!=current.TimeTrigger || start.Estimate!=current.Estimate || start.PredictedFailure != current.PredictedFailure || start.PressureTrigger != current.PressureTrigger)
                throw new InvalidDataException("Inconsistent retreat identity, starting conditions or prediction");
            if (start.Trail!=null && start.Trail!=current.Trail ||
                current.Trail!=null && (first.Map!=f.Map || result!=null && start.Trail==null))
                throw new InvalidDataException("Retreat trail changed during the same flight");
            if (start.Trail==null && current.Trail!=null) first=f;
            if (legs && current.Leg is { } leg)
            {
                if (first.Map!=f.Map) throw new InvalidDataException("Retreat map changed");
                if (segment?.Retreat?.Leg is { } previous)
                {
                    if (previous.Choice.Number>leg.Choice.Number)
                        throw new InvalidDataException("Retreat segment order");
                    if (previous.Choice.Number<leg.Choice.Number)
                        yield return (owner,segment,previous.Failure);
                    else if (previous.Choice!=leg.Choice || previous.Result!="moving" && previous!=leg)
                        throw new InvalidDataException("Conflicting retreat segment");
                }
                segment=f;
            }
            if (current.Result == "running") continue;
            if (result != null && result != current.Result)
                throw new InvalidDataException("Conflicting retreat outcomes");
            if (Failure(current.Result).HasValue)
            {
                var actual=new RetreatEstimate(current.StartHealth-current.MinimumHealth,current.DurationMs/1000d);
                if(final!=null && actual!=final) throw new InvalidDataException("Conflicting final retreat cost");
                final=actual;
            }
            result = current.Result;
        }
        if (first!=null) report?.Invoke(owner,first,firstPlan,result);
        if (legs && segment!=null) yield return (owner,segment,segment.Retreat!.Leg!.Failure);
        if (!legs && first!=null) yield return (owner,first with {FinalRetreatCost=final,FinalTurns=turns},Failure(result));
    }

    internal sealed record RetreatRoute(FieldKey Field,Guid Run,int Seq,Guid Retreat,double StartHealth,
        RetreatPlan? Plan,string? Result,Guid? RouteTrialId)
    {
        public string Availability=>Plan?.Availability??"unobserved";
    }

    internal static IEnumerable<RetreatRoute> RetreatRoutes(string dataset)
    {
        RetreatRoute? pending=null;
        void Capture(string source,HuntTrainingFrame frame,RetreatPlan? plan,string? result)
        {
            pending=new(FieldIdentity(source,frame),frame.Run,frame.Seq,frame.Retreat!.Id,
                frame.Retreat.StartHealth,plan,result,frame.Retreat.RouteTrialId);
        }
        foreach(var _ in FlightOutcomes(dataset,report:Capture)) yield return pending!;
    }

    internal static IEnumerable<(string Customer,string Result,bool Switched,int Count)> Legs(string dataset) =>
        FlightOutcomes(dataset,true).Select(x=>(x.Customer,x.Frame.Retreat!.Leg!.Result,x.Frame.Retreat.Leg.Choice.Switched))
            .GroupBy(x=>x).Select(g=>(g.Key.Customer,g.Key.Result,g.Key.Switched,g.Count()));

    private static IEnumerable<(string Customer, HuntTrainingFrame Frame, bool? Loss)> TargetOutcomes(string dataset,bool legacyTrials=false)
    {
        using var db = Open(dataset, SqliteOpenMode.ReadOnly);
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT Source,Frame FROM Samples JOIN Runs USING(Run) ORDER BY Samples.Run,Seq";
        using var rows = cmd.ExecuteReader();
        HuntTrainingFrame? start = null, previous = null;
        string owner = "";
        while (rows.Read())
        {
            var f = HuntTrainingFrame.Parse((byte[])rows[1]);
            if (start != null && (f.Choice != null || previous == null || previous.Run != f.Run ||
                previous.Map != f.Map || previous.ClassId != f.ClassId || previous.Seq+1 != f.Seq ||
                previous.Mode!=f.Mode || previous.Policy!=f.Policy || previous.Rules!=f.Rules || previous.Origin!=f.Origin ||
                f.Publication <= previous.Publication || f.At < previous.At || f.At-previous.At > 6000))
            {
                yield return (owner,start,null);
                start = null;
            }
            previous = f;
            if (f.Choice != null)
            {
                owner = rows.GetString(0);
                start = f;
            }
            if (start?.Choice is not { } pick) continue;
            if (!legacyTrials && f.RouteIntervention)
            {
                yield return (owner,start,null);
                start=null;
                continue;
            }
            var elapsed = f.At-pick.Started;
            bool? loss = null;
            if (elapsed is >= 0 and <= 30000 && (!ReferenceEquals(start,f) || elapsed <= 6000))
            {
                var killed = f.ConfirmedKills == pick.Kills+1 && f.LastKill == pick.Token;
                var same = (f.Engaged == 0 || f.Engaged == pick.Token) &&
                    (f.Nominated == 0 || f.Nominated == pick.Token);
                if (f.Life != "Alive") loss = true;
                else if (f.MaxHealth == pick.Maximum && f.Health.HasValue && (same || killed))
                {
                    if (5m*(pick.Health-f.Health.Value) >= pick.Maximum) loss = true;
                    else if (killed) loss = false;
                    else if (f.ConfirmedKills == pick.Kills && (f.Nominated == pick.Token || f.Engaged == pick.Token ||
                        f.Target == pick.Token)) continue;
                }
            }
            yield return (owner,start,loss);
            start = null;
        }
        if (start != null) yield return (owner,start,null);
    }

    internal static IEnumerable<string> TargetSummary(string dataset)
    {
        var totals = new Dictionary<(string Source,byte ClassId,string Version),(int N,int Known,int Bad,int Multi,int Recommended,int Applied)>();
        foreach (var (owner,frame,loss) in TargetOutcomes(dataset))
        {
            var pick = frame.Choice!;
            var key = (owner,frame.ClassId,pick.Model ?? "none");
            var row = totals.GetValueOrDefault(key);
            row.N++;
            if (loss.HasValue) row.Known++;
            if (loss == true) row.Bad++;
            if (pick.Options.Length > 1) row.Multi++;
            if (pick.Suggested != 0) row.Recommended++;
            if (pick.Selected != 0 && pick.Selected==pick.Suggested) row.Applied++;
            totals[key] = row;
        }
        foreach (var (key,r) in totals.OrderBy(e => e.Key))
            yield return $"{key.Source} class={key.ClassId} model={key.Version} choices={r.N} labelled={r.Known} highLoss={r.Bad} unknown={r.N-r.Known} multiple={r.Multi} suggested={r.Recommended} applied={r.Applied}";
    }

    // Use disjoint intervals. The composition at the start predicts the following 4-6 seconds,
    // including subsequent adds. A missing observation cannot establish a safe outcome.
    private static IEnumerable<(string Customer, HuntTrainingFrame Frame, bool? Loss)> PressureWindows(string dataset,
        bool legacyTrials=false,Action? censored=null)
    {
        using var db = Open(dataset,SqliteOpenMode.ReadOnly);
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT Source,Frame FROM Samples JOIN Runs USING(Run) ORDER BY Samples.Run,Seq";
        using var rows = cmd.ExecuteReader();
        HuntTrainingFrame? start = null, prior = null;
        string owner = "";
        bool severe = false;
        while (rows.Read())
        {
            var f = HuntTrainingFrame.Parse((byte[])rows[1]);
            bool intervention=!legacyTrials && f.RouteIntervention;
            if (start != null && prior != null)
            {
                var elapsed = f.At-start.At;
                var died = f.Life != "Alive";
                var missing = start.Run != f.Run || start.Map != f.Map || start.ClassId != f.ClassId ||
                    start.Policy!=f.Policy || start.Mode!=f.Mode || start.Rules!=f.Rules || start.Origin!=f.Origin ||
                    f.Retreat?.PressureTrigger != null || intervention ||
                    prior.Seq+1 != f.Seq || f.Publication <= prior.Publication ||
                    f.At < prior.At || f.At-prior.At > 3500 || elapsed > 6000 ||
                    !died && (f.MaxHealth != start.MaxHealth || f.Health == null);
                if (!missing && (died || 100m*(start.Health!.Value-f.Health!.Value) >= 15m*start.MaxHealth!.Value))
                    severe = true;
                if (missing || died || elapsed >= 4000)
                {
                    if (intervention && start.Run==f.Run) censored?.Invoke();
                    yield return (owner,start,missing ? null : severe);
                    start = null;
                }
            }
            prior = f;
            if (start == null && f.Pressure != null && !f.Escaping && f.Retreat?.Result != "running")
            {
                owner = rows.GetString(0);
                if (intervention)
                {
                    censored?.Invoke();
                    yield return (owner,f,null);
                    continue;
                }
                start = f;
                severe = false;
            }
        }
        if (start != null) yield return (owner,start,null);
    }

    internal sealed record PaceReplay(FieldKey Field,string Retreat,string Pressure,string Decision,
        int Windows,int Severe,int Unknown,double? MeanSurvivalSeconds,double? MeanEscapeSeconds);

    internal static IEnumerable<PaceReplay> ReplayPace(string dataset,HuntLossModel retreat,HuntLossModel pressure)
    {
        if (retreat.Model!=HuntLossModel.Retreats || retreat.SafeTimes==null ||
            pressure.Model is not (HuntLossModel.PressureModel or HuntLossModel.SupportModel))
            throw new InvalidDataException("Expected successful escape times and a pressure predictor");
        var totals=new Dictionary<(FieldKey Key,string Decision),(int Cases,int Severe,int Unknown,double Life,double Escape)>();
        foreach(var (source,f,loss) in PressureWindows(dataset))
        {
            if(f.Hp is not (>0 and <=100) || f.Combat!=true || f.Pressure is not
                {HealthLossPerSecond:>=4,SurveyMs:<=1000,OnPlayer:>0} p || p.OnPlayer<2 && p.Elites==0) continue;
            var hp=f.Hp.Value;
            var bucket=pressure.Buckets.GetValueOrDefault(Key(f,pressure.Model));
            var current=p with {Model=pressure.Revision,Support=bucket?.Samples??0,Risk=bucket?.Probability};
            var pace=retreat.SafeTime(f.ClassId,hp,p.OnPlayer+p.OnPet);
            var reason=current.Support<20?"unknownPressure":current.Risk>=.7?"pressure":
                current.Risk<.5?"belowThreshold":pace==null?"unknownTime":pace.Urgent(hp,current)?"urgent":"reserve";
            var key=(FieldIdentity(source,f),reason);
            var row=totals.GetValueOrDefault(key);
            totals[key]=(row.Cases+1,row.Severe+(loss==true?1:0),row.Unknown+(loss==null?1:0),
                row.Life+hp/p.HealthLossPerSecond.Value,row.Escape+(pace?.Seconds??0));
        }
        foreach(var (key,row) in totals)
            yield return new(key.Key,retreat.Revision!,pressure.Revision!,key.Decision,row.Cases,row.Severe,
                row.Unknown,row.Life/row.Cases,key.Decision is "urgent" or "reserve"?row.Escape/row.Cases:null);
    }

    internal sealed record PaceOutcome(Guid Id,string Result,double SurvivalSeconds,double PredictedSeconds,
        double? ActualSeconds,double? DropPoints,bool Confirmed,Guid? RouteTrialId)
    {
        public double MarginSeconds=>SurvivalSeconds-PredictedSeconds;
        public double? ErrorSeconds=>Result=="safe"?ActualSeconds-PredictedSeconds:null;
    }

    internal sealed record PaceGroup(FieldKey Field,bool Independent,bool TestedClass,List<PaceOutcome> Outcomes)
    {
        public int Started=>Outcomes.Count;
        public int Safe=>Outcomes.Count(x=>x.Result=="safe");
        public int ConfirmedSafe=>Outcomes.Count(x=>x.Confirmed);
        public int Deaths=>Outcomes.Count(x=>x.Result=="died");
        public int Stuck=>Outcomes.Count(x=>x.Result=="stuck");
        public int Timeout=>Outcomes.Count(x=>x.Result=="timeout");
        public int Unknown=>Outcomes.Count(x=>x.ActualSeconds==null);
        public int LateSafe=>Outcomes.Count(x=>x.Result=="safe" && x.ActualSeconds>x.SurvivalSeconds);
        public double? MeanSafeErrorSeconds=>Outcomes.Average(x=>x.ErrorSeconds);
        public double? MeanSafeAbsoluteErrorSeconds=>Outcomes.Average(x=>x.ErrorSeconds is {} error?Math.Abs(error):(double?)null);
        public bool NeedsReview=>!Independent || !TestedClass || Started<20 || ConfirmedSafe!=Started || LateSafe>0 ||
            MeanSafeErrorSeconds>1 || Outcomes.Any(x=>x.RouteTrialId!=null);
    }

    internal sealed record PaceReport(string Client,string ArchiveSha256,string Retreat,string Pressure,
        bool CompleteHistory,int MissingOrigin,int OtherClient,int BeforeRelease,int OtherRevision,PaceGroup[] Groups)
    {
        public int IndependentCustomers=>Groups.Where(g=>g.Independent && g.TestedClass && g.Unknown==0)
            .Select(g=>g.Field.Source).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        public bool NeedsReview=>MissingOrigin>0 || IndependentCustomers<2 || Groups.Any(g=>g.NeedsReview);
    }

    internal static PaceReport PaceEvidence(string receipt,string trainingRoot,string after)
    {
        var (release,models)=VerifyRelease(receipt,trainingRoot);
        if (!models.TryGetValue("Retreat",out var retreat) || retreat.Model.SafeTimes==null ||
            !models.TryGetValue("Pressure",out var pressure))
            throw new InvalidDataException("Expected released retreat timing and pressure models");
        var (complete,reused)=ReviewSources(retreat,after);
        if (retreat.Trial.Round!=pressure.Trial.Round)
        {
            var history=ReviewSources(pressure,after);
            complete &= history.Complete;
            reused.UnionWith(history.Reused);
        }
        bool Tested(VerifiedTrial entry,byte id)=>entry.Trial.TrainingClasses.Contains(id) && entry.Trial.TestedClasses.Contains(id);
        var groups=new Dictionary<FieldKey,PaceGroup>();
        int missing=0,other=0,before=0,revision=0;
        string? result=null;
        foreach(var (source,f,loss) in FlightOutcomes(after,report:(_,_,_,end)=>result=end))
        {
            var flight=f.Retreat!;
            if (flight.TimeTrigger is not {} trigger) continue;
            if (f.Origin==null) {missing++;continue;}
            if (f.Origin.Client!=release.Client) {other++;continue;}
            if (f.At-flight.DurationMs<release.CreatedUtc.ToUnixTimeMilliseconds()) {before++;continue;}
            if (flight.Model!=retreat.Trial.Version || trigger.Model!=pressure.Trial.Version) {revision++;continue;}
            VerifyTimeTrigger(flight,f.ClassId,pressure.Model);
            var pace=retreat.Model.SafeTime(f.ClassId,flight.StartHealth,flight.Initial);
            if (pace==null || pace!=flight.SafeTime || flight.Estimate!=retreat.Model.EstimateRetreat(flight.StartHealth,flight.Initial) ||
                flight.PredictedFailure!=retreat.Model.RetreatRisk(flight.StartHealth,flight.Initial))
                throw new InvalidDataException("Retreat timing estimate mismatch");
            var field=FieldIdentity(source,f);
            if (!groups.TryGetValue(field,out var group))
                groups.Add(field,group=new(field,complete && !reused.Contains(source),
                    Tested(retreat,f.ClassId) && Tested(pressure,f.ClassId),[]));
            group.Outcomes.Add(new(flight.Id,loss.HasValue?result!:"unknown",flight.StartHealth/trigger.HealthLossPerSecond!.Value,
                pace.Seconds,f.FinalRetreatCost?.Seconds,f.FinalRetreatCost?.DropPoints,loss==false && f.Policy?.ConfirmRetreat==true,flight.RouteTrialId));
        }
        return new(release.Client,release.ArchiveSha256,retreat.Trial.Version,pressure.Trial.Version,
            complete,missing,other,before,revision,groups.Values.ToArray());
    }

    internal sealed class SurveyCoverage(string source,byte role,uint map,string phase,string client)
    {
        public string Source=>source;
        public byte ClassId=>role;
        public uint Map=>map;
        public string Phase=>phase;
        public string Client=>client;
        public int Frames {get;private set;}
        public int Pressure {get;private set;}
        public int Rates {get;private set;}
        public int Choices {get;private set;}
        public int Searches { get; private set; }
        public int PartialWithCandidates { get; private set; }
        public int CompleteWithCandidates { get; private set; }
        public int PartialWithMultipleCandidates { get; private set; }
        public int CompleteWithMultipleCandidates { get; private set; }
        public Dictionary<string, int> MultipleCandidateSelections { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, int> PartialSearchIssues { get; } = new(StringComparer.Ordinal);
        public int CompleteWithChoice { get; private set; }
        public int CompleteWithoutCandidates { get; private set; }
        public int PartialWithoutCandidates { get; private set; }
        public int CompleteWithMultipleOptions { get; private set; }
        public int CompleteThreats {get;private set;}
        public int SequenceGaps { get; private set; }
        public long MissingSequenceNumbers { get; private set; }
        internal void RecordGap(long missing)
        {
            SequenceGaps++;
            MissingSequenceNumbers += missing;
        }
        public int EligibleRiskFrames { get; private set; }
        public int MissingRiskPredictions { get; private set; }
        public Dictionary<string, RiskCoverage> RiskPredictions { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, PhaseExposure> Exposure { get; } = new();

        internal void RecordInterval(HuntTrainingFrame start, HuntTrainingFrame end)
        {
            if (start.Life != "Alive" || !ContinuousWindow(start, end) || end.At == start.At)
                return;

            var exposure = start.SurveyVersion.HasValue && start.SurveyAgeMs <= 750 &&
                KnownThreats(start) && start.Visible == start.Units!.Length
                ? start.Threats > 0 ? "threat" : "clear"
                : "unknown";
            if (!Exposure.TryGetValue(exposure, out var totals))
                Exposure.Add(exposure, totals = new());
            totals.Record(start, end);
        }

        public Dictionary<string, RiskCoverage> OutOfCombatEnvironment { get; } = new();
        public Dictionary<string, RiskCoverage> PartialEvidence { get; } = new();

        private void RecordEnvironment(HuntTrainingFrame frame, bool? loss)
        {
            if (frame.Life != "Alive" || frame.Combat != false || frame.Escaping ||
                frame.Hp == null || frame.SurveyAgeMs is not (>= 0 and <= 750))
                return;

            var coverage = KnownThreats(frame) && frame.Visible == frame.Units!.Length ? "complete" : "partial";
            var units = frame.Units!;
            var danger = (frame.ConfirmedThreats ?? frame.Threats) > 0 ? "attacker" : HuntLossModel.Exposure(frame);
            if (danger == "partial" && units.Any(u => u.Carried)) danger = "carried";
            if (danger == "partial" && units.Any(u => u.InheritedTarget || u.InheritedFaction)) danger = "inherited";
            RecordOutcome(OutOfCombatEnvironment, coverage + "/" + danger, loss);
            if (frame.SurveyComplete != true)
            {
                var evidence = frame.ConfirmedThreats == null ? "untracked"
                    : frame.ConfirmedThreats < frame.Threats ? "inherited-threat"
                    : units.Any(u => u.Carried || u.InheritedTarget || u.InheritedFaction) ? "inherited-fields"
                    : frame.Visible > units.Length ? "truncated" : "observed";
                RecordOutcome(PartialEvidence, evidence, loss);
            }
        }

        private static void RecordOutcome(Dictionary<string, RiskCoverage> groups, string key, bool? loss)
        {
            if (!groups.TryGetValue(key, out var outcomes))
                groups.Add(key, outcomes = new());
            outcomes.Add(loss);
        }

        public int DistinctSurveys { get; private set; }
        public int DistinctComplete { get; private set; }
        public int DistinctCompleteThreats { get; private set; }
        public int UnversionedFrames { get; private set; }
        private readonly HashSet<(Guid Run, long Version)> _seen = [];
        private readonly HashSet<(Guid Run, long Version)> _threats = [];
        public Dictionary<string,int> Surveys {get;}=new();
        internal void Add(HuntTrainingFrame frame, bool? loss = null)
        {
            Frames++;
            if (frame.Life == "Alive" && frame.Hp.HasValue)
            {
                EligibleRiskFrames++;
                if (frame.ShadowModel is not { } revision) MissingRiskPredictions++;
                else
                {
                    if (!RiskPredictions.TryGetValue(revision, out var coverage))
                        RiskPredictions.Add(revision, coverage = new());
                    coverage.Add(loss);
                }
            }
            if (frame.Pressure!=null) Pressure++;
            if (frame.Pressure?.IntervalMs!=null) Rates++;
            if (frame.Choice!=null) Choices++;
            if (frame.Search is { } search)
            {
                Searches++;
                if (!search.Complete)
                {
                    var searchReason = search.SurveyIssue ?? "unknown";
                    PartialSearchIssues[searchReason] = PartialSearchIssues.GetValueOrDefault(searchReason) + 1;
                    if (search.Eligible > 1) PartialWithMultipleCandidates++;
                    if (search.Eligible > 0) PartialWithCandidates++;
                    else PartialWithoutCandidates++;
                }
                else if (search.Eligible == 0) CompleteWithoutCandidates++;
                else
                {
                    CompleteWithCandidates++;
                    if (search.Eligible > 1)
                    {
                        CompleteWithMultipleCandidates++;
                        var selection = search.Selection ?? "unknown";
                        MultipleCandidateSelections[selection] = MultipleCandidateSelections.GetValueOrDefault(selection) + 1;
                    }
                    if (frame.Choice != null) CompleteWithChoice++;
                    if (frame.Choice?.Options.Length > 1) CompleteWithMultipleOptions++;
                }
            }
            if (frame.SurveyComplete==true && frame.Threats>0) CompleteThreats++;
            var reason=frame.SurveyIssue ?? (frame.Units==null?"missingUnknown":
                frame.SurveyComplete==true?"complete":"incompleteUnknown");
            Surveys[reason]=Surveys.GetValueOrDefault(reason)+1;
            if (frame.Units == null) return;
            if (frame.SurveyVersion is not long version)
            {
                UnversionedFrames++;
                return;
            }
            var key = (frame.Run, version);
            if (_seen.Add(key))
            {
                DistinctSurveys++;
                RecordEnvironment(frame, loss);
                if (frame.SurveyComplete == true) DistinctComplete++;
            }
            if (frame.SurveyComplete == true && frame.Threats > 0 && _threats.Add(key))
                DistinctCompleteThreats++;
        }
    }

    internal sealed class PhaseExposure
    {
        public int Intervals { get; private set; }
        public long DurationMs { get; private set; }
        public int CombatStarts { get; private set; }
        public int EscapeStarts { get; private set; }
        public int HealthObserved { get; private set; }
        public int HealthDrops { get; private set; }
        public int Deaths { get; private set; }
        public Dictionary<string, int> PhaseChanges { get; } = new();

        internal void Record(HuntTrainingFrame start, HuntTrainingFrame end)
        {
            Intervals++;
            DurationMs += end.At - start.At;
            if (start.Combat == false && end.Combat == true) CombatStarts++;
            if (!start.Escaping && end.Escaping) EscapeStarts++;
            if (end.Life is "Dead" or "Ghost") Deaths++;
            if (start.Hp.HasValue && end.Hp.HasValue)
            {
                HealthObserved++;
                if (end.Hp < start.Hp) HealthDrops++;
            }
            if (start.Phase != end.Phase)
                PhaseChanges[end.Phase] = PhaseChanges.GetValueOrDefault(end.Phase) + 1;
        }
    }

    internal sealed class RiskCoverage
    {
        public int Labelled { get; private set; }
        public int Losses { get; private set; }
        public int Unknown { get; private set; }

        internal void Add(bool? loss)
        {
            if (!loss.HasValue) Unknown++;
            else
            {
                Labelled++;
                if (loss.Value) Losses++;
            }
        }
    }

    internal static IEnumerable<SurveyCoverage> SurveyReport(string dataset)
    {
        var groups=new Dictionary<(string,byte,uint,string,string),SurveyCoverage>();
        HuntTrainingFrame? previous = null;
        SurveyCoverage? previousGroup = null;
        foreach (var (source,f,loss) in Windows(dataset, ordered:true))
        {
            var client=f.Origin?.Client??"unknown";
            var key=(source,f.ClassId,f.Map,f.Phase,client);
            if (!groups.TryGetValue(key,out var group))
                groups.Add(key,group=new(source,f.ClassId,f.Map,f.Phase,client));
            if (previous?.Run == f.Run && (long)f.Seq - previous.Seq > 1)
                group.RecordGap((long)f.Seq - previous.Seq - 1);
            if (previous != null) previousGroup!.RecordInterval(previous, f);
            previous = f;
            previousGroup = group;
            group.Add(f, loss);
        }
        return groups.Values;
    }

    internal static IEnumerable<string> PressureSummary(string dataset)
    {
        var totals = new SortedDictionary<string,(int Count,int Known,int Severe,int Rates,int Supported,int Censored)>();
        bool routeTrial=false;
        foreach (var (owner,f,loss) in PressureWindows(dataset,censored:()=>routeTrial=true))
        {
            var p = f.Pressure!;
            var key = $"{owner} class={f.ClassId} pet={f.Pet} onPlayer={p.OnPlayer} onPet={p.OnPet} elites={p.Elites} high={p.HighLevel} model={p.Model ?? "none"} resources={(p.Resources == null ? "legacy" : HuntLossModel.SupportKey(p.Resources))}";
            var row = totals.GetValueOrDefault(key);
            row.Count++;
            if (routeTrial) row.Censored++;
            routeTrial=false;
            if (loss.HasValue) row.Known++;
            if (loss == true) row.Severe++;
            if (p.IntervalMs != null) row.Rates++;
            if (p.Support >= 20) row.Supported++;
            totals[key] = row;
        }
        foreach (var (key,r) in totals)
            yield return $"{key} windows={r.Count} labelled={r.Known} highLoss={r.Severe} unknown={r.Count-r.Known} rates={r.Rates} supported={r.Supported} routeTrialUnknown={r.Censored}";
    }

    private static IEnumerable<(string Customer, HuntTrainingFrame Frame, bool? Loss)> Outcomes(string dataset, string model,
        bool legacyTrials=false, bool includeSwitchTrials=false)
    {
        foreach (var sample in RawOutcomes(dataset, model, legacyTrials))
            if (includeSwitchTrials || sample.Frame.Policy?.ApplySwitchRisk != true)
                yield return sample;
    }

    private static IEnumerable<(string Customer, HuntTrainingFrame Frame, bool? Loss)> RawOutcomes(
        string dataset, string model, bool legacyTrials)
    {
        if (model==PatrolDecision.RouteLossFamily)
        {
            foreach (var comparison in PreviewComparisons(dataset))
                if (comparison.Decision.Trial==null && comparison.Decision.EscapePreview is {Complete:true,ClearSeparation:>0})
                    yield return (comparison.Field.Source,comparison.Start,comparison.LostClearRoute);
            yield break;
        }
        if (model==ClearanceChoice.Family)
        {
            foreach (var cycle in DecisionCycles(dataset,legacyTrials:legacyTrials))
                if (cycle.Start.Choice?.Clearance!=null) yield return (cycle.Source,cycle.Start,cycle.Loss);
            yield break;
        }
        if (model==PatrolInput.Family)
        {
            foreach (var pass in Patrols(dataset)) yield return (pass.Field.Source,pass.Start,pass.Joined);
            yield break;
        }
        if (model is AreaForecast.Family or AreaForecast.Payoff)
        {
            foreach (var visit in Areas(dataset))
                if (visit.Start.Search!.Complete && visit.To.Map==visit.From.Map)
                    yield return (visit.Field.Source,visit.Start,model==AreaForecast.Payoff?visit.NoTimelyKill:visit.Unproductive);
            yield break;
        }
        if (model==CycleForecast.Family)
        {
            foreach (var cycle in DecisionCycles(dataset,legacyTrials:legacyTrials)) yield return (cycle.Source,cycle.Start,cycle.Loss);
            yield break;
        }
        if (model==PackForecast.Family)
        {
            foreach (var sample in PackWindows(dataset,legacyTrials:legacyTrials))
                yield return (sample.Customer,sample.Start,sample.Failure);
            yield break;
        }
        if (model==FinishForecast.Family)
        {
            foreach (var (owner,item) in FinishCases(dataset,legacyTrials:legacyTrials))
                yield return (owner,item.Before,item.FinishFailure);
            yield break;
        }
        if (model==HuntCapacity.Family)
        {
            foreach (var (owner,item) in CapacityCases(dataset,legacyTrials:legacyTrials))
                yield return (owner,item.Before with { CapacityKind=item.Kind },item.Failure);
            yield break;
        }
        if (model is HuntLossModel.PullModel or HuntLossModel.ShiftModel)
        {
            foreach (var item in WaitOutcomes(dataset,model==HuntLossModel.ShiftModel))
                yield return (item.Owner,item.Frame,item.Failure);
            yield break;
        }
        if (model is HuntLossModel.PressureModel or HuntLossModel.SupportModel)
        {
            foreach (var item in PressureWindows(dataset,legacyTrials))
                if (model == HuntLossModel.PressureModel || item.Frame.Pressure!.Resources != null)
                    yield return item;
            yield break;
        }
        if (model == HuntLossModel.Adds)
        {
            foreach (var window in AddWindows(dataset,legacyTrials:legacyTrials)) yield return (window.Owner,window.Frame,window.Added);
            yield break;
        }
        if (model == HuntLossModel.Targets)
        {
            foreach (var pick in TargetOutcomes(dataset,legacyTrials)) yield return pick;
            yield break;
        }
        if (model == RetainedApproach.Family)
        {
            foreach (var sample in SwitchSamples(dataset))
                yield return (sample.Event.Source, sample.Event.Start, !sample.SafeKill);
            yield break;
        }
        if (model==ApproachTrace.Family)
        {
            foreach (var w in ApproachWindows(dataset,legacyTrials:legacyTrials)) yield return (w.Customer,w.Start,w.Delay);
            yield break;
        }
        if (model==ReturnForecast.Family)
        {
            foreach (var item in ReturnCases(dataset)) yield return (item.Source,item.Start,item.Late);
            yield break;
        }
        if (model==RespawnForecast.Family)
        {
            foreach (var (owner,item) in RespawnWindows(dataset))
                yield return (owner,item.Start with {RespawnSample=item.Forecast},item.Returned);
            yield break;
        }
        if (model==PlaceDecision.Family)
        {
            foreach (var w in PlaceOutcomes(dataset))
                yield return (w.Owner,w.Frame,w.Result=="unknown"?null:w.Result!="clean");
            yield break;
        }
        if (model==LegDecision.Family)
        {
            foreach (var segment in FlightOutcomes(dataset,true)) yield return segment;
            yield break;
        }
        if (model is HuntLossModel.Retreats or TrailDecision.Family)
        {
            foreach (var flight in FlightOutcomes(dataset))
                if (model==HuntLossModel.Retreats ? legacyTrials || flight.Frame.Retreat!.RouteTrialId==null :
                    flight.Frame.Retreat!.Trail!=null) yield return flight;
            yield break;
        }
        if (model != HuntLossModel.Routes)
        {
            foreach (var window in Windows(dataset)) yield return window;
            yield break;
        }
        using var db = Open(dataset, SqliteOpenMode.ReadOnly);
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT Source,Frame FROM Samples JOIN Runs USING(Run)
            WHERE json_type(CAST(Frame AS TEXT),'$.Exit')='object' ORDER BY Samples.Run,Seq
            """;
        using var reader = cmd.ExecuteReader();
        var seen = new HashSet<Guid>();
        while (reader.Read())
        {
            var f = HuntTrainingFrame.Parse((byte[])reader[1]);
            if (f.Exit is not { } exit || exit.Result == "moving") continue;
            if (!seen.Add(exit.Id)) throw new InvalidDataException("Duplicate terminal exit");
            bool? failure = exit.Result switch
            {
                "Arrived" when exit.Reason == null => false,
                "Blocked" or "Died" => true,
                "Interrupted" when exit.Reason is "defense" or "exit_buffer" or "route_blocked" or "ordinary_risk" => true,
                _ => null
            };
            yield return (reader.GetString(0), f, failure);
        }
    }

    private static string Key(HuntTrainingFrame frame, HuntLossModel model) =>
        Key(frame, model.Model, model.SurveyKeyVersion != null, model.SurveyKeyVersion == 2);

    private static string Key(HuntTrainingFrame frame, string model, bool distinguishPartial = true, bool healthBands = false) =>
        model==PatrolDecision.RouteLossFamily ? frame.PatrolDecision!.RouteKey(frame.ClassId) :
        model==ClearanceChoice.Family ? frame.Choice!.Clearance!.Key(frame.ClassId,frame.Choice,frame.Choice.Selected) :
        model==PatrolInput.Family ? frame.PatrolSample!.Key(frame) :
        model is AreaForecast.Family or AreaForecast.Payoff ? AreaForecast.PredictionKey(frame.ClassId,frame.Search!.Area!.Current,frame.Search.Area.Selected!,model,frame.Search) :
        model==CycleForecast.Family ? CycleForecast.Key(frame,frame.Choice!.Options[frame.Choice.Selected]) :
        model == RetainedApproach.Family ? RetainedApproach.Key(frame, frame.PreviousWalk != null) :
        model==ApproachTrace.Family ? frame.Choice!.Approach!.Key(frame.ClassId,frame.Choice.Options[frame.Choice.Selected]) :
        model==ReturnForecast.Family ? frame.ReturnPath!.Forecast!.Key(frame.Map,frame.ReturnPath) :
        model==RespawnForecast.Family ? frame.RespawnSample!.Key(frame.Map) :
        model==PlaceDecision.Family && frame.Choice is {Places:{ } places} target
            ? PlaceDecision.Key(frame.ClassId,target.Health,target.Maximum,target.Options[target.Selected],places.Options[target.Selected]) :
        model==LegDecision.Family && frame.Retreat?.Leg?.Choice is { } leg
            ? leg.Key(frame.ClassId,leg.Selected) :
        model==TrailDecision.Family && frame.Retreat is {Trail:{ } trail} escape
            ? TrailDecision.Key(frame.ClassId,escape.StartHealth,escape.Initial,trail.Selected) :
        model==PackForecast.Family ? PackForecast.Key(frame) :
        model==FinishForecast.Family ? FinishForecast.Key(frame) :
        model==HuntCapacity.Family ? HuntCapacity.Key(frame,frame.CapacityKind) :
        model==HuntLossModel.ShiftModel && frame.Shift is { } shift
            ? HuntLossModel.ShiftKey(frame.ClassId,shift.Entry,shift.FromMargin,shift.ToMargin-shift.FromMargin,shift.Length) :
        model==HuntLossModel.PullModel && frame.Pull is { } wait
            ? HuntLossModel.PullKey(frame.ClassId,wait.Entry,wait.StartDistance) :
        model is (HuntLossModel.PressureModel or HuntLossModel.SupportModel) && frame.Pressure is { } pressure
            ? HuntLossModel.PressureKey(pressure,frame.ClassId,frame.Pet,frame.Health!.Value,frame.MaxHealth!.Value,model) :
        model is (HuntLossModel.Targets or HuntLossModel.Adds) && frame.Choice is { } pick
            ? HuntLossModel.TargetKey(pick.Options[pick.Selected],pick.Health,pick.Maximum,frame.ClassId) :
        model == HuntLossModel.Retreats && frame.Retreat is { } flight
            ? HuntLossModel.RetreatKey(flight.StartHealth,flight.Initial) :
        model == HuntLossModel.Routes && frame.Exit is { } exit
            ? HuntLossModel.RouteKey(exit.Options[exit.Selected],exit.InCombat) : HuntLossModel.Key(frame,model,distinguishPartial,healthBands);

    internal sealed record Review(string Customer, string Version, string Phase, int Runs, int Labelled,
        int Unknown, int Losses, double? MeanPrediction, double? ObservedRate, double? Brier, double? Baseline)
    {
        [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public RiskAudit? Calibration {get;init;}
    }

    private sealed class Metrics
    {
        private int _n, _bad, _missing;
        private double _predicted, _error, _baseError;
        private readonly HashSet<Guid> _runs = [];

        internal void Add(HuntTrainingFrame frame, bool? loss, double risk, double baseline)
        {
            _runs.Add(frame.Run);
            if (loss == null) { _missing++; return; }
            int actual = loss.Value ? 1 : 0;
            _n++;
            _bad += actual;
            _predicted += risk;
            _error += (risk - actual) * (risk - actual);
            _baseError += (baseline - actual) * (baseline - actual);
        }

        private double? Mean(double value) => _n == 0 ? null : value / _n;
        internal Review Report(string customer, string revision, string phase) =>
            new(customer, revision, phase, _runs.Count, _n, _missing, _bad, Mean(_predicted),
                Mean(_bad), Mean(_error), Mean(_baseError));
    }

    // Match the exact published bytes, and check the prediction recorded on the client.
    // Never substitute a new model's inference for what the customer actually ran.
    internal static Review[] ReviewShadow(string dataset, HuntLossModel model)
    {
        var revision = model.Revision ?? throw new InvalidDataException("Expected a loaded model");
        var groups = new Dictionary<(string Customer, string Phase), (HashSet<Guid> Runs,RiskAudit Audit)>();
        foreach (var (customer,frame,loss,risk) in RecordedPredictions(dataset,model))
        {
            foreach (var phase in new[]{"*",frame.Phase})
            {
                var key = (customer,phase);
                if (!groups.TryGetValue(key, out var group)) groups.Add(key,group=(new(),new(model.Prior,model.Model==HuntLossModel.Retreats)));
                group.Runs.Add(frame.Run);
                group.Audit.Add(frame,risk,loss);
            }
        }
        if (groups.Count == 0) throw new InvalidDataException($"No predictions from model {revision}");
        return groups.Select(g =>
            {
                var audit=g.Value.Audit;
                var totals=audit.Total;
                return new Review(g.Key.Customer,revision,g.Key.Phase,g.Value.Runs.Count,totals.Labelled,
                    totals.Unknown,totals.Adverse,totals.MeanPrediction,totals.ObservedRate,totals.Brier,totals.Baseline)
                    {Calibration=audit};
            })
            .OrderBy(r => r.Customer,StringComparer.Ordinal).ThenBy(r => r.Phase,StringComparer.Ordinal).ToArray();
    }

    private static IEnumerable<(string Customer,HuntTrainingFrame Frame,bool? Loss,double Risk)>
        RecordedPredictions(string dataset,HuntLossModel model,Func<string,HuntTrainingFrame,bool>? include=null)
    {
        var revision=model.Revision??throw new InvalidDataException("Expected a loaded model");
        if (model.Model==RespawnForecast.Family)
            _=RespawnActions(dataset,model,(source,f)=>f.Policy?.RespawnModel==revision &&
                (include==null || include(source,f))).ToArray();
        foreach (var (customer, frame, loss) in Outcomes(dataset,model.Model,includeSwitchTrials:true))
        {
            if (include!=null && !include(customer,frame)) continue;
            var route = model.Model == HuntLossModel.Routes ? frame.Exit : null;
            var flight = model.Model == HuntLossModel.Retreats ? frame.Retreat : null;
            var pick = model.Model is HuntLossModel.Targets or HuntLossModel.Adds ? frame.Choice : null;
            var (version,recorded) = model.Model switch
            {
                HuntLossModel.PressureModel or HuntLossModel.SupportModel => (frame.Pressure!.Model,frame.Pressure.Risk),
                HuntLossModel.Targets or HuntLossModel.Adds => (pick!.Model,pick.Options[pick.Selected].Risk),
                HuntLossModel.PullModel => (frame.Pull!.Predictor,frame.Pull.PredictedFailure),
                HuntLossModel.ShiftModel => (frame.Shift!.Predictor,frame.Shift.PredictedFailure),
                PatrolDecision.RouteLossFamily => (frame.Policy?.RouteLossModel,frame.PatrolDecision!.RouteLoss?.Risk),
                ClearanceChoice.Family => (frame.Policy?.ClearanceModel,frame.Choice!.Clearance!.Scores?[frame.Choice.Selected].Risk),
                PatrolInput.Family => (frame.Policy?.PatrolModel,frame.PatrolScores?.SingleOrDefault(p=>p.Token==frame.PatrolSample!.Token)?.Risk),
                AreaForecast.Family or AreaForecast.Payoff => (frame.Policy?.AreaModel,frame.Search!.Area!.SelectedForecast?.Risk),
                CycleForecast.Family => (frame.Policy?.CycleModel,frame.CycleScores?[frame.Choice!.Selected].Risk),
                RetainedApproach.Family => (frame.SwitchRisk?.Model,
                    frame.PreviousWalk != null ? frame.SwitchRisk?.Change.Risk : frame.SwitchRisk?.Keep.Risk),
                ApproachTrace.Family => (frame.Policy?.ApproachModel,frame.Choice!.Approach!.Scores?[frame.Choice.Selected].Risk),
                ReturnForecast.Family => (frame.Policy?.ReturnModel,frame.ReturnPath!.Forecast!.Risk),
                RespawnForecast.Family => (frame.Policy?.RespawnModel,frame.Respawns?.SingleOrDefault(r=>
                    r.KillSeq==frame.RespawnSample!.KillSeq)?.Risk),
                PlaceDecision.Family => (frame.Choice!.Places!.Model,frame.Choice.Places.Options[frame.Choice.Selected].Risk),
                LegDecision.Family => (frame.Retreat!.Leg!.Choice.Model,frame.Retreat.Leg.Choice.Selected.Path.Risk),
                TrailDecision.Family => (frame.Retreat!.Trail!.Model,frame.Retreat.Trail.Selected.Risk),
                PackForecast.Family => (frame.PackRisk?.Model,frame.PackRisk?.Risk),
                FinishForecast.Family => (frame.Finish?.Model,frame.Finish?.Risk),
                HuntCapacity.Family => (frame.Capacity?.Model,frame.Capacity?.Options[frame.CapacityKind].Risk),
                HuntLossModel.Retreats => (flight!.Model,flight.PredictedFailure),
                HuntLossModel.Routes => (route!.Model,route.Options[route.Selected].PredictedFailure),
                _ => (frame.ShadowModel,frame.ShadowLoss)
            };
            if (version != revision) continue;
            if (model.Model==HuntLossModel.Retreats && (flight!.Estimate!=model.EstimateRetreat(flight.StartHealth,flight.Initial) ||
                flight.SafeTime!=model.SafeTime(frame.ClassId,flight.StartHealth,flight.Initial)))
                throw new InvalidDataException("Retreat estimate mismatch");
            if (model.Model==PatrolDecision.RouteLossFamily)
            {
                var decision=frame.PatrolDecision!;
                if (decision.ScoreRoute(frame.ClassId,model)!=decision.RouteLoss)
                    throw new InvalidDataException("Route loss prediction mismatch");
                if (decision.RouteLoss!.Support<20) continue;
            }
            if (model.Model==ClearanceChoice.Family)
            {
                var selection=frame.Choice!;
                var clearance=selection.Clearance!;
                if (clearance.Scores==null || !clearance.Score(frame.ClassId,selection,model).SequenceEqual(clearance.Scores))
                    throw new InvalidDataException("Patrol clearance forecast mismatch");
                if (clearance.Scores[selection.Selected].Support<20) continue;
            }
            if (model.Model==PatrolInput.Family)
            {
                if (frame.PatrolScores==null || PatrolForecast.Score(frame,model) is not {} scores ||
                    !scores.SequenceEqual(frame.PatrolScores)) throw new InvalidDataException("Patrol forecast mismatch");
                if (scores.Single(p=>p.Token==frame.PatrolSample!.Token).Support<20) continue;
            }
            if (model.Model is AreaForecast.Family or AreaForecast.Payoff)
            {
                var area=VerifyAreaForecast(frame,model);
                if (area.SelectedForecast!.Support<20) continue;
            }
            if (model.Model==CycleForecast.Family)
            {
                if (frame.CycleScores==null || !CycleForecast.Score(frame,model).SequenceEqual(frame.CycleScores))
                    throw new InvalidDataException("Cycle prediction mismatch");
                if (frame.CycleScores[frame.Choice!.Selected].Support<20) continue;
            }
            if (model.Model == RetainedApproach.Family)
            {
                if (frame.SwitchRisk != SwitchForecast.Score(frame, model))
                    throw new InvalidDataException("Switch risk prediction mismatch");
                if (recorded == null) continue;
            }
            if (model.Model==ApproachTrace.Family)
            {
                var selection=frame.Choice!;
                var trace=selection.Approach!;
                if (trace.Scores==null || !trace.Score(frame.ClassId,selection,model).SequenceEqual(trace.Scores))
                    throw new InvalidDataException("Approach forecast mismatch");
                if (trace.Scores[selection.Selected].Support<20) continue;
            }
            if (model.Model==ReturnForecast.Family)
            {
                var plan=frame.ReturnPath!;
                if (plan.Choice is { } pair && pair.Score(frame.Map,plan.Forecast!,plan.Original!.Value,model)!=pair)
                    throw new InvalidDataException("Return alternative forecast mismatch");
                if (plan.Forecast!.Score(frame.Map,plan,model)!=plan.Forecast)
                    throw new InvalidDataException("Return forecast mismatch");
                if (plan.Forecast.Support<20) continue;
            }
            if (model.Model==RespawnForecast.Family)
            {
                var forecast=frame.RespawnSample!.Score(frame.Map,model);
                if (frame.Respawns?.SingleOrDefault(r=>r.KillSeq==forecast.KillSeq)!=forecast)
                    throw new InvalidDataException("Respawn forecast mismatch");
                if (forecast.Support<20) continue;
            }
            if (model.Model==PlaceDecision.Family)
            {
                var choice=frame.Choice!;
                var history=choice.Places!;
                var prediction=PlaceDecision.Score(choice,history.Options.ToArray(),frame.ClassId,model,frame.Policy?.ApplyPlace==true);
                if (!prediction.Options.SequenceEqual(history.Options) || prediction.Suggested!=history.Suggested ||
                    prediction.Applied!=history.Applied) throw new InvalidDataException("Place prediction mismatch");
                if (history.Options[choice.Selected].Support<20) continue;
            }
            if (model.Model==LegDecision.Family)
            {
                var decision=frame.Retreat!.Leg!.Choice;
                foreach (var option in new[]{decision.Original,decision.Alternative})
                {
                    if (option==null) continue;
                    var bucket=model.Buckets.GetValueOrDefault(decision.Key(frame.ClassId,option));
                    if ((bucket?.Samples??0)!=option.Path.Support ||
                        option.Path.Risk is double predicted && Math.Abs(predicted-bucket!.Probability)>1e-10)
                        throw new InvalidDataException("Leg prediction mismatch");
                }
                if (decision.Selected.Path.Support<20) continue;
            }
            if (model.Model==TrailDecision.Family)
            {
                var escape=frame.Retreat!;
                var trail=escape.Trail!;
                foreach (var path in new[]{trail.Original,trail.Alternative})
                {
                    if (path==null) continue;
                    var key=TrailDecision.Key(frame.ClassId,escape.StartHealth,escape.Initial,path);
                    var bucket=model.Buckets.GetValueOrDefault(key);
                    if ((bucket?.Samples??0)!=path.Support ||
                        path.Risk is double predicted && Math.Abs(predicted-bucket!.Probability)>1e-10)
                        throw new InvalidDataException("Trail prediction mismatch");
                }
                if (trail.Selected.Support<20) continue;
            }
            if (model.Model==PackForecast.Family)
            {
                var count=model.Buckets.GetValueOrDefault(Key(frame,model))?.Samples??0;
                if (frame.PackRisk!.Support!=count) throw new InvalidDataException("Pack support mismatch");
                if (count<20) continue;
            }
            if (model.Model==FinishForecast.Family)
            {
                var count=model.Buckets.GetValueOrDefault(Key(frame,model))?.Samples??0;
                if (frame.Finish!.Support!=count) throw new InvalidDataException("Finish support mismatch");
                if (count<20) continue;
            }
            if (model.Model==HuntCapacity.Family)
            {
                var count=model.Buckets.GetValueOrDefault(Key(frame,model))?.Samples??0;
                if (frame.Capacity!.Options[frame.CapacityKind].Support!=count)
                    throw new InvalidDataException("Capacity support mismatch");
                if (count<20) continue;
            }
            if (model.Model is HuntLossModel.PullModel or HuntLossModel.ShiftModel)
            {
                var support=model.Buckets.GetValueOrDefault(Key(frame,model))?.Samples??0;
                if (support!=(model.Model==HuntLossModel.ShiftModel ? frame.Shift!.Support : frame.Pull!.Support))
                    throw new InvalidDataException("Pull predictor support mismatch");
                if (support<20) continue;
            }
            if (model.Model is HuntLossModel.PressureModel or HuntLossModel.SupportModel)
            {
                var count = model.Buckets.GetValueOrDefault(Key(frame,model))?.Samples ?? 0;
                if (count != frame.Pressure!.Support) throw new InvalidDataException("Pressure model support mismatch");
                if (count == 0) continue;
            }
            if ((route != null || pick != null) && recorded == null) continue;
            var expected = model.Buckets.GetValueOrDefault(Key(frame,model))?.Probability ?? model.Prior;
            if (recorded is not double risk || Math.Abs(risk - expected) > 1e-10)
                throw new InvalidDataException($"Prediction mismatch at {frame.Run}/{frame.Seq}");
            yield return (customer,frame,loss,risk);
        }
    }

    // Evaluate both candidates on exactly the same observations. Use a customer never used
    // to fit either model. This is a paired prediction check, not a counterfactual policy test.
    private static IEnumerable<(string Source,HuntTrainingFrame Frame,bool? Loss,double Current,double Next,bool BothSupported)>
        Predictions(string dataset,HuntLossModel current,HuntLossModel next,string? customer=null)
    {
        static string Outcome(string model) => model switch
        {
            HuntLossModel.EnvironmentModel => HuntLossModel.Basic,
            HuntLossModel.SupportModel => HuntLossModel.PressureModel,
            _ => model
        };
        if (Outcome(current.Model) != Outcome(next.Model))
            throw new InvalidDataException("Cannot compare different prediction targets");
        var population = current.Model == HuntLossModel.SupportModel ? current.Model : next.Model;
        foreach (var (source, frame, loss) in Outcomes(dataset,population))
        {
            if (customer!=null && source!=customer) continue;
            if (population==ReturnForecast.Family && frame.ReturnPath?.Choice is {Trial:false}) continue;
            double Estimate(HuntLossModel model,out bool supported)
            {
                var bucket=model.Buckets.GetValueOrDefault(Key(frame,model));
                supported=HuntLossModel.Supported(model.Model,bucket);
                return supported ? bucket!.Probability : model.Prior;
            }
            yield return (source,frame,loss,Estimate(current,out var old),Estimate(next,out var proposed),old && proposed);
        }
    }

    internal static Review[] Compare(string dataset, string customer, HuntLossModel current, HuntLossModel next)
    {
        var groups = new Dictionary<string,Metrics>();
        foreach (var (_,frame,loss,a,b,_) in Predictions(dataset,current,next,customer))
        {
            Add("*");
            Add(frame.Phase);
            void Add(string phase)
            {
                if (!groups.TryGetValue(phase,out var stat)) groups.Add(phase,stat = new());
                stat.Add(frame,loss,b,a);
            }
        }
        var results = groups.OrderBy(pair => pair.Key,StringComparer.Ordinal)
            .Select(pair => pair.Value.Report(customer,next.Revision!,pair.Key)).ToArray();
        if (!results.Any(r => r.Labelled > 0))
            throw new InvalidDataException("No labelled windows for comparison customer");
        return results;
    }

    internal sealed record SurveyComparison(string Model, int TrainingRuns, int TestRuns, int Training,
        int Labelled, int Partial, int Changed, int OldSupported, int NewSupported,
        double OldBrier, double NewBrier, double Baseline, SurveyTraining[] TrainingFight, SurveyError[] ByRun, SurveyError[] ByPhase, SurveyError[] FightByHealth, HealthComparison[] HealthVariants);

    internal sealed record HealthComparison(string Grouping, int Supported, int FightSupported,
        double Brier, double? FightBrier, double? FightMeanPrediction);

    private static HealthComparison CompareHealth(string grouping, HuntLossModel model,
        IReadOnlyList<(HuntTrainingFrame Frame, bool Loss, bool Test)> windows, Func<long, long> band)
    {
        (string Key, long Band) Group(HuntTrainingFrame frame) =>
            (Key(frame, model.Model), band(frame.MaxHealth!.Value));
        var training = windows.Where(w => !w.Test).GroupBy(w => Group(w.Frame))
            .ToDictionary(g => g.Key, g => (Count: g.Count(), Losses: g.Count(w => w.Loss)));
        var scores = windows.Where(w => w.Test).Select(w =>
        {
            bool supported = training.TryGetValue(Group(w.Frame), out var count);
            var prediction = (count.Losses + 20 * model.Prior) / (count.Count + 20);
            return (Fight: w.Frame.Phase == "Fight", Supported: supported, Prediction: prediction,
                Error: Math.Pow(prediction - (w.Loss ? 1 : 0), 2));
        }).ToArray();
        var fight = scores.Where(s => s.Fight).ToArray();
        return new(grouping, scores.Count(s => s.Supported), fight.Count(s => s.Supported),
            scores.Average(s => s.Error), fight.Length == 0 ? null : fight.Average(s => s.Error),
            fight.Length == 0 ? null : fight.Average(s => s.Prediction));
    }

    internal sealed record SurveyTraining(long? MaxHealth, int Labelled, int Losses);
    internal sealed record SurveyError(string Group, int Labelled, int Losses, double MeanPrediction,
        double Brier, double Baseline, double ExcessError);

    private static SurveyError[] SurveyErrors(IEnumerable<(string Group, double Prediction, double Loss)> rows,
        double prior) => rows.GroupBy(row => row.Group).Select(group =>
        {
            var error = group.Sum(row => Math.Pow(row.Prediction - row.Loss, 2));
            var baseline = group.Sum(row => Math.Pow(prior - row.Loss, 2));
            return new SurveyError(group.Key, group.Count(), (int)group.Sum(row => row.Loss),
                group.Average(row => row.Prediction), error / group.Count(), baseline / group.Count(), error - baseline);
        }).OrderByDescending(row => row.ExcessError).ToArray();

    private static (Guid Run, long First, long Last, string Source)[] ChronologicalRuns(string dataset)
    {
        var runs = PartitionRows(dataset).GroupBy(row => row.Frame.Run)
            .Select(group => (Run: group.Key, First: group.Min(row => row.Frame.At),
                Last: group.Max(row => row.Frame.At), Source: group.First().Owner))
            .OrderBy(run => run.First).ToArray();
        int split = runs.Length / 2;
        if (split == 0 || runs.Select(r => r.Source).Distinct().Count() != 1 ||
            runs.Take(split).Max(r => r.Last) >= runs[split].First)
            throw new InvalidDataException("Expected one source with at least two runs and a chronological split.");
        return runs;
    }

    // Local observation only. No customer validation receipt is produced.
    internal static HuntLossModel TrainLocal(string dataset, string family)
    {
        if (!Tasks.Contains(family)) throw new InvalidDataException("Unknown model family.");
        var runs = ChronologicalRuns(dataset);
        var later = runs.Skip(runs.Length / 2).Select(r => r.Run).ToHashSet();
        return Train(dataset, runs[0].Source, family, laterRuns:later, requireVariation:true);
    }

    // Multiple installations can overlap in time. Discard overlapping training
    // runs by moving the boundary back to a gap shared by all sources.
    internal static IEnumerable<object> Daily(string dataset,string previous,string destination)
    {
        CheckPartitions(dataset);
        var runs=PartitionRows(dataset).GroupBy(x=>x.Frame.Run)
            .Select(g=>(Id:g.Key,Start:g.Min(x=>x.Frame.At),End:g.Max(x=>x.Frame.At)))
            .OrderBy(x=>x.Start).ToArray();
        int split=runs.Length*4/5;
        while(split>0 && runs.Take(split).Max(x=>x.End)>=runs[split].Start) split--;
        if(split==0) yield break;
        var later=runs.Skip(split).Select(x=>x.Id).ToHashSet();
        Directory.CreateDirectory(destination);
        foreach(var family in Tasks)
        {
            HuntLossModel? model=null;
            string? reason=null;
            try {model=Train(dataset,"",family,requireVariation:true,laterRuns:later);}
            catch(InvalidDataException e){reason=e.Message;}
            double? old=null;
            if(model!=null && File.Exists(Path.Combine(previous,family+".json")))
            {
                using var input=File.OpenRead(Path.Combine(previous,family+".json"));
                var active=HuntLossModel.Load(input,family) ?? throw new InvalidDataException("Invalid incumbent");
                double total=0;
                int count=0;
                foreach(var (_,frame,label) in Outcomes(dataset,family))
                {
                    if(!later.Contains(frame.Run) || label==null ||
                       family==ReturnForecast.Family && frame.ReturnPath?.Choice is {Trial:false}) continue;
                    var bucket=active.Buckets.GetValueOrDefault(Key(frame,active));
                    var p=HuntLossModel.Supported(active.Model,bucket)?bucket!.Probability:active.Prior;
                    total+=Math.Pow((label.Value?1:0)-p,2);
                    count++;
                }
                if(count!=model.Validation) throw new InvalidDataException("Different comparison windows");
                old=total/count;
            }
            var improved=model!=null && model.Brier<model.Baseline && (old==null || model.Brier<old*.99);
            if(improved)
            {
                using var file=new FileStream(Path.Combine(destination,family+".json"),FileMode.CreateNew);
                JsonSerializer.Serialize(file,model);
            }
            yield return new {Model=family,Train=model?.Train,Validation=model?.Validation,Old=old,
                Error=model?.Brier,Baseline=model?.Baseline,Improved=improved,Reason=reason};
        }
    }

    internal static IEnumerable<SurveyComparison> CompareSurveyKeys(string dataset)
    {
        var runs = ChronologicalRuns(dataset);
        int split = runs.Length / 2;
        var runNumbers = runs.Select((run, index) => (run.Run, Number: index + 1))
            .ToDictionary(row => row.Run, row => row.Number);
        var later = runs.Skip(split).Select(r => r.Run).ToHashSet();
        foreach (var family in new[] { HuntLossModel.Basic, HuntLossModel.EnvironmentModel })
        {
            var previous = Train(dataset, runs[0].Source, family, distinguishPartial: false, laterRuns: later);
            var current = Train(dataset, runs[0].Source, family, laterRuns: later);
            var health = Train(dataset, runs[0].Source, family, laterRuns: later, healthBands: true);
            int partial = 0, changed = 0, oldSupported = 0, newSupported = 0;
            var errors = new List<(int Run, string Phase, long? MaxHealth, double Prediction, double Loss)>();
            var trainingFight = new Dictionary<long, (int Count, int Losses)>();
            var windows = new List<(HuntTrainingFrame Frame, bool Loss, bool Test)>();
            foreach (var (_, frame, loss) in Outcomes(dataset, family))
            {
                if (loss == null) continue;
                windows.Add((frame, loss.Value, later.Contains(frame.Run)));
                if (!later.Contains(frame.Run))
                {
                    if (frame.Phase == "Fight" && frame.MaxHealth is long hp)
                    {
                        var totals = trainingFight.GetValueOrDefault(hp);
                        trainingFight[hp] = (totals.Count + 1, totals.Losses + (loss.Value ? 1 : 0));
                    }
                    continue;
                }
                if (frame.Units != null && frame.SurveyComplete != true) partial++;
                var prediction = current.Predict(frame);
                errors.Add((runNumbers[frame.Run], frame.Phase, frame.MaxHealth, prediction, loss.Value ? 1 : 0));
                if (previous.Predict(frame) != prediction) changed++;
                if (previous.Buckets.ContainsKey(Key(frame, family, false))) oldSupported++;
                if (current.Buckets.ContainsKey(Key(frame, family))) newSupported++;
            }
            var bands = CompareHealth("doubling", current, windows, hp => HuntLossModel.HealthBand(hp));
            if (Math.Abs(bands.Brier - health.Brier) > 1e-10)
                throw new InvalidDataException("Health band diagnostic and training scores disagree.");
            yield return new(family, split, later.Count, current.Train, current.Validation, partial,
                changed, oldSupported, newSupported, previous.Brier, current.Brier, current.Baseline,
                trainingFight.OrderBy(x => x.Key)
                    .Select(x => new SurveyTraining(x.Key, x.Value.Count, x.Value.Losses)).ToArray(),
                SurveyErrors(errors.Select(e => (e.Run.ToString(), e.Prediction, e.Loss)), current.Prior),
                SurveyErrors(errors.Select(e => (e.Phase, e.Prediction, e.Loss)), current.Prior),
                SurveyErrors(errors.Where(e => e.Phase == "Fight")
                    .Select(e => (e.MaxHealth?.ToString() ?? "unknown", e.Prediction, e.Loss)), current.Prior),
                [CompareHealth("exact", current, windows, hp => hp),
                 bands]);
        }
    }

    private static IEnumerable<KeyValuePair<string,T>> Ordered<T>(Dictionary<string,T> items,bool legacy) =>
        legacy ? items : items.OrderBy(pair=>pair.Key,StringComparer.Ordinal);

    internal static HuntLossModel VerifyModel(string dataset,string validation,string file,string? reserved)
    {
        var bytes=File.ReadAllBytes(file);
        var expected=HuntLossModel.Load(new MemoryStream(bytes),expected:null)
            ?? throw new InvalidDataException("Invalid version, damaged model or no improvement over baseline");
        // Verify historical ordering and trial handling only against exact original bytes.
        var trialModes=expected.Model is HuntLossModel.Retreats or HuntLossModel.PressureModel or HuntLossModel.SupportModel or
            HuntLossModel.Targets or HuntLossModel.Adds or CycleForecast.Family or ClearanceChoice.Family or
            ApproachTrace.Family or PackForecast.Family or HuntCapacity.Family or FinishForecast.Family
            ? new[]{false,true} : new[]{false};
        foreach (var legacy in new[]{false,true})
        foreach (var legacyTrials in trialModes)
        {
            var reproduced=Train(dataset,validation,expected.Model,reserved,legacyOrder:legacy,legacyTrials:legacyTrials, distinguishPartial:expected.SurveyKeyVersion != null, healthBands:expected.SurveyKeyVersion == 2);
            if (expected.FlightTurns==null) reproduced=reproduced with {FlightTurns=null};
            if (expected.FightRates==null) reproduced=reproduced with { FightRates=null };
            if (JsonSerializer.SerializeToUtf8Bytes(reproduced).SequenceEqual(bytes)) return expected;
            if(expected.FightRates!=null)
            {
                var original=reproduced with {FightRates=TrainFightRates(dataset,validation,reserved,null,true)};
                if(JsonSerializer.SerializeToUtf8Bytes(original).SequenceEqual(bytes)) return expected;
            }
        }
        throw new InvalidDataException("Cannot reproduce candidate. Check the data snapshot, customer split, trainer and model file.");
    }

    private static bool HasSwitchPair(IReadOnlySet<string> keys) =>
        keys.Any(key => key.EndsWith("/True", StringComparison.Ordinal) && keys.Contains(key[..^4] + "False"));

    private static Dictionary<string,FightPace>? TrainFightRates(string dataset,string heldOut,string? reserved,
        IReadOnlySet<Guid>? laterRuns,bool legacyOpening=false)
    {
        using var db=Open(dataset,SqliteOpenMode.ReadOnly);
        using var cmd=db.CreateCommand();
        cmd.CommandText="SELECT Source,Frame FROM Samples JOIN Runs USING(Run) ORDER BY Samples.Run,Seq";
        using var reader=cmd.ExecuteReader();
        var rates=new FightRateTraining(legacyOpening);
        HuntTrainingFrame? previous=null;
        while(reader.Read())
        {
            var source=reader.GetString(0);
            if(source==reserved || laterRuns==null && source==heldOut) continue;
            var f=HuntTrainingFrame.Parse((byte[])reader[1]);
            if(laterRuns?.Contains(f.Run)==true) continue;
            rates.Add(f,previous!=null && ContinuousWindow(previous,f));
            previous=f;
        }
        return rates.Finish();
    }

    internal static HuntLossModel Train(string dataset, string heldOut, string model = HuntLossModel.Basic,
        string? reserved = null,Action<int,int,int>? countsObserved = null, bool requireVariation = false,
        Action<WeightReport>? weights = null,bool legacyOrder=false,Action<CollectionReport>? collection=null,
        bool legacyTrials=false,CollectionDetail? details=null, bool distinguishPartial=true, IReadOnlySet<Guid>? laterRuns=null, bool healthBands=false)
    {
        if (model == RetainedApproach.Family)
        {
            CheckPartitions(dataset, strict: true);
            requireVariation = true;
        }
        if (healthBands && (!distinguishPartial || model is not (HuntLossModel.Basic or HuntLossModel.EnvironmentModel)))
            throw new InvalidDataException("Health bands require a survey-aware loss model.");
        if (string.Equals(reserved,heldOut,StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Validation and final test customers must differ");
        var trainCounts = new TrainingCounts(legacyOrder);
        var turnCounts=new TrainingCounts(legacyOrder);
        var safeCounts=new TrainingCounts(legacyOrder);
        var aliases = new HashSet<string>(StringComparer.Ordinal);
        var test = new Dictionary<string,(int N, int Bad)>();
        int unknown = 0,validationUnknown=0;
        var examples=collection==null?null:new Dictionary<string,string>(StringComparer.Ordinal);
        foreach (var (source, start, loss) in Outcomes(dataset,model,legacyTrials))
        {
            aliases.Add(source);
            if (source == reserved) continue;
            var validation = laterRuns?.Contains(start.Run) ?? source == heldOut;
            // Operational selections are not random samples of the two available paths.
            if (model==ReturnForecast.Family && start.ReturnPath?.Choice is {Trial:false}) continue;
            if (!loss.HasValue)
            {
                details?.Unknown(validation,start);
                unknown++;
                if (validation) validationUnknown++;
                continue;
            }
            var bucket = Key(start,model,distinguishPartial,healthBands);
            details?.Known(bucket,validation,start,loss.Value);
            if (!validation)
            {
                trainCounts.Add(bucket,source,loss.Value,model==HuntLossModel.Retreats?start.FinalRetreatCost:null);
                // Repeated turns of the same kind in one escape share a single outcome.
                if(model==HuntLossModel.Retreats && start.FinalTurns is { } changes)
                    foreach(var key in changes.Select(t=>FlightTurn.Key(start.ClassId,t.Enemies,t.Degrees,t.Before)).Distinct())
                        turnCounts.Add(key,source,loss.Value);
                if(model==HuntLossModel.Retreats && loss==false && start.FinalRetreatCost is {Seconds:>0 and <=45} elapsed)
                {
                    var flight=start.Retreat!;
                    safeCounts.Add(SafePace.Key(start.ClassId,flight.StartHealth,flight.Initial),source,false,elapsed);
                }
            }
            else
            {
                if (examples!=null)
                {
                    var scene=CollectionScene(start);
                    if (!examples.TryGetValue(bucket,out var previous) || string.CompareOrdinal(scene,previous)<0)
                        examples[bucket]=scene;
                }
                var old = test.GetValueOrDefault(bucket);
                test[bucket] = (checked(old.N+1),old.Bad+(loss.Value?1:0));
            }
        }
        if (aliases.Distinct(StringComparer.OrdinalIgnoreCase).Count()!=aliases.Count ||
            aliases.Any(x=>x!=reserved && string.Equals(x,reserved,StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("Ambiguous customer aliases");
        var train=trainCounts.Finish(weights,details);
        var n = train.Values.Sum(x => x.N);
        var m = test.Values.Sum(x => x.N);
        countsObserved?.Invoke(n,m,unknown);
        double prior = (train.Values.Sum(x => x.Bad) + 1d) / (n + 2d);
        var buckets = train.ToDictionary(x => x.Key,
            x => new HuntLossBucket(x.Value.N, x.Value.Bad, (x.Value.Bad + 20 * prior) / (x.Value.N + 20))
                {Cost=trainCounts.Estimates.GetValueOrDefault(x.Key)});
        collection?.Invoke(CollectionNeeds(model,buckets,test,examples!,unknown-validationUnknown,validationUnknown));
        if (n == 0 || m == 0) throw new InvalidDataException("Need labelled windows from both training and independent validation customers");
        if (requireVariation)
        {
            var failures=train.Values.Sum(x=>x.Bad);
            var validationFailures=test.Values.Sum(x=>x.Bad);
            if (failures==0 || failures==n || validationFailures==0 || validationFailures==m ||
                test.Keys.Where(k=>HuntLossModel.Supported(model,buckets.GetValueOrDefault(k)))
                    .Select(k=>buckets[k].Probability).Distinct().Take(2).Count()<2)
                throw new InvalidDataException("Need both outcomes and distinct supported predictions in training and validation");
        }
        if (model == RetainedApproach.Family && !HasSwitchPair(test.Keys
            .Where(key => HuntLossModel.Supported(model, buckets.GetValueOrDefault(key)))
            .ToHashSet(StringComparer.Ordinal)))
            throw new InvalidDataException("Switch risk needs both actions in a shared supported validation scene.");
        var orderedTest=Ordered(test,legacyOrder).ToArray();
        double Score(bool baseline) => orderedTest.Sum(pair =>
        {
            var rate = !baseline && buckets.TryGetValue(pair.Key, out var b) && HuntLossModel.Supported(model,b)
                ? b.Probability : prior;
            return pair.Value.Bad * Math.Pow(1 - rate, 2) + (pair.Value.N - pair.Value.Bad) * rate * rate;
        }) / m;
        var turns=turnCounts.Finish(null).Where(x=>x.Value.N>=20 && x.Value.N<=n)
            .ToDictionary(x=>x.Key,x=>new HuntLossBucket(x.Value.N,x.Value.Bad,(x.Value.Bad+1d)/(x.Value.N+2d)));
        var safe=safeCounts.Finish(null);
        return new(model, n, m, unknown, prior, Score(false), Score(true), buckets)
        {
            SurveyKeyVersion = healthBands ? 2 : distinguishPartial && model is (HuntLossModel.Basic or HuntLossModel.EnvironmentModel) ? 1 : null,
            FlightTurns=turns.Count>0 ? turns : null,
            FightRates=model==HuntLossModel.Retreats ? TrainFightRates(dataset,heldOut,reserved,laterRuns) : null,
            SafeTimes=safeCounts.Estimates.Count==0?null:safeCounts.Estimates.ToDictionary(x=>x.Key,
                x=>new SafePace(safe[x.Key].N,x.Value.Seconds))
        };
    }
}
