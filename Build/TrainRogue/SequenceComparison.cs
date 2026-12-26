using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Wow.Core.Hunting;

// Compare only forecasts for the same observed actions. Never refit on test customers.
internal static class SequenceComparison
{
    // Only the original shipped seed predates per-installation provenance.
    private const string InitialSeed="5F908EA81EDAC3FCAD12E69DE962C33D5CCC29173A2FC530F42BB9F35C64AC15";
    private sealed record Input(string Model,string[] Files,string? LegacyOwner=null);
    private sealed record Test(string Customer,string[] Files);
    private sealed record Plan(string HuntDb,Input Current,Input Candidate,Test[] Tests);
    private sealed record Origin(string Source,Guid Installation,Guid Run);
    private sealed class Score
    {
        public int Observed {get;private set;}
        public int Shared {get;private set;}
        public int Lost {get;private set;}
        public int Gained {get;private set;}
        public int Neither=>Observed-Shared-Lost-Gained;
        public int LostHistory {get;private set;}
        private double _current,_candidate;
        public double? CurrentMaeMs=>Shared==0?null:_current/Shared;
        public double? CandidateMaeMs=>Shared==0?null:_candidate/Shared;
        public double? ChangeMs=>CandidateMaeMs-CurrentMaeMs;
        public bool Regressed=>Lost>0 || LostHistory>0 || ChangeMs>0;
        internal void Observe(CombatSequenceEstimate a,CombatSequenceEstimate b,int actual)
        {
            Observed++;
            if (a.ExpectedMs is not double old)
            {
                if (b.ExpectedMs!=null) Gained++;
                return;
            }
            if (b.ExpectedMs is not double next) { Lost++; return; }
            Shared++;
            if (a.MatchedDepth>0 && b.MatchedDepth==0) LostHistory++;
            _current+=Math.Abs(old-actual);
            _candidate+=Math.Abs(next-actual);
        }
    }
    private sealed record Result(string Customer,int Battles,Score Confirmed,Score WithPrefix,Score Timing,
        SortedDictionary<uint,Score> Spells)
    {
        public bool NeedsReview=>Confirmed.Shared==0 || Confirmed.Regressed || WithPrefix.Regressed ||
            Timing.Regressed || Spells.Values.Any(x=>x.Regressed);
    }

    internal static int Run(string file,Func<string[],bool,Battle[]> load)
    {
        var plan=JsonSerializer.Deserialize<Plan>(File.ReadAllBytes(file),
            new JsonSerializerOptions {UnmappedMemberHandling=System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow})
            ?? throw new InvalidDataException("Missing plan");
        var root=Path.GetDirectoryName(Path.GetFullPath(file))!;
        string Resolve(string path)=>Path.GetFullPath(path,root);
        if (plan.Tests.Length==0 || plan.Tests.Any(x=>string.IsNullOrWhiteSpace(x.Customer)) ||
            plan.Tests.Select(x=>x.Customer.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=plan.Tests.Length)
            throw new InvalidDataException("Need distinct test customers");
        var tested=plan.Tests.Select(x=>x.Customer.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var legacyOwner=plan.Current.LegacyOwner;
        if (plan.Candidate.LegacyOwner!=null || legacyOwner!=null &&
            (string.IsNullOrWhiteSpace(legacyOwner) || tested.Contains(legacyOwner.Trim())))
            throw new InvalidDataException("Historical owner cannot be a test customer or candidate exemption");
        var legacyIds=new HashSet<Guid>();
        int legacyBattles=0;
        long legacyEnd=0;
        var trainIds=new HashSet<Guid>();
        var sources=new Dictionary<Guid,string>();
        var tests=new List<(string Customer,Battle[] Battles)>();
        var required=new Dictionary<(Guid Battle,int Step),(uint Spell,int Offset)>();
        void Register(Battle[] rows,string? customer)
        {
            foreach (var battle in rows)
            {
                var id=Guid.Parse(battle.Id);
                if (legacyIds.Contains(id) || battle.End<=legacyEnd)
                    throw new InvalidDataException("Use fresh battles after the historical baseline");
                if (customer==null) trainIds.Add(id);
                else if (trainIds.Contains(id) || !sources.TryAdd(id,customer))
                    throw new InvalidDataException("Battle crosses training or test customers");
                foreach (var action in battle.Actions)
                {
                    var key=(id,action.OriginalStep);
                    var value=(action.Spell,action.OriginalOffset);
                    if (!required.TryAdd(key,value) && required[key]!=value)
                        throw new InvalidDataException("Training archives disagree on battle step");
                }
            }
        }
        (CombatSequenceModel Model,string Digest) Reproduce(Input input)
        {
            var data=File.ReadAllBytes(Resolve(input.Model));
            var digest=Convert.ToHexString(SHA256.HashData(data));
            bool legacy=input.LegacyOwner!=null;
            if (legacy && digest!=InitialSeed)
                throw new InvalidDataException("Historical comparison only supports the original shipped sequence model");
            var rows=load(input.Files.Select(Resolve).ToArray(),legacy);
            var model=CombatSequenceModel.Read(data);
            var replica=new CombatSequenceModel();
            foreach (var b in rows) replica.Learn("seed",SequenceFit.Translate(b),600000);
            if (rows.Length<2 || replica.Samples<2 || !data.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(replica)))
                throw new InvalidDataException("Model does not reproduce from its declared inputs");
            if (legacy)
            {
                if (rows.Length!=50 || model.Samples!=162 || model.Patterns!=112)
                    throw new InvalidDataException("Historical battle count mismatch");
                var records=rows.Select(b=>new {b.Id,b.End,Steps=b.Actions.Select(s=>
                    new {s.Tick,s.Spell,s.Ms,s.Gap,s.State.Health,s.State.MaximumHealth,s.State.Points,s.State.Energy})});
                var archiveHash=Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(records)));
                // Model bytes alone do not bind battle IDs or absolute timestamps.
                if (archiveHash!="E8FD762126DA8918D36304795A2BA1A47C3290387228890771523816AA6F0A49")
                    throw new InvalidDataException("Historical actions or timestamps do not match the original archive");
                legacyBattles=rows.Length;
                legacyEnd=rows.Max(x=>x.End);
                foreach (var battle in rows)
                    if (Guid.TryParseExact(battle.Id,"N",out var id)) legacyIds.Add(id);
                if (legacyIds.Count!=11) throw new InvalidDataException("Historical battle identity mismatch");
            }
            else Register(rows,null);
            return (model,digest);
        }
        var current=Reproduce(plan.Current);
        var candidate=Reproduce(plan.Candidate);
        foreach (var test in plan.Tests)
        {
            var rows=load(test.Files.Select(Resolve).ToArray(),false);
            Register(rows,test.Customer);
            tests.Add((test.Customer,rows));
        }
        var missingSeed=new HashSet<Guid>();
        var origins=new Dictionary<Guid,Origin>();
        var linked=new HashSet<Guid>();
        var seen=new HashSet<(Guid,int)>();
        var installs=new Dictionary<Guid,string>();
        var runs=new Dictionary<Guid,string>();
        using (var db=new SqliteConnection(new SqliteConnectionStringBuilder
            {DataSource=Resolve(plan.HuntDb),Mode=SqliteOpenMode.ReadOnly,Pooling=false}.ToString()))
        {
            db.Open();
            using var cmd=db.CreateCommand();
            cmd.CommandText="SELECT Source,Frame FROM Samples JOIN Runs USING(Run) WHERE json_type(CAST(Frame AS TEXT),'$.Skills')='array'";
            using var reader=cmd.ExecuteReader();
            while (reader.Read())
            {
                var source=reader.GetString(0);
                using var doc=JsonDocument.Parse((byte[])reader[1]);
                var f=doc.RootElement;
                foreach (var skill in f.GetProperty("Skills").EnumerateArray())
                {
                    var id=skill.GetProperty("Battle").GetGuid();
                    if (!trainIds.Contains(id) && !sources.ContainsKey(id)) continue;
                    if (sources.TryGetValue(id,out var expected)?source!=expected:tested.Contains(source.Trim()))
                        throw new InvalidDataException("Test customer also trained or alias mismatch");
                    var key=(id,skill.GetProperty("Step").GetInt32());
                    if (!seen.Add(key)) throw new InvalidDataException("Duplicate hunt skill");
                    bool matched=required.TryGetValue(key,out var step);
                    if (matched &&
                        (step.Spell!=skill.GetProperty("Spell").GetUInt32() || step.Offset!=skill.GetProperty("OffsetMs").GetInt32()))
                        throw new InvalidDataException("Combat and hunt actions disagree");
                    if (!f.TryGetProperty("Origin",out var origin) || origin.ValueKind==JsonValueKind.Null) continue;
                    if (legacyOwner!=null && sources.ContainsKey(id) &&
                        (!origin.TryGetProperty("SequenceSha256",out var seed) || seed.GetString()!=InitialSeed))
                        missingSeed.Add(id);
                    var evidence=new Origin(source,origin.GetProperty("Installation").GetGuid(),f.GetProperty("Run").GetGuid());
                    if (f.GetProperty("ClassId").GetInt32()!=4 || evidence.Installation==Guid.Empty || evidence.Run==Guid.Empty ||
                        !origins.TryAdd(id,evidence) && origins[id]!=evidence ||
                        !installs.TryAdd(evidence.Installation,source) && installs[evidence.Installation]!=source ||
                        !runs.TryAdd(evidence.Run,source) && runs[evidence.Run]!=source)
                        throw new InvalidDataException("Ambiguous battle, installation or run");
                    if (matched) linked.Add(id);
                }
            }
        }
        int unlinked=trainIds.Count+sources.Count-linked.Count;
        var all=new Score();
        var history=new Score();
        var reports=new List<Result>();
        foreach (var (customer,battles) in tests)
        {
            var report=new Result(customer,battles.Length,new(),new(),new(),new());
            reports.Add(report);
            foreach (var battle in battles)
            {
                var steps=SequenceFit.Translate(battle);
                for(int i=0;i<steps.Length;i++)
                {
                    var s=steps[i];
                    bool timing=CombatSequenceModel.TimingOnly(steps,i,600000);
                    if (!timing && (s.Feedback!="confirmed" || !CombatSequenceModel.Fresh(steps,i))) continue;
                    var prefix=CombatSequenceModel.Prefix(steps,i);
                    CombatSequenceEstimate Predict(CombatSequenceModel m)=>
                        m.Rank("seed",prefix,s.Health,s.MaxHealth,s.Energy,s.Points,[s.TrainingSpell])[0];
                    var a=Predict(current.Model);
                    var b=Predict(candidate.Model);
                    int actual=Math.Min(CombatSequenceModel.Horizon,600000-s.OffsetMs);
                    if (timing) { report.Timing.Observe(a,b,actual); continue; }
                    all.Observe(a,b,actual);
                    report.Confirmed.Observe(a,b,actual);
                    if (prefix.Length>0)
                    {
                        report.WithPrefix.Observe(a,b,actual);
                        history.Observe(a,b,actual);
                    }
                    if (!report.Spells.TryGetValue(s.SpellId,out var spell)) report.Spells.Add(s.SpellId,spell=new());
                    spell.Observe(a,b,actual);
                }
            }
        }
        var customerChange=reports.All(x=>x.Confirmed.Shared>0)?reports.Average(x=>x.Confirmed.ChangeMs):null;
        bool review=unlinked!=0 || missingSeed.Count!=0 || reports.Count<2 || reports.Any(x=>x.NeedsReview) ||
            !(all.ChangeMs<0 && customerChange<0 && history.ChangeMs<0);
        Console.WriteLine(JsonSerializer.Serialize(new {Current=current.Digest,Candidate=candidate.Digest,
            LegacyOwner=legacyOwner,LegacyBattles=legacyBattles,LegacyInstallationVerified=legacyOwner==null?(bool?)null:false,
            TestSeedMismatch=missingSeed.Count,TrainingBattles=trainIds.Count+legacyBattles,TestBattles=sources.Count,Unlinked=unlinked,TrainingUnlinked=trainIds.Count(x=>!linked.Contains(x)),ByStep=all,ByPrefix=history,
            ByCustomerChangeMs=customerChange,Customers=reports,NeedsReview=review}));
        return review?3:0;
    }
}
