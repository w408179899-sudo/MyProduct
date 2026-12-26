using Microsoft.Data.Sqlite;
using System.Text.Json;

// Export group ordinals are file-local. Review exactly one export per invocation.
internal sealed class SequenceTrials
{
    private sealed record Draw(bool Trial,string Context,uint Baseline,uint Selected,uint Actual,int Offset,
        bool Changed,bool Death,bool Added,bool Pending,bool Accepted,double? Cost,double? Loss)
    {
        public string? Group;
        public bool? Adjacent;
        public bool Verified;
    }

    private int expired;
    private readonly HashSet<Guid> battles=[];
    private readonly Dictionary<(Guid,int),Draw> draws=[];
    private static JsonElement Get(JsonElement row,string key)=>row.GetProperty(key);
    private static int? Number(JsonElement row,string key)=>row.TryGetProperty(key,out var v) &&
        v.ValueKind!=JsonValueKind.Null ? v.GetInt32() : null;
    private static bool Yes(JsonElement row,string key)=>row.TryGetProperty(key,out var v) && v.ValueKind==JsonValueKind.True;

    internal void Add(Guid id,JsonElement row)
    {
        if (!battles.Add(id)) throw new InvalidDataException("Duplicate battle in export");
        var t=Get(row,"Timeline");
        if (t.ValueKind==JsonValueKind.Null || !t.TryGetProperty("Actions",out var actions)) return;
        int index=-1;
        bool assigned=false;
        foreach(var a in actions.EnumerateArray())
        {
            index++;
            if (!Yes(a,"Guided") || Get(a,"Stage").GetString()!="sequence") continue;
            bool trial=Get(a,"Trial").GetBoolean();
            uint baseline=uint.Parse(Get(a,"Baseline").GetString()!), selected=uint.Parse(Get(a,"Selected").GetString()!);
            if (assigned || Get(a,"Probability").GetDouble()!=.5 || trial!=(selected!=baseline) ||
                Get(a,"Reason").GetString()!=(trial?"trial":"control"))
                throw new InvalidDataException("Invalid guided assignment");
            assigned=true;
            var trace=Get(t,"Sequences").EnumerateArray().Single(s=>Number(s,"ActionIndex")==index);
            if (Get(a,"Result").GetString()=="expired")
            {
                if (!trial || Yes(a,"Compared") || Get(trace,"Selected").GetUInt32()!=baseline)
                    throw new InvalidDataException("Invalid expired assignment");
                expired++;
                continue;
            }
            var candidates=Get(a,"Candidates").EnumerateArray().Select(x=>uint.Parse(x.GetString()!)).Order().ToArray();
            if (candidates.Length!=2 || candidates.Distinct().Count()!=2 ||
                !candidates.Contains(baseline) || !candidates.Contains(selected))
                throw new InvalidDataException("Invalid comparison options");
            int step=Number(trace,"StepIndex")??-1;
            uint actual=Get(trace,"Actual").GetUInt32();
            var steps=Get(row,"Steps");
            if (Get(trace,"Baseline").GetUInt32()!=baseline || Get(trace,"Selected").GetUInt32()!=selected ||
                step< -1 || step>=steps.GetArrayLength() || step>=0 && Get(steps[step],"SpellId").GetUInt32()!=actual)
                throw new InvalidDataException("Unmatched sequence action");
            int offset=step<0?-1:Get(steps[step],"OffsetMs").GetInt32();
            var outcome=Get(row,"Outcome").GetString();
            bool added=Get(t,"AddedEnemy").GetBoolean(), changed=Get(trace,"StateChanged").GetBoolean();
            bool accepted=Yes(a,"Compared");
            double? cost=null;
            if (accepted)
            {
                long duration=Get(row,"DurationMs").GetInt64(),care=Get(t,"CareMs").GetInt64();
                int at=Get(a,"AtMs").GetInt32();
                if (step<0 || changed || actual!=selected || !Yes(row,"Clean") || Yes(row,"Contested") ||
                    outcome!="kill" || added || !Yes(t,"Complete") || Yes(trace,"TimingOnly") ||
                    Get(t,"Exclusion").ValueKind!=JsonValueKind.Null || Get(a,"Result").GetString()!="confirmed" ||
                    Get(trace,"Result").GetString()!="confirmed" || !Yes(steps[step],"Acknowledged") ||
                    Get(steps[step],"Feedback").GetString()!="confirmed" || care<0 || at<0 || at>duration ||
                    duration>600000 || care>int.MaxValue || Get(a,"ObservedMs").GetDouble()!=Math.Max(1,duration-at+care))
                    throw new InvalidDataException("Invalid accepted comparison");
                cost=Get(a,"ObservedMs").GetDouble();
            }
            var context=new[]{Number(a,"DecisionGroup"),Number(t,"GearGroup"),Number(t,"SkillsGroup"),
                Number(row,"PlayerLevel"),Number(row,"EntryId")};
            var key=context.All(x=>x>0) ? JsonSerializer.Serialize(new {context,baseline,
                candidates}) : "";
            double? loss=Number(t,"MaximumHealth") is >0 and int max && Number(t,"HealthLoss") is >=0 and int damage
                ? Math.Min(100,100d*damage/max) : null;
            draws.Add((id,step),new(trial,key,baseline,selected,actual,offset,changed,outcome=="death",added,
                Yes(trace,"TimingOnly") || Get(trace,"Result").GetString()=="kill_pending",accepted,cost,loss));
        }
    }

    private void Join(string path)
    {
        using var db=new SqliteConnection(new SqliteConnectionStringBuilder
            {DataSource=Path.GetFullPath(path),Mode=SqliteOpenMode.ReadOnly,Pooling=false}.ToString());
        db.Open();
        using var cmd=db.CreateCommand();
        cmd.CommandText="SELECT Source,Frame FROM Samples JOIN Runs USING(Run) WHERE json_type(CAST(Frame AS TEXT),'$.Skills')='array'";
        using var reader=cmd.ExecuteReader();
        var seen=new HashSet<(Guid,int)>();
        while(reader.Read())
        {
            using var doc=JsonDocument.Parse((byte[])reader[1]);
            var frame=doc.RootElement;
            foreach (var skill in Get(frame,"Skills").EnumerateArray())
            {
                var key=(Get(skill,"Battle").GetGuid(),Get(skill,"Step").GetInt32());
                if (!draws.TryGetValue(key,out var draw)) continue;
                if (!seen.Add(key) || Get(frame,"ClassId").GetInt32()!=4 ||
                    Get(skill,"OffsetMs").GetInt32()!=draw.Offset || Get(skill,"Spell").GetUInt32()!=draw.Actual)
                    throw new InvalidDataException("Conflicting or duplicate hunt step");
                if (!skill.TryGetProperty("Sequence",out var s) || s.ValueKind==JsonValueKind.Null) continue;
                if (Get(s,"Selected").GetUInt32()!=draw.Selected || Get(s,"Baseline").GetUInt32()!=draw.Baseline ||
                    Get(s,"StateChanged").GetBoolean()!=draw.Changed)
                    throw new InvalidDataException("Inconsistent sequence choice");
                draw.Adjacent=Yes(s,"AdjacentDraw");
                if (draw.Context=="" || !frame.TryGetProperty("Origin",out var origin) || origin.ValueKind!=JsonValueKind.Object ||
                    !origin.TryGetProperty("SequenceSha256",out var hash) || hash.GetString() is not {Length:64} digest ||
                    !digest.All(char.IsAsciiHexDigit) || Get(origin,"Role").GetGuid()==Guid.Empty ||
                    Get(origin,"Installation").GetGuid()==Guid.Empty || !frame.TryGetProperty("Policy",out var policy) ||
                    policy.ValueKind!=JsonValueKind.Object) continue;
                draw.Group=JsonSerializer.Serialize(new {Source=reader.GetString(0),origin,policy,Map=Get(frame,"Map"),
                    Mode=Get(frame,"Mode"),draw.Context,draw.Adjacent});
                draw.Verified=draw.Accepted && Yes(skill,"Acknowledged") && Get(skill,"Feedback").GetString()=="confirmed" &&
                    Get(skill,"Retries").GetInt32()==0 && !Get(skill,"Mixed").GetBoolean() &&
                    Get(skill,"Intervened").GetBoolean()==draw.Trial;
            }
        }
    }

    private static object Arm(Draw[] rows)=>new
    {
        Assigned=rows.Length,Unlinked=rows.Count(x=>x.Group==null),Deaths=rows.Count(x=>x.Death),
        AddedEnemy=rows.Count(x=>x.Added),PendingKills=rows.Count(x=>x.Pending),
        Accepted=rows.Count(x=>x.Accepted),Verified=rows.Count(x=>x.Verified)
    };

    private static object Review(Draw[] rows)
    {
        // Count linked adverse encounters before restricting timing to confirmed actions.
        int riskWeight=0;
        double added=0,deaths=0;
        foreach (var group in rows.Where(x=>x.Group!=null).GroupBy(x=>x.Group))
        {
            var a=group.Where(x=>x.Trial).ToArray();
            var b=group.Where(x=>!x.Trial).ToArray();
            int n=Math.Min(a.Length,b.Length);
            if (n==0) continue;
            riskWeight+=n;
            added+=n*(a.Average(x=>x.Added?100d:0)-b.Average(x=>x.Added?100d:0));
            deaths+=n*(a.Average(x=>x.Death?100d:0)-b.Average(x=>x.Death?100d:0));
        }
        int matched=0,withLoss=0,groups=0;
        double time=0,loss=0;
        foreach (var group in rows.Where(x=>x.Verified).GroupBy(x=>x.Group))
        {
            var a=group.Where(x=>x.Trial).ToArray();
            var b=group.Where(x=>!x.Trial).ToArray();
            int weight=Math.Min(a.Length,b.Length);
            if (weight==0) continue;
            groups++;
            matched+=weight;
            time+=weight*(a.Average(x=>x.Cost!.Value)-b.Average(x=>x.Cost!.Value));
            int n=Math.Min(a.Count(x=>x.Loss!=null),b.Count(x=>x.Loss!=null));
            if (n==0) continue;
            withLoss+=n;
            loss+=n*(a.Average(x=>x.Loss)!.Value-b.Average(x=>x.Loss)!.Value);
        }
        return new {Trial=Arm(rows.Where(x=>x.Trial).ToArray()),Control=Arm(rows.Where(x=>!x.Trial).ToArray()),
            RiskWeight=riskWeight,ChangeAddedEnemyPoints=riskWeight>0?added/riskWeight:(double?)null,
            ChangeDeathPoints=riskWeight>0?deaths/riskWeight:(double?)null,
            MatchedGroups=groups,MatchedWeight=matched,ChangeMs=matched>0?time/matched:(double?)null,
            LossWeight=withLoss,ChangeBattleLossPoints=withLoss>0?loss/withLoss:(double?)null};
    }

    internal object Report(string path)
    {
        Join(path);
        return new {Battles=battles.Count,ExpiredTrials=expired,UnknownBranch=draws.Values.Count(x=>x.Adjacent==null),
            All=Review(draws.Values.ToArray()),Adjacent=Review(draws.Values.Where(x=>x.Adjacent==true).ToArray())};
    }
}
