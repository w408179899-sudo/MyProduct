using System.Text.Json;

// A descriptive report, never a policy. Keep class, level, enemy and spell separate.
internal sealed class ClassStats
{
    private readonly HashSet<Guid> seen=[];
    private readonly Dictionary<(byte Role,int Level,uint Entry,uint Spell),int> counts=[];
    internal void Add(Guid id,byte role,JsonElement row,JsonElement steps)
    {
        if (!seen.Add(id)) return;
        if (!row.TryGetProperty("PlayerLevel",out var level) || level.ValueKind==JsonValueKind.Null) return;
        int lv=level.GetInt32();
        uint entry=row.GetProperty("EntryId").GetUInt32();
        if (lv<=0 || entry==0) return;
        var ticks=new HashSet<uint>();
        if(steps.EnumerateArray().Any(s=>s.GetProperty("Exclusion").ValueKind!=JsonValueKind.Null ||
            s.GetProperty("Acknowledged").ValueKind==JsonValueKind.False)) return;
        foreach(var step in steps.EnumerateArray())
        {
            var tick=step.GetProperty("Tick").GetUInt32();
            var spell=step.GetProperty("SpellId").GetUInt32();
            var offset=step.GetProperty("OffsetMs").GetInt32();
            if(step.GetProperty("Feedback").GetString()!="confirmed" ||
                step.GetProperty("Acknowledged").ValueKind!=JsonValueKind.True || tick==0 || spell==0 ||
                offset<0 || offset>=row.GetProperty("DurationMs").GetInt64() || !ticks.Add(tick)) continue;
            if(!step.GetProperty("Candidates").EnumerateArray().Any(c=>c.GetUInt32()==spell))
                throw new InvalidDataException("Missing candidate.");
            var key=(role,lv,entry,spell);
            counts[key]=counts.GetValueOrDefault(key)+1;
        }
    }

    internal static int Run(string[] args)
    {
        if(args.Length<2) return 2;
        var stats=new ClassStats();
        var identities=new TrainingIdentities();
        try
        {
            foreach(var path in args.Skip(1))
                foreach(var _ in TrainingLog.Read(path,false,identities,stats)) {}
        }
        catch(Exception e) when(e is IOException or InvalidDataException or JsonException or InvalidOperationException
            or FormatException or KeyNotFoundException or ArgumentException or UnauthorizedAccessException or OverflowException)
        {
            Console.Error.WriteLine($"Invalid training batch ({e.GetType().Name}).");
            return 2;
        }
        Console.WriteLine(JsonSerializer.Serialize(stats.counts.OrderBy(x=>x.Key).Select(x=>new {
            ClassId=x.Key.Role, PlayerLevel=x.Key.Level, EntryId=x.Key.Entry, SpellId=x.Key.Spell, Confirmed=x.Value })));
        return stats.counts.Count==0 ? 1 : 0;
    }
}
