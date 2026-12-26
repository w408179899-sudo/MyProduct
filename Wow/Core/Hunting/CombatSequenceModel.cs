using System.Text.Json;
using System.Text.Json.Serialization;

namespace Wow.Core.Hunting;

internal sealed record SequenceDiscovery(int LocalBuilders, int LocalFinishers, int Followups, bool Eligible)
{
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public int AdjacentChains {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public bool AdjacentDraw {get;init;}
}

internal sealed record CombatSequenceEstimate
{
    public uint SpellId { get; init; }
    public int Samples { get; init; }
    public double? ExpectedMs { get; init; }
    public uint[] Continuation { get; init; } = [];
    public int MatchedDepth { get; init; }
    public int LocalSamples { get; init; }
    public int TimingSamples { get; init; }
}

internal sealed record CombatSequenceTrace
{
    public uint[] Prefix { get; init; } = [];
    public uint Baseline { get; init; }
    public uint Suggested { get; init; }
    public uint Selected { get; init; }
    public uint Actual { get; set; }
    public string Reason { get; init; } = "observe";
    public string Result { get; set; } = "planned";
    public int AtMs { get; init; }
    public int? StepIndex { get; set; }
    public int? ActionIndex { get; init; }
    public CombatSequenceEstimate[] Estimates { get; init; } = [];
    public double? ObservedMs { get; set; }
    public bool TimingOnly { get; set; }
    public bool StateChanged { get; set; }
    public SequenceDiscovery? Discovery { get; init; }
}

// Variable-order Monte Carlo value estimates. Each cell represents an observed
// combination and its capped time to kill. No keyboard bindings or object IDs.
internal sealed class CombatSequenceModel
{
    internal const string Name = "combat-sequence-v1";
    internal const string Resource = "Wow.RogueSequences.json";
    internal const int Limit = 384;
    internal const int Horizon = 20000;
    // Identify the embedded artifact, even when a session never consults the sequence learner.
    private static readonly Lazy<string?> EmbeddedDigest=new(()=>
    {
        using var stream=typeof(CombatSequenceModel).Assembly.GetManifestResourceStream(Resource);
        if (stream==null || stream.Length>512*1024) return null;
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream));
    });
    internal static string? SeedSha256=>
#if WINDOWS
        ModelLibrary.Current?.Manifest.Files.GetValueOrDefault("Sequence") ??
#endif
        EmbeddedDigest.Value;
    internal static CombatSequenceModel LoadSeed()
    {
        using var stream = typeof(CombatSequenceModel).Assembly.GetManifestResourceStream(Resource)
            ?? throw new InvalidDataException("Missing sequence resource");
        if (stream.Length > 512 * 1024) throw new InvalidDataException("Sequence resource too large");
        using var buffer=new MemoryStream();
        stream.CopyTo(buffer);
        var seed=Read(buffer.ToArray());
        if(seed.Samples==0 || seed.Cells.Any(x=>x.Kit!="seed")) throw new InvalidDataException("Invalid sequence resource");
        return seed;
    }
    public string Version { get; init; } = Name;
    public long Samples { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public long TimingSamples { get; set; }
    public List<Cell> Cells { get; init; } = [];
    // Read-only aliases for existing character observations. Never copy cells or
    // serialize aliases. Preserve the full equipment suffix, even after a gear swap.
    private readonly Dictionary<string,string> _history = new(StringComparer.Ordinal);
    internal int ConfigureHistory(string current, IEnumerable<string> compatibleLoadouts)
    {
        _history.Clear();
        if (Cells.Count==0) return 0;
        var saved=Cells.Select(c=>c.Kit).Distinct(StringComparer.Ordinal)
            .Where(k=>k.Length>current.Length+1 && k[current.Length]=='-' &&
                !k.StartsWith(current+"-",StringComparison.Ordinal)).ToArray();
        if (saved.Length==0) return 0;
        var compatible=compatibleLoadouts.ToHashSet(StringComparer.Ordinal);
        foreach (var kit in saved)
            if (compatible.Contains(kit[..current.Length]))
                _history.Add(kit,current+kit[current.Length..]);
        return _history.Count;
    }

    internal bool MatchesKit(string saved,string current) =>
        saved==current || _history.TryGetValue(saved,out var mapped) && mapped==current;
    [JsonIgnore] public int Patterns => Cells.Count;
    public sealed class Cell
    {
        public string Kit { get; init; } = "";
        public uint[] Prefix { get; init; } = [];
        public uint Spell { get; init; }
        public uint[] Next { get; init; } = [];
        public int HP { get; init; }
        public int Max { get; init; }
        public int Energy { get; init; }
        public int Stars { get; init; }
        public int Count { get; set; }
        [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
        public int TimingCount { get; set; }
        public double Time { get; set; }
        public long Last { get; set; }
    }

    internal static CombatSequenceModel Read(byte[] source)
    {
        if (source.Length is 0 or > 512*1024) throw new InvalidDataException("Sequence size");
        var model = JsonSerializer.Deserialize<CombatSequenceModel>(source) ?? throw new InvalidDataException("Empty sequences");
        model.Validate();
        return model;
    }

    internal void Validate()
    {
        if (Version != Name || Samples is < 0 or > 1000000000000 || TimingSamples < 0 ||
            TimingSamples>Samples || Cells is not { Count: <= Limit } ||
            Cells.Any(c => c is null || c.Kit is not { Length: > 0 and <= 64 } ||
             c.Count is < 1 or > 1000000 || c.TimingCount<0 || c.TimingCount>c.Count ||
             c.Last < c.Count || c.Last > Samples || c.Spell==0 ||
             c.Max is < 0 or > 10000 || c.HP is < 0 or > 100000 || c.Energy is < 0 or > 50 ||
             c.Stars is < 0 or > 5 || c.Time is < 1 or > Horizon || !double.IsFinite(c.Time) ||
             c.Prefix is not { Length: <= 3 } || c.Next is not { Length: <= 2 } ||
             c.Prefix.Contains(0u) || c.Next.Contains(0u)) || Cells.Sum(x=>(long)x.Count)>Samples)
            throw new InvalidDataException("Invalid sequence model");
    }

    private static bool Valid(CombatStep? s) => s is { Acknowledged:not false,
        Exclusion:null, SpellId:>0, Tick:>0, Health:>0 and <=1000000, MaxHealth:>0 and <=1000000,
        Points:>=0 and <=5, Energy:>=0 and <=1000, OffsetMs:>=0 } && s.Health<=s.MaxHealth;
    private static bool Confirmed(CombatStep? s) => Valid(s) && s!.Feedback=="confirmed";
    // This is an end-to-end time observation for the issued action. It must
    // never appear in a confirmed prefix or continuation, or count as a hit.
    internal static bool TimingOnly(CombatStep[] steps,int index,long duration) =>
        index>=0 && index==steps.Length-1 && Valid(steps[index]) &&
        steps[index] is { Feedback:"kill_pending", Acknowledged:true } last &&
        duration-last.OffsetMs is >=1 and <=1000 && Fresh(steps,index);
    private static bool Consecutive(CombatStep a, CombatStep b) =>
        b.OffsetMs > a.OffsetMs && b.OffsetMs-a.OffsetMs<=8000 && unchecked(b.Tick-a.Tick) is > 0 and <= 8000 &&
        a.MaxHealth == b.MaxHealth && b.Health <= a.Health;

    // Ignore duplicated and reordered receipts in both directions. Skipping a
    // label alone would let its spell leak into the next observation's prefix.
    internal static bool Fresh(IReadOnlyList<CombatStep> steps, int index)
    {
        var current=steps[index];
        for(int i=0;i<index;i++)
            if(Confirmed(steps[i]) && (current.OffsetMs<=steps[i].OffsetMs ||
                unchecked((int)(current.Tick-steps[i].Tick))<=0)) return false;
        return true;
    }

    internal static uint[] Prefix(IReadOnlyList<CombatStep> steps, int end)
    {
        int start=end;
        while (start>0 && end-start<3 && Confirmed(steps[start-1]) && Fresh(steps,start-1) &&
            (start==steps.Count || Consecutive(steps[start-1],steps[start]))) start--;
        var result=new uint[end-start];
        for (int k=start;k<end;k++) result[k-start]=steps[k].TrainingSpell;
        return result;
    }

    internal int Learn(string kit, CombatStep[] steps, long duration)
    {
        if (kit.Length is 0 or >64 || steps.Length is 0 or >128 || duration is <=0 or >600000) return 0;
        var before=Samples;
        for (int i=0;i<steps.Length;++i)
        {
            var s=steps[i];
            bool timing=TimingOnly(steps,i,duration);
            if ((!Confirmed(s) && !timing) || s.OffsetMs>=duration || !Fresh(steps,i)) continue;
            var prefix=Prefix(steps,i);
            int next=i+1;
            while (next<steps.Length && next<=i+2 && Confirmed(steps[next]) &&
                   steps[next].OffsetMs<duration && Fresh(steps,next) && Consecutive(steps[next-1],steps[next])) ++next;
            uint[] after = new uint[next-i-1];
            for(int k=i+1;k<next;++k) after[k-i-1]=steps[k].TrainingSpell;
            int hp=(int)((s.Health-1)/10), max=(int)(s.MaxHealth/100), energy=s.Energy/20;
            var cell = Cells.Find(c=>c.Spell==s.TrainingSpell && c.Kit==kit && c.Stars==s.Points &&
                c.HP==hp && c.Max==max && c.Energy==energy && c.Prefix.AsSpan().SequenceEqual(prefix) &&
                c.Next.AsSpan().SequenceEqual(after));
            if(cell is null)
            {
                if(Cells.Count>=Limit) Cells.Remove(Cells.MinBy(x=>x.Last)!);
                Cells.Add(cell=new() { Kit=kit, Prefix=prefix, Spell=s.TrainingSpell, Next=after,
                    HP=hp, Max=max, Energy=energy, Stars=s.Points });
            }
            cell.Last=++Samples;
            cell.Count=Math.Min(1000000,cell.Count+1);
            if(timing)
            {
                TimingSamples++;
                cell.TimingCount=Math.Min(cell.Count,cell.TimingCount+1);
            }
            cell.Time+=(Math.Min(Horizon,duration-s.OffsetMs)-cell.Time)/Math.Min(32,cell.Count);
        }
        return (int)(Samples-before);
    }

    // A confirmed build -> finish transition makes "finish one point earlier"
    // a testable alternative. It supplies no estimate for that unseen action.
    // Count personal evidence only, excluding unconfirmed terminal times.
    internal SequenceDiscovery Discover(string kit, uint[] prefix, long health, long maxHealth, int energy,
        int stars, uint builder, uint finisher)
    {
        if (stars is not (2 or 3) || prefix.Length == 0 || prefix[^1] != builder ||
            builder is not (1752 or 1757) || finisher is not (2098 or 6760) || kit == "seed")
            return new(0,0,0,false);
        int builders=0, finishers=0, followups=0, adjacent=0;
        bool low=stars==3 && builder==1757 && finisher==6760 && maxHealth is >=200 and <400 &&
            health is >0 and <=48 && health<=maxHealth/5 && energy>=45;
        foreach (var c in Cells)
        {
            if (!MatchesKit(c.Kit,kit) || c.Count <= c.TimingCount) continue;
            int confirmed=c.Count-c.TimingCount;
            // Evidence at four points must not authorize a jump from three
            // to two after just one successful three-point experiment.
            if (c.Spell==finisher && c.Stars==stars+1)
            {
                finishers+=confirmed;
                if (c.Max==maxHealth/100 &&
                    c.Prefix is [..,var previous] && previous==builder) followups+=confirmed;
            }
            else if (c.Spell==builder && c.Stars==stars && c.Max==maxHealth/100 &&
                c.Prefix is [..,var previous] && previous==builder &&
                Math.Abs(c.Energy-energy/20)<=1)
            {
                long gap=c.HP-(health-1)/10;
                if (Math.Abs(gap)<=2) builders+=confirmed;
                // One bucket beyond normal matching, on the higher-health side only.
                // Next contains confirmed continuations. Never transfer a reward or prediction.
                else if (low && gap==3 && c.TimingCount==0 && c.Time>=1200 &&
                    c.Next is [6760,..]) adjacent+=confirmed;
            }
        }
        return new(builders,finishers,followups,builders>0 && finishers>=3 && followups>0)
            {AdjacentChains=adjacent};
    }

    internal CombatSequenceEstimate[] Rank(string kit,uint[] prefix,long health,long maxHealth,int energy,
        int stars,uint[] legal, CombatSequenceModel? prior=null, Func<uint,uint>? trainingLabel=null)
    {
        // Back off to shorter suffixes only when the longer match is sparse.
        // Continuation describes an observed path, never a queue of future inputs.
        var results=new List<CombatSequenceEstimate>();
        foreach(var spell in legal.Where(x=>x!=0).Distinct().Take(8))
        {
            var label = trainingLabel?.Invoke(spell) ?? spell;
            var best = new CombatSequenceEstimate { SpellId=spell };
            for (var depth=Math.Min(3,prefix.Length);depth>=0;--depth)
            {
                int samples=0, local=0, timing=0;
                double sum=0, weight=0, most=0;
                uint[] path=[];
                Accumulate(Cells,kit,false);
                if(prior is not null && local<8) Accumulate(prior.Cells,"seed",true);
                if(weight>0 && (best.ExpectedMs is null || samples>best.Samples))
                    best=new() { SpellId=spell,Samples=samples,LocalSamples=local,TimingSamples=timing,MatchedDepth=depth,
                        ExpectedMs=sum/weight,Continuation=path };
                if(samples>=3) break;

                void Accumulate(List<Cell> cells,string scope,bool seed)
                {
                    foreach(var c in cells)
                    {
                        if(c.Spell!=label || c.Stars!=stars || c.Max!=maxHealth/100 ||
                            (seed ? c.Kit!=scope : !MatchesKit(c.Kit,scope)) ||
                            c.Prefix.Length<depth || !c.Prefix.AsSpan(c.Prefix.Length-depth)
                                .SequenceEqual(prefix.AsSpan(prefix.Length-depth))) continue;
                        int hpGap=Math.Abs(c.HP-(int)((health-1)/10)), energyGap=Math.Abs(c.Energy-energy/20);
                        if (hpGap>2 || energyGap>2) continue;
                        double w=Math.Min(c.Count,32) * (seed ? .25 : 1d) / (1+hpGap*hpGap+.5*energyGap);
                        samples+=c.Count;
                        timing+=c.TimingCount;
                        if(!seed) local+=c.Count;
                        weight+=w;
                        sum+=w*c.Time;
                        if(w>most){most=w;path=c.Next;}
                    }
                }
            }
            results.Add(best);
        }
        return results.OrderBy(e=>e.ExpectedMs??double.PositiveInfinity).ToArray();
    }
}
