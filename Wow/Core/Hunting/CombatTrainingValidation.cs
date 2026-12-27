using System.Text.Json;

namespace Wow.Core.Hunting;

// The exporter and offline trainer must agree before either replaces an existing file.
internal static class CombatTrainingValidation
{
    internal static double? PercentOfMaximum(long? amount,long? maximum) =>
        amount is long value && maximum is >0 ? Math.Round(100d*value/maximum.Value,6) : null;

    internal static int? KnownRank(uint id) => id switch {1752 or 2098 => 1, 1757 or 6760 => 2, _ => null};

    private static void CheckRank(JsonElement item,string idField)
    {
        // Older exports and spells outside the known table may have no rank.
        if(!item.TryGetProperty("Rank",out var rank) || rank.ValueKind==JsonValueKind.Null) return;
        var value=rank.GetInt32();
        if(value<=0 || KnownRank(item.GetProperty(idField).GetUInt32()) is int expected && expected!=value)
            throw new InvalidDataException("Invalid skill rank.");
    }

    internal static CombatStep[] StoredSteps(string source, bool requireComplete)
    {
        using var doc=JsonDocument.Parse(source);
        var rows=doc.RootElement;
        if(rows.GetArrayLength()>128) throw new InvalidDataException("Too many combat steps.");
        foreach(var s in rows.EnumerateArray())
        {
            CheckFields(s,"Tick","OffsetMs","Health","MaxHealth","Energy","Points","SpellId","Feedback");
            if(requireComplete)
                CheckFields(s,"Acknowledged","Exclusion","Builder","Finisher","Candidates","PlayerHealth",
                    "AfterHealth","MaxEnergy","AfterPoints","AfterEnergy");
        }
        return rows.Deserialize<CombatStep[]>() ?? throw new InvalidDataException("Invalid combat steps.");
    }

    internal static void CheckFields(JsonElement element,params string[] required)
    {
        var names=new HashSet<string>(StringComparer.Ordinal);
        foreach(var property in element.EnumerateObject())
            if(!names.Add(property.Name)) throw new InvalidDataException("Duplicate field.");
        if(!names.IsSupersetOf(required)) throw new InvalidDataException("Missing training field.");
    }

    internal static bool HasStoredObservations(JsonElement timeline)
    {
        CheckFields(timeline);
        if(timeline.TryGetProperty("ObservationVersion",out var version) && version.ValueKind!=JsonValueKind.Null)
        {
            if(version.GetInt32()!=2) throw new InvalidDataException("Unsupported observation version.");
            CheckFields(timeline,"Clean","AddedEnemy","Exclusion","Observations","Effects");
            return true;
        }
        // Early cycle summaries had no eligibility fields and are never trainable.
        if(timeline.TryGetProperty("Clean",out var clean) && clean.GetBoolean())
            CheckFields(timeline,"AddedEnemy","Exclusion");
        foreach(var name in new[]{"Observations","Effects"})
            if(timeline.TryGetProperty(name,out var list) && list.GetArrayLength()!=0)
                throw new InvalidDataException("Missing observation version.");
        return false;
    }

    internal static bool ValidateObservations(JsonElement row,JsonElement? storedTimeline=null)
    {
        var timeline=storedTimeline ?? row.GetProperty("Timeline");
        if(timeline.ValueKind==JsonValueKind.Null) return false;
        CheckFields(timeline,"ObservationVersion","Observations","Effects");
        var version=timeline.GetProperty("ObservationVersion");
        var actions=timeline.GetProperty("Observations");
        var effects=timeline.GetProperty("Effects");
        var steps=row.GetProperty("Steps");
        if(timeline.TryGetProperty("Skills",out var skills))
            foreach(var skill in skills.EnumerateArray())
            {
                CheckFields(skill,"Id");
                CheckRank(skill,"Id");
            }
        foreach(var step in steps.EnumerateArray()) CheckRank(step,"SpellId");
        if(version.ValueKind==JsonValueKind.Null && actions.GetArrayLength()==0 && effects.GetArrayLength()==0) return false;
        if(version.GetInt32()!=2 || steps.GetArrayLength()>128 || actions.GetArrayLength()!=steps.GetArrayLength() ||
            effects.GetArrayLength()>24) throw new InvalidDataException("Inconsistent observation count.");
        foreach(var sample in effects.EnumerateArray())
        {
            CheckFields(sample,"Tick","Player","Target");
            foreach(var side in new[]{"Player","Target"})
            {
                var list=sample.GetProperty(side);
                if(list.ValueKind==JsonValueKind.Null) continue;
                if(list.GetArrayLength()>64) throw new InvalidDataException("Invalid aura count.");
                foreach(var effect in list.EnumerateArray())
                {
                    CheckFields(effect,"SpellId","Harmful","RemainingMs");
                    var remaining=effect.GetProperty("RemainingMs");
                    if(remaining.ValueKind!=JsonValueKind.Null && remaining.GetUInt32() is 0 or >int.MaxValue)
                        throw new InvalidDataException("Invalid aura duration.");
                    if(effect.GetProperty("SpellId").GetUInt32()==0 ||
                        effect.GetProperty("Harmful").ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                        throw new InvalidDataException("Invalid aura.");
                }
            }
        }
        int i=0;
        bool rogue=row.GetProperty("ClassId").GetByte()==4;
        foreach(var a in actions.EnumerateArray())
        {
            CheckFields(a,"Before","After","StepIndex","SpellDamage","DamageSource","ReadySpells");
            var step=steps[i];
            bool grouped=a.TryGetProperty("SkillGroup",out var group);
            if (grouped && (rogue || group.ValueKind!=JsonValueKind.String ||
                group.GetString() is not {Length:16} token || !token.All(char.IsAsciiHexDigitUpper)) ||
                a.TryGetProperty("RecentSkillLossPercent",out var recent) &&
                    (!grouped || recent.ValueKind!=JsonValueKind.Number || recent.GetDouble() is not (>0 and <=100)) ||
                a.TryGetProperty("DelayedCast",out var delayed) &&
                    delayed.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new InvalidDataException("Invalid skill loss forecast.");
            if (a.TryGetProperty("RecentLoss",out var forecast))
            {
                CheckFields(forecast,"BuilderPercent","FinisherPercent");
                var build=forecast.GetProperty("BuilderPercent");
                var finish=forecast.GetProperty("FinisherPercent");
                static bool Valid(JsonElement p) => p.ValueKind==JsonValueKind.Null ||
                    p.ValueKind==JsonValueKind.Number && p.GetDouble() is >0 and <=100;
                if (!rogue || !Valid(build) || !Valid(finish) ||
                    build.ValueKind==JsonValueKind.Null && finish.ValueKind==JsonValueKind.Null ||
                    finish.ValueKind!=JsonValueKind.Null && step.GetProperty("Points").GetInt32()<=0)
                    throw new InvalidDataException("Invalid recent health loss forecast.");
            }
            CheckFields(step,"Tick","SpellId","Acknowledged","Feedback","PlayerHealth","AfterHealth",
                "AfterEnergy","AfterPoints","Energy","Points","MaxEnergy","Health","MaxHealth");
            var before=a.GetProperty("Before");
            var after=a.GetProperty("After");
            var tick=before.GetProperty("Tick").GetUInt32();
            if(a.GetProperty("StepIndex").GetInt32()!=i++ || tick!=step.GetProperty("Tick").GetUInt32() ||
               a.GetProperty("ReadySpells").GetArrayLength()>96 ||
               a.GetProperty("SpellDamage").ValueKind!=JsonValueKind.Null ||
               a.GetProperty("DamageSource").GetString()!="unknown")
                throw new InvalidDataException("Invalid action identity or attribution.");
            var ready=new HashSet<uint>();
            foreach(var spell in a.GetProperty("ReadySpells").EnumerateArray())
            {
                var id=spell.GetUInt32();
                if(id==0 || !ready.Add(id)) throw new InvalidDataException("Invalid ready spell.");
            }
            uint lastInput=tick;
            bool stamped=a.TryGetProperty("SubmittedSpellId",out var submitted) && submitted.ValueKind!=JsonValueKind.Null;
            if(!stamped && (a.TryGetProperty("RetryCount",out var retries) && retries.ValueKind!=JsonValueKind.Null ||
                a.TryGetProperty("LastRetryTick",out var retried) && retried.ValueKind!=JsonValueKind.Null ||
                a.TryGetProperty("UnacknowledgedRetries",out var failures) && failures.GetInt32()!=0))
                throw new InvalidDataException("Missing retry identity.");
            if(stamped)
            {
                int count=a.GetProperty("RetryCount").GetInt32();
                int failed=a.GetProperty("UnacknowledgedRetries").GetInt32();
                var last=a.GetProperty("LastRetryTick");
                if(submitted.GetUInt32()!=step.GetProperty("SpellId").GetUInt32() ||
                    count is <0 or >99 || failed<0 || failed>count ||
                    (count==0 && last.ValueKind!=JsonValueKind.Null) ||
                    (count>0 && submitted.GetUInt32()==0) ||
                    (row.GetProperty("Clean").GetBoolean() && (failed>0 || count>0 && last.ValueKind==JsonValueKind.Null)))
                    throw new InvalidDataException("Inconsistent input receipts.");
                if(last.ValueKind!=JsonValueKind.Null)
                {
                    lastInput=last.GetUInt32();
                    if(unchecked((int)(lastInput-tick))<0)
                        throw new InvalidDataException("Reordered retry.");
                }
            }
            ValidateFrame(before);
            bool hasAfter=after.ValueKind!=JsonValueKind.Null;
            bool validRogue=rogue && row.GetProperty("Clean").GetBoolean();
            if(hasAfter) ValidateFrame(after);
            if(hasAfter != (step.GetProperty("Feedback").GetString() is "confirmed" or "no_effect" or "interrupted"))
                throw new InvalidDataException("Feedback frame mismatch.");
            Match(step,"PlayerHealth",Number(before,"PlayerHealth"));
            Match(step,"Health",Number(before,"TargetHealth") ?? (rogue ? 0L : null));
            Match(step,"MaxHealth",Number(before,"MaxTargetHealth") ?? (rogue ? 0L : null));
            Match(step,"AfterHealth",Number(after,"TargetHealth"));
            var power=before.GetProperty("Power");
            var next=hasAfter ? after.GetProperty("Power") : default;
            if(validRogue && (Number(power,"Type")!=3 || Number(before,"ComboPoints") is not (>=0 and <=5)))
                throw new InvalidDataException("Missing rogue state.");
            if(!rogue || validRogue)
            {
                Match(step,"Energy",rogue ? Number(power,"Current") : null);
                Match(step,"MaxEnergy",rogue ? Number(power,"Maximum") : null);
                Match(step,"Points",rogue ? Number(before,"ComboPoints") : null);
                Match(step,"AfterPoints",rogue ? Number(after,"ComboPoints") : null);
                Match(step,"AfterEnergy",rogue && Number(after,"ComboPoints")!=null ? Number(next,"Current") : null);
            }
            var loss=Delta(before,after,"TargetHealth","MaxTargetHealth");
            Match(a,"TargetHealthLoss",loss);
            // Earlier V2 files omit both percentages. Check stored values before
            // deserialization can replace them with newly computed properties.
            if(a.TryGetProperty("TargetHealthLossPercent",out var percent) ||
                a.TryGetProperty("SpellDamagePercent",out _))
            {
                var expected=PercentOfMaximum(loss,Number(before,"MaxTargetHealth"));
                if(!a.TryGetProperty("SpellDamagePercent",out var damage) || damage.ValueKind!=JsonValueKind.Null ||
                    (expected.HasValue ? percent.ValueKind!=JsonValueKind.Number || percent.GetDouble()!=expected.Value
                                       : percent.ValueKind!=JsonValueKind.Null))
                    throw new InvalidDataException("Inconsistent target health percentages.");
            }
            Match(a,"PlayerHealthLoss",Delta(before,after,"PlayerHealth","MaxPlayerHealth"));
            Match(a,"NetPowerSpent",Number(power,"Type")==Number(next,"Type") ?
                Delta(power,next,"Current","Maximum") : null);
            if(!hasAfter) continue;
            if(unchecked((int)(after.GetProperty("Tick").GetUInt32()-lastInput))<=0)
                throw new InvalidDataException("Stale feedback.");
        }
        return true;

        static long? Number(JsonElement obj,string name)
        {
            if(obj.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return null;
            var v=obj.GetProperty(name);
            return v.ValueKind==JsonValueKind.Null ? null : v.GetInt64();
        }
        static long? Delta(JsonElement before,JsonElement after,string field,string maximum) =>
            Number(before,maximum)==Number(after,maximum) ? Number(before,field)-Number(after,field) : null;
        static void Match(JsonElement obj,string name,long? expected)
        {
            if(Number(obj,name)!=expected) throw new InvalidDataException($"Inconsistent training field: {name}.");
        }
        void ValidateFrame(JsonElement frame)
        {
            if(frame.TryGetProperty("TargetAspect",out var aspect) &&
                (aspect.ValueKind!=JsonValueKind.Number || !aspect.TryGetSingle(out var degrees) || degrees is not (>=0 and <=180)))
                throw new InvalidDataException("Invalid target angle.");
            CheckFields(frame,"PlayerHealth","MaxPlayerHealth","TargetHealth","MaxTargetHealth","Power","EffectsIndex");
            foreach(var field in new[]{"PlayerHealth","TargetHealth"})
            {
                var hp=frame.GetProperty(field);
                var maxHp=frame.GetProperty("Max"+field);
                if(hp.ValueKind==JsonValueKind.Null && maxHp.ValueKind==JsonValueKind.Null) continue;
                if(hp.GetInt64()<0 || maxHp.GetInt64()<=0 || hp.GetInt64()>maxHp.GetInt64())
                    throw new InvalidDataException("Invalid health.");
            }
            var index=frame.GetProperty("EffectsIndex");
            if(index.ValueKind!=JsonValueKind.Null)
            {
                int n=index.GetInt32();
                if(n<0 || n>=effects.GetArrayLength() ||
                    unchecked(frame.GetProperty("Tick").GetUInt32()-effects[n].GetProperty("Tick").GetUInt32())>2000)
                    throw new InvalidDataException("Invalid aura reference.");
            }
            var power=frame.GetProperty("Power");
            if(power.ValueKind!=JsonValueKind.Null)
            {
                CheckFields(power,"Type","Current","Maximum");
                var current=power.GetProperty("Current").GetInt64();
                var max=power.GetProperty("Maximum").GetInt64();
                if(power.GetProperty("Type").GetByte()>=30 || current<0 || current>max || max<=0)
                    throw new InvalidDataException("Invalid resource.");
            }
        }
    }

}
