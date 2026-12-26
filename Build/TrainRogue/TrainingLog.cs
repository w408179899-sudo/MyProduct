using System.IO.Compression;
using System.Text.Json;
using Wow.Core.Hunting;
using Wow.Core.Skills;
using static Wow.Core.Hunting.CombatTrainingValidation;

internal sealed class TrainingIdentities
{
    internal readonly Dictionary<Guid,int> Customer=[];
    internal SequenceTrials? Trials {get;init;}
    internal BaselineOpportunities? Opportunities {get;init;}
    private readonly Dictionary<Guid,byte[]> _rogue=[];

    // Compare the inputs that affect the learners before selecting one copy.
    // Ignore diagnostic fields missing from older files and the order of the candidate set.
    internal void CheckRogue(Guid id,long end,long duration,CombatStep[] steps)
    {
        var canonical=JsonSerializer.SerializeToUtf8Bytes(new
        {
            end,duration,
            steps=steps.Select(s=>new
            {
                s.Tick,s.OffsetMs,s.Health,s.MaxHealth,s.Energy,s.Points,s.Builder,s.Finisher,
                s.SpellId,s.Acknowledged,s.Feedback,Excluded=s.Exclusion!=null,
                Candidates=s.Candidates?.Order()
            })
        });
        var signature=System.Security.Cryptography.SHA256.HashData(canonical);
        if(!_rogue.TryAdd(id,signature) && !_rogue[id].AsSpan().SequenceEqual(signature))
            throw new InvalidDataException("Conflicting training inputs for the same battle.");
    }
}

internal static class TrainingLog
{
    internal static Battle? ConvertBattle(Guid id,long end,long duration,CombatStep[] steps,bool sequences)
    {
        if (duration is <=0 or >600000 || steps.Length>128 || steps.Any(s=>s is null || s.Exclusion is not null)) return null;
        if (!sequences)
            return new(id.ToString("N"),end,RogueLearningModel.TrainingRows(steps,duration)
                .Select(s=>new Sample(s.State,s.SpellId,s.Tick,s.RemainingMs)).ToArray());
        // Filtering must never turn an earlier pending skill into the final input.
        int last=steps.Length-1;
        bool timing=CombatSequenceModel.TimingOnly(steps,last,duration);
        return new(id.ToString("N"),end,steps.Select((s,i)=>new Sample(
            new(s.Health,s.MaxHealth,s.Energy,s.Points,s.Builder,s.Finisher),s.SpellId,s.Tick,duration-s.OffsetMs,
            s.Feedback=="confirmed" && s.Acknowledged!=false && s.OffsetMs>=0,
            TimingStep: timing && i==last ? s : null,OriginalStep:i,OriginalOffset:s.OffsetMs)).ToArray());
    }

    internal static IEnumerable<Battle> Read(string path,bool sequences,TrainingIdentities identities,ClassStats? stats=null)
    {
        using var file=File.OpenRead(path);
        using var zip=new GZipStream(file,CompressionMode.Decompress,leaveOpen:true);
        int count=0;
        bool complete=false;
        string? version=null;
        long total=0;
        foreach(var line in Lines(zip))
        {
            total+=line.Length+1;
            using var doc=JsonDocument.Parse(line);
            var row=doc.RootElement;
            CheckFields(row);
            if(complete) throw new InvalidDataException("Unexpected rows after training log footer.");
            var format=row.GetProperty("Format").GetString();
            if(format is "combat-training-end-v1" or "combat-training-end-v2")
            {
                if(version!=format.Replace("-end-","-")) throw new InvalidDataException("Mismatched footer.");
                if(row.GetProperty("Count").GetInt32()!=count) throw new InvalidDataException("Training row count mismatch.");
                complete=true;
                continue;
            }
            version??=format;
            if(format!=version || format is not ("combat-training-v1" or "combat-training-v2")) throw new InvalidDataException("Unsupported training log version.");
            count++;
            var id=row.GetProperty("BattleId").GetGuid();
            long end=row.GetProperty("EndedAt").GetInt64(),duration=row.GetProperty("DurationMs").GetInt64();
            if(id==Guid.Empty || end<=0 || end>DateTimeOffset.MaxValue.ToUnixTimeMilliseconds() || duration<0) throw new InvalidDataException("Invalid battle identity or timing.");
            var role=row.GetProperty("ClassId").GetByte();
            if(role is 0 or >13) throw new InvalidDataException("Invalid class.");
            bool current=format=="combat-training-v2" && ValidateObservations(row);
            CheckIdentity(identities.Customer,id,row);
            // Keep adverse and interrupted assignments in the review before fitting filters.
            if (identities.Trials is {} trials)
            {
                if (role==4) trials.Add(id,row);
                continue;
            }
            if(current && row.GetProperty("Steps").EnumerateArray().Any(s=>
                s.GetProperty("SpellId").GetUInt32()!=0 && s.GetProperty("Acknowledged").ValueKind!=JsonValueKind.True))
                continue;
            if((stats is null && role!=4) || row.GetProperty("Outcome").GetString()!="kill" ||
               row.GetProperty("Contested").GetBoolean() || !row.GetProperty("Clean").GetBoolean() ||
               duration is <=0 or >600000) continue;
            var timeline=row.GetProperty("Timeline");
            CheckFields(timeline);
            if(timeline.GetProperty("AddedEnemy").GetBoolean() ||
                timeline.GetProperty("Exclusion").ValueKind!=JsonValueKind.Null) continue;
            var array=row.GetProperty("Steps");
            if(array.GetArrayLength()>128) throw new InvalidDataException("Too many steps.");
            foreach(var step in array.EnumerateArray())
                CheckFields(step,"Tick","OffsetMs","Health","MaxHealth","Energy","Points","Builder","Finisher",
                    "SpellId","Feedback","Candidates","Acknowledged","Exclusion");
            if(stats is not null)
            {
                stats.Add(id,role,row,array);
                continue;
            }
            var steps=array.Deserialize<CombatStep[]>()!;
            if(steps.Any(s=>s.Candidates is null || s.Feedback is null ||
                (s.Feedback is "confirmed" or "kill_pending" && !s.Candidates.Contains(s.SpellId))))
                throw new InvalidDataException("Invalid training action.");
            identities.CheckRogue(id,end,duration,steps);
            if(steps.Any(s=>s.Exclusion!=null || s.Acknowledged==false))continue;
            if(ConvertBattle(id,end,duration,steps,sequences) is {} battle)
            {
                identities.Opportunities?.Observe(id,steps,battle,duration);
                yield return battle;
            }
        }
        // GZipStream may return EOF when the trailer itself has been truncated.
        var trailer=new byte[4];
        file.Seek(-4,SeekOrigin.End);
        file.ReadExactly(trailer);
        if(!complete || System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(trailer)!=total)
            throw new InvalidDataException("Incomplete training log.");
    }

    // Compare stable training fields across overlapping customer exports. V1 lacks
    // additional diagnostics, so comparing the entire serialized row would reject valid re-exports.
    private static void CheckIdentity(Dictionary<Guid,int> identities,Guid id,JsonElement row)
    {
        var hash=new HashCode();
        // Earlier allowlists mapped several non-kill outcomes (e.g. defense_switch)
        // to "other". Only the kill/non-kill distinction controls admission.
        hash.Add(row.GetProperty("Outcome").GetString()=="kill");
        foreach(string key in new[]{"ClassId","PlayerLevel","EntryId","EndedAt","DurationMs","Contested","Clean"})
            if(row.TryGetProperty(key,out var value)) hash.Add(value.GetRawText());
        if(row.GetProperty("Clean").GetBoolean())
        {
            var timeline=row.GetProperty("Timeline");
            hash.Add(timeline.GetProperty("AddedEnemy").GetBoolean());
            hash.Add(timeline.GetProperty("Exclusion").ValueKind!=JsonValueKind.Null);
        }
        bool rogue=row.GetProperty("ClassId").GetInt32()==4;
        var steps=row.GetProperty("Steps");
        if(steps.GetArrayLength()>128) throw new InvalidDataException("Too many steps.");
        foreach(var step in steps.EnumerateArray())
        {
            foreach(string key in new[]{"Tick","OffsetMs","SpellId","Acknowledged","Feedback"})
                hash.Add(step.GetProperty(key).GetRawText());
            hash.Add(step.GetProperty("Exclusion").ValueKind!=JsonValueKind.Null);
            var candidates=step.GetProperty("Candidates");
            if(candidates.GetArrayLength()>128) throw new InvalidDataException("Too many candidates.");
            hash.Add(candidates.GetArrayLength());
            foreach(var spell in candidates.EnumerateArray().Select(c=>c.GetUInt32()).Order()) hash.Add(spell);
            if(rogue)
                foreach(string key in new[]{"Energy","Points","Health","MaxHealth","Builder","Finisher"})
                    hash.Add(step.GetProperty(key).GetRawText());
        }
        int fingerprint=hash.ToHashCode();
        if(!identities.TryAdd(id,fingerprint) && identities[id]!=fingerprint)
            throw new InvalidDataException("Conflicting battle records.");
    }

    internal static CombatStep[]? ReadStoredBattle(string source,byte[]? data,bool linked)
    {
        if(!linked) return StoredSteps(source,requireComplete:false);
        if(data is null) return null;
        using var doc=JsonDocument.Parse(data);
        var timeline=doc.RootElement;
        bool current=HasStoredObservations(timeline);
        if(!timeline.TryGetProperty("Clean",out var clean) || !clean.GetBoolean() || timeline.GetProperty("AddedEnemy").GetBoolean() ||
           timeline.GetProperty("Exclusion").ValueKind!=JsonValueKind.Null) return null;
        var steps=StoredSteps(source,current);
        if(current)
        {
            ValidateObservations(JsonSerializer.SerializeToElement(new {ClassId=4,Clean=true,Steps=steps,Timeline=timeline}));
            if(steps.Any(s=>s.SpellId!=0 && s.Acknowledged!=true)) return null;
        }
        if(steps.Any(s=>s.Acknowledged==false || s.Exclusion!=null)) return null;
        if(steps.Any(s=>s.Candidates==null || s.Feedback==null ||
            s.Feedback is ("confirmed" or "kill_pending") && !s.Candidates.Contains(s.SpellId)))
            throw new InvalidDataException("Invalid stored candidate.");
        return steps;
    }

    // Bound decompressed input before parsing a customer-supplied record.
    private static IEnumerable<ReadOnlyMemory<byte>> Lines(Stream stream)
    {
        byte[] block=new byte[32768];
        using var line=new MemoryStream();
        int read;
        long total=0;
        while((read=stream.Read(block))>0)
        {
            if((total+=read)>512L*1024*1024)throw new InvalidDataException("Split the training batch.");
            int start=0;
            while(start<read)
            {
                int end=Array.IndexOf(block,(byte)'\n',start,read-start);
                line.Write(block,start,(end<0?read:end)-start);
                if(line.Length>1024*1024)throw new InvalidDataException("Training row too large.");
                if(end<0)break;
                yield return line.GetBuffer().AsMemory(0,(int)line.Length);
                line.SetLength(0);
                start=end+1;
            }
        }
        if(line.Length!=0)throw new InvalidDataException("Truncated training row.");
    }
}
