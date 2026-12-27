using System.Text.Json;
using Microsoft.Data.Sqlite;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Skills;
using Wow.Infrastructure.Diagnostics;
using Wow.Infrastructure.Paths;

namespace Wow.Tests;

internal static class CombatStoreTests
{
    internal static async Task RunAsync()
    {
        var root = Directory.CreateTempSubdirectory("combat-store-");
        try
        {
            var db = Path.Combine(root.FullName, "combat-learning.db");
            var log = new InMemoryAppLogger();
            await using (var empty = new CombatLearningStore(root.FullName, log)) { }
            Check(!File.Exists(db), "空会话不应打开数据库");

            var step = new CombatStep(58, 72, 70, 250, 51, 2, 1757, 6760, 1757, 6760, 6760, "learned_finish", "confirmed")
            {
                Candidates = [1757, 6760], Distance = 2.35, AfterHealth = 12, AfterPoints = 0,
                AfterEnergy = 16, FeedbackMs = 186, Prediction = "supported", Intervened = true
            };
            var sample = new CombatRecord(Guid.NewGuid(), DateTimeOffset.UtcNow, 4, 13, 728, 12, 250,
                2470, "kill", false, [step]);
            await LargeTimelineAsync(Path.Combine(root.FullName,"large"),sample);
            await CheckpointsAsync(Path.Combine(root.FullName, "checkpoints"), sample);
            await LongTermAsync(Path.Combine(root.FullName, "long-term"), sample);
            await ResumeAsync(Path.Combine(root.FullName, "resume"), sample);
            var one = new CombatLearningStore(root.FullName, log);
            var two = new CombatLearningStore(root.FullName, log);
            one.Enqueue(sample);
            two.Enqueue(sample);
            two.Enqueue(sample with { BattleId = Guid.NewGuid(), ClassId = 3, MaxHealth = 270 });
            one.Enqueue(sample with { BattleId = Guid.NewGuid(), TargetLevel = 13, MaxHealth = 300 });
            two.Enqueue(sample with { BattleId = Guid.NewGuid(), Contested = true });
            one.Enqueue(sample with { BattleId = Guid.NewGuid(), Outcome = "abandoned" });
            one.Enqueue(sample with { BattleId = Guid.NewGuid(), TargetLevel = null, EntryId = 0 });
            await Task.WhenAll(one.DisposeAsync().AsTask(), two.DisposeAsync().AsTask());
            await one.DisposeAsync();
            one.Enqueue(sample with { BattleId = Guid.NewGuid() });
            Check(log.Entries.All(e => e.Level == "info"), "并发写入出现错误");

            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = db, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString());
            connection.Open();
            using var cmd = connection.CreateCommand();
            long Count(string sql)
            {
                cmd.CommandText = sql;
                return (long)cmd.ExecuteScalar()!;
            }
            Check(Count("SELECT COUNT(*) FROM Battles") == 6, "重复提交应幂等，且保留无法训练的原始战斗");
            Check(Count("SELECT COUNT(*) FROM MonsterProfiles") == 2, "未知怪物不归档，同种不同等级应分开");
            Check(Count("""
                SELECT Samples FROM MonsterProfiles WHERE EntryId=728 AND TargetLevel=12
                AND MinHealth=250 AND MaxHealth=270 AND HealthSum=520
                """) == 2, "争抢、放弃、重复结束均不得计入怪物画像");
            cmd.CommandText = "SELECT Steps FROM Battles WHERE BattleId=$id";
            cmd.Parameters.AddWithValue("$id", sample.BattleId.ToString("N"));
            var json = (string)cmd.ExecuteScalar()!;
            using var document = JsonDocument.Parse(json);
            var fields = document.RootElement[0];
            Check(fields.GetProperty("SpellId").GetInt32() == 6760 && fields.GetProperty("Intervened").GetBoolean()
                && fields.GetProperty("FeedbackMs").GetInt32() == 186 && fields.GetProperty("Prediction").GetString() == "supported"
                && fields.GetProperty("AfterPoints").GetInt32() == 0, "离线训练器依赖未改名的步骤字段");
            var stored = JsonSerializer.Deserialize<CombatStep[]>(json)!.Single();
            Check(stored.Candidates.SequenceEqual(step.Candidates) && stored with { Candidates = step.Candidates } == step,
                "样本未完整保存候选动作、建议、实发与确认");
            cmd.CommandText = "UPDATE Battles SET EndedAt=0";
            cmd.ExecuteNonQuery();
            await using (var next = new CombatLearningStore(root.FullName, log))
            {
                next.Enqueue(sample with { BattleId = Guid.NewGuid(), EndedAt = DateTimeOffset.UtcNow.AddDays(-8) });
                next.Enqueue(sample with { BattleId = Guid.NewGuid(), Outcome = "death" });
            }
            Check(Count("SELECT COUNT(*) FROM Battles") == 1 &&
                Count("SELECT SUM(Samples) FROM MonsterProfiles") == 3, "过期样本应清理，汇总数据应保留");

            var blocked = Path.Combine(root.FullName, "not-a-directory");
            File.WriteAllText(blocked, "occupied");
            var logs = Path.Combine(root.FullName, "logs");
            using (var file = new FileAppLogger(logs))
            {
                await using (var fault = new CombatLearningStore(blocked, file)) fault.Enqueue(sample);
                await using var recovered = new CombatLearningStore(root.FullName, file);
                recovered.Enqueue(sample with { BattleId = Guid.NewGuid(), Steps = [step with { Distance = double.NaN }] });
                for (var i = 0; i < 2; i++)
                    file.Info("combat.learning.decision", new Dictionary<string, object?>
                    {
                        ["spellId"] = step.SpellId, ["intervened"] = step.Intervened, ["reason"] = step.Prediction,
                        ["finishMs"] = 325.5
                    });
            }
            var lines = File.ReadLines(Path.Combine(logs, "latest.log")).Select(FileLogCodec.Parse).ToArray();
            Check(lines.Count(e => e.EventName == "combat.learning.store_failed" && e.Level == "warn") == 1 &&
                lines.Any(e => e.EventName == "combat.learning.store_ready") &&
                lines.Any(e => e.EventName == "combat.learning.store_closed" && e.Fields["written"]?.ToString() == "1"),
                "写入失败和恢复必须可诊断，可选距离异常不得丢弃整批样本");
            Check(lines.Count(e => e.EventName == "combat.learning.decision" &&
                e.Fields["intervened"] is JsonElement { ValueKind: JsonValueKind.True } &&
                e.Fields["finishMs"] is JsonElement ms && ms.GetDouble() == 325.5 &&
                e.Fields["reason"]?.ToString() == "supported") == 2, "R1 日志压缩不应丢失学习决策");

            var burst = new InMemoryAppLogger();
            await using (var queue = new CombatLearningStore(root.FullName, burst))
            {
                using var held = connection.BeginTransaction(deferred: false);
                for (var i = 0; i < 180; ++i) queue.Enqueue(sample with { BattleId = Guid.NewGuid() });
                held.Rollback();
            }
            var totals = burst.Entries.Single(e => e.EventName == "combat.learning.store_closed");
            Check(totals.Level == "warn" && totals.Fields["dropped"] is int dropped && dropped > 0 &&
                totals.Fields["written"] is int written && written > 0 && written + dropped == 180,
                "数据库持锁时队列应有界，结束时输出成功和丢弃数量");
        }
        finally { root.Delete(true); }
    }

    private static async Task ResumeAsync(string folder, CombatRecord record)
    {
        var log = new InMemoryAppLogger();
        var account = Guid.NewGuid();
        var player = Guid.NewGuid();
        var baseline = RogueLearningModel.Load();
        var db = Path.Combine(folder, "combat-learning.db");
        await using (var first = new CombatLearningStore(folder, log))
        {
            var prior = first.Resume(account, player);
            Check(prior.Model?.Samples == baseline.Samples && !File.Exists(db), "新角色必须使用内嵌模型");
            Check(prior.Key is { Length: 64 } && first.Resume(Guid.Empty, player).Key is null, "空身份不得绑定历史");
            var battle = record with { HistoryKey = prior.Key };
            first.Enqueue(battle);
            first.Enqueue(battle);
            first.Enqueue(battle with { BattleId = Guid.NewGuid(), Contested = true });
            first.Enqueue(battle with { BattleId = Guid.NewGuid(), Outcome = "interrupted" });
            first.Enqueue(battle with { BattleId = Guid.NewGuid(), ClassId = 3 });
            first.Enqueue(record with { BattleId = Guid.NewGuid() });
        }
        await using var next = new CombatLearningStore(folder, log);
        Check(next.Resume(account, player).Model?.Samples == baseline.Samples + 1 &&
            next.Resume(account, player).Model?.Samples == baseline.Samples + 1, "每次恢复只合入一次本角色的合格动作");
        Check(next.Resume(Guid.NewGuid(), player).Model?.Samples == baseline.Samples &&
            next.Resume(account, Guid.NewGuid()).Model?.Samples == baseline.Samples, "不同账号或角色混用历史");
        using var dbConnection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = db, Pooling = false }.ToString());
        dbConnection.Open();
        using var cmd = dbConnection.CreateCommand();
        cmd.CommandText = "UPDATE Battles SET EndedAt=0";
        cmd.ExecuteNonQuery();
        Check(next.Resume(account, player).Model?.Samples == baseline.Samples, "过期历史被训练");
        cmd.CommandText = "UPDATE Battles SET EndedAt=$now,Steps='['";
        cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        cmd.ExecuteNonQuery();
        Check(next.Resume(account, player).Model?.Samples == baseline.Samples, "损坏记录不能影响基础模型");
    }

    private static async Task LargeTimelineAsync(string folder, CombatRecord sample)
    {
        var log=new InMemoryAppLogger();
        var key=CombatLearningStore.Profile(Guid.NewGuid(),Guid.NewGuid(),4,CombatProgress.BaselineVersion)!;
        var timeline=new BattleTimeline { ObservationVersion=2, Clean=true };
        var skills=Enumerable.Range(100000,94).Select(n=>(uint)n).Append(1757u).Append(6760u).ToArray();
        var effects=Enumerable.Range(100000,64).Select(n=>new CombatAura((uint)n,true,123456)).ToArray();
        for(uint i=0;i<24;i++) timeline.Effects.Add(new(1000+i*1500,effects,effects));
        var steps=new List<CombatStep>();
        for(int i=0;i<128;i++)
        {
            uint tick=(uint)(1000+i*1500);
            var before=new TrainingFrame(tick,320,350,70,250,new(3,51,100),2,0,0,false,2.35,i<24 ? i:null) {TargetAspect=i==0 ? 165 : null};
            timeline.Observations.Add(new(i,before,skills,null) {SubmittedSpellId=6760,RetryCount=0,
                After=before with {Tick=tick+186,TargetHealth=12,ComboPoints=0,Power=new(3,16,100)}});
            timeline.Sequences.Add(new() {StepIndex=i,Actual=6760,Estimates=skills.Take(24)
                .Select(id=>new CombatSequenceEstimate{SpellId=id,Continuation=[1757,6760],ExpectedMs=2000}).ToArray()});
            steps.Add(sample.Steps[0] with {Tick=tick,OffsetMs=i*1500,PlayerHealth=320,MaxEnergy=100,Acknowledged=true});
        }
        var bytes=JsonSerializer.SerializeToUtf8Bytes(timeline);
        Check(bytes.Length>512*1024,"exercise oversized timeline");
        await using(var store=new CombatLearningStore(folder,log))
            store.Enqueue(sample with {ProfileKey=key,ProfileVersion=CombatProgress.BaselineVersion,
                Timeline=bytes,Steps=steps.ToArray(),DurationMs=195000});
        await using var reader=new CombatLearningStore(folder,log);
        var path=Path.Combine(folder,"large.jsonl.gz");
        Check(reader.ExportTraining(key,path)==1,"large timeline export");
        var original=File.ReadAllBytes(path);
        using var input=new StreamReader(new System.IO.Compression.GZipStream(new MemoryStream(original),
            System.IO.Compression.CompressionMode.Decompress));
        using var doc=JsonDocument.Parse(input.ReadLine()!);
        var saved=doc.RootElement.GetProperty("Timeline");
        Check(saved.ValueKind==JsonValueKind.Object && saved.GetProperty("Observations").GetArrayLength()==128 &&
            saved.GetProperty("Observations")[0].GetProperty("Before").GetProperty("TargetAspect").GetSingle()==165 &&
            !saved.GetProperty("Observations")[1].GetProperty("Before").TryGetProperty("TargetAspect",out _) &&
            saved.GetProperty("Effects").GetArrayLength()==24 && saved.GetProperty("Sequences").GetArrayLength()==128 &&
            doc.RootElement.GetProperty("Clean").GetBoolean(),"large battle discarded training details");
        using var db=new SqliteConnection(new SqliteConnectionStringBuilder{
            DataSource=Path.Combine(folder,"combat-learning.db"),Pooling=false}.ToString());
        db.Open();
        using var cmd=db.CreateCommand();
        cmd.Parameters.AddWithValue("$original",bytes);
        foreach(var field in new[]{"AddedEnemy","Exclusion","Observations[0].StepIndex",
            "Observations[0].UnacknowledgedRetries","Observations[0].Before.EffectsIndex",
            "Observations[0].TargetHealthLoss","Observations[0].TargetHealthLossPercent",
            "Observations[0].SpellDamagePercent"})
        {
            cmd.CommandText=$"UPDATE CombatTimeline SET Data=CAST(json_remove(CAST($original AS TEXT),'$.{field}') AS BLOB)";
            Check(cmd.ExecuteNonQuery()==1,"timeline fixture");
            bool failed=false;
            try { reader.ExportTraining(key,path); }
            catch(InvalidDataException) { failed=true; }
            Check(failed && original.SequenceEqual(File.ReadAllBytes(path)) &&
                !Directory.EnumerateFiles(folder,"*.tmp").Any(),"accepted incomplete timeline: "+field);
        }
        foreach(var field in new[]{"TargetHealthLossPercent","SpellDamagePercent"})
        {
            cmd.CommandText=$"UPDATE CombatTimeline SET Data=CAST(json_set(CAST($original AS TEXT),'$.Observations[0].{field}',1) AS BLOB)";
            Check(cmd.ExecuteNonQuery()==1,"corrupt stored percentage");
            bool failed=false;
            try { reader.ExportTraining(key,path); }
            catch(InvalidDataException) { failed=true; }
            Check(failed && original.SequenceEqual(File.ReadAllBytes(path)) &&
                !Directory.EnumerateFiles(folder,"*.tmp").Any(),"export masked inconsistent "+field);
        }
        cmd.CommandText="UPDATE CombatTimeline SET Data=CAST(json_set(CAST($original AS TEXT),'$.Observations[0].Before.TargetAspect',181) AS BLOB)";
        Check(cmd.ExecuteNonQuery()==1,"corrupt relative angle");
        var badAngle=false;
        try { reader.ExportTraining(key,path); }
        catch(InvalidDataException) { badAngle=true; }
        Check(badAngle && original.SequenceEqual(File.ReadAllBytes(path)),"invalid angle replaced prior export");
        cmd.CommandText="UPDATE CombatTimeline SET Data=$original";
        Check(cmd.ExecuteNonQuery()==1,"restore timeline");
        cmd.Parameters.Clear();
        foreach(var invalid in new[]{"json_set(Steps,'$[0].Points',4)","json_remove(Steps,'$[0].Points')","'['"})
        {
            cmd.CommandText="UPDATE Battles SET Steps="+invalid;
            Check(cmd.ExecuteNonQuery()==1,"corruption fixture");
            bool failed=false;
            try { reader.ExportTraining(key,path); }
            catch(InvalidDataException) { failed=true; }
            Check(failed && original.SequenceEqual(File.ReadAllBytes(path)) &&
                !Directory.EnumerateFiles(folder,"*.tmp").Any(),"damaged source overwrote previous export");
        }
    }

    private static async Task CheckpointsAsync(string folder, CombatRecord record)
    {
        const string version = "policy-3";
        var log = new InMemoryAppLogger();
        var account = Guid.NewGuid();
        var player = Guid.NewGuid();
        var other = Guid.NewGuid();
        var key = CombatLearningStore.Profile(account, player, 4, version)!;
        var otherKey = CombatLearningStore.Profile(account, other, 4, version)!;
        Check(key.Length == 64 && key != otherKey && key != CombatLearningStore.Profile(other, player, 4, version) &&
            key != CombatLearningStore.Profile(account, player, 3, version) &&
            key != CombatLearningStore.Profile(account, player, 4, "changed") &&
            CombatLearningStore.Profile(Guid.Empty, player, 4, version) is null &&
            CombatLearningStore.Profile(account, Guid.Empty, 4, version) is null, "角色、账号、职业及版本必须分区");
        var db = Path.Combine(folder, "combat-learning.db");
        CombatLearningStore Open() => new(folder, log);
        var model = RogueLearningModel.Load();
        var initial = model.Samples;
        string? history;
        await using (var legacy = Open())
        {
            Check(legacy.Restore(key) == (0L, null) && !legacy.Frozen(key) &&
                legacy.Profiles(account).Count == 0 && !File.Exists(db), "首次只读检查不得创建数据库");
            history = legacy.Resume(account, player).Key;
            legacy.Enqueue(record with { HistoryKey = history });
        }
        byte[] Advance()
        {
            foreach (var row in RogueLearningModel.TrainingRows(record.Steps, record.DurationMs))
                model.Observe(row.State, row.SpellId, row.RemainingMs);
            using var output = new MemoryStream();
            model.Save(output);
            return output.ToArray();
        }
        CombatRecord Save(long revision, int value) => record with
        {
            BattleId = Guid.NewGuid(), ProfileKey = key, ProfileVersion = version, HistoryKey = history,
            EvolutionState = [(byte)value], ProfileRevision = revision,
            Timeline = JsonSerializer.SerializeToUtf8Bytes(new { call = value })
        };
        await using (var first = Open())
        {
            model = first.Resume(account, player).Model!;
            Check(model.Samples == initial + 1, "迁移前应吸收旧版七天内的训练记录");
            var battle = Save(1, 11) with { RogueCheckpoint = Advance() };
            first.Enqueue(battle);
            first.Enqueue(battle);
            first.Enqueue(Save(1, 77) with { ProfileKey = otherKey, HistoryKey = null });
        }
        await using var admin = Open();
        Check(admin.Profiles(account).Count == 2 && admin.Profiles(other).Count == 0, "管理列表只能看到本账号");
        var status = admin.Profiles(account).Single(x => x.Key == key);
        Check(status is { Revision: 1, ClassId: 4, Version: version, Battles: 1, Kills: 1, State: [11] } &&
            JsonSerializer.Deserialize<JsonElement>(status.LatestTimeline!).GetProperty("call").GetInt32() == 11,
            "重复战斗只提交一次，时间线应可读");
        Check(admin.Resume(account, player).Model?.Samples == initial + 2, "存档与旧历史重复训练");
        await using (var stale = Open())
        {
            Check(stale.Restore(key) is (1, [11]), "未恢复初始检查点");
            await using (var winner = Open())
            {
                Check(winner.Restore(key) is (1, [11]), "第二进程恢复错误");
                winner.Enqueue(Save(2, 12) with { RogueCheckpoint = Advance() });
                winner.Enqueue(Save(3, 13) with { Contested = true, RogueCheckpoint = Advance() });
                winner.Enqueue(Save(4, 14) with { EvolutionState = [] });
            }
            stale.Enqueue(Save(2, 99));
            stale.Enqueue(Save(8, 98));
        }
        using (var verify=new SqliteConnection(new SqliteConnectionStringBuilder {DataSource=db,Pooling=false}.ToString()))
        {
            verify.Open();
            using var count=verify.CreateCommand();
            // One unprofiled legacy battle is intentional. The losing writer and
            // the empty checkpoint must not leave extra trainable rows behind.
            count.CommandText="SELECT COUNT(*) FROM Battles b LEFT JOIN CombatTimeline t ON b.BattleId=t.BattleId WHERE t.BattleId IS NULL";
            Check((long)count.ExecuteScalar()! == 1,"rejected profile left orphan battles");
            count.CommandText="SELECT Samples FROM MonsterProfiles WHERE EntryId=728 AND TargetLevel=12";
            Check((long)count.ExecuteScalar()! == 4,"rejected profile polluted shared monster observations");
        }
        Check(admin.Restore(key) is (3, [13]) && admin.Resume(account, player).Model?.Samples == initial + 3,
            "旧进程、空载荷、争抢样本不得覆盖有效模型");
        var export = admin.Export(key);
        Check(export != null && !export.Contains(key) && !export.Contains(history!) &&
            !export.Contains(account.ToString("N")) && !export.Contains(player.ToString("N")), "导出泄露角色身份");
        using var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = db, Pooling = false }.ToString());
        conn.Open();
        using var sql = conn.CreateCommand();
        sql.CommandText = "UPDATE Battles SET EndedAt=0; UPDATE RogueHistory SET EndedAt=0; UPDATE CombatTimeline SET EndedAt=0;";
        sql.ExecuteNonQuery();
        await using (var purge = Open()) purge.Enqueue(record with { BattleId = Guid.NewGuid() });
        Check(admin.Resume(account, player).Model?.Samples == initial + 3 &&
            admin.Profiles(account).Single(x => x.Key == key).LatestTimeline is null, "明细过期后存档必须仍可恢复");
        sql.CommandText = "UPDATE CombatProfiles SET State=NULL WHERE Scope=$scope";
        sql.Parameters.AddWithValue("$scope", key);
        sql.ExecuteNonQuery();
        Check(admin.Restore(key) is (3, [12]), "最新存档损坏必须回退且保持修订号单调");
        sql.CommandText = "UPDATE CombatProfiles SET State=x'ff' WHERE Scope=$scope";
        sql.ExecuteNonQuery();
        Check(admin.Restore(key) is (3, [12]), "内容被篡改时必须回退上一份存档");
        Check(admin.SetFrozen(key, true) && admin.Frozen(key) && admin.Restore(key) is (4, [12]), "冻结恢复错误");
        Check(!admin.Reset(key, 3) && admin.Frozen(key), "过时的管理界面不能删除更新后的存档");
        await using (var stopped = Open())
        {
            stopped.Restore(key);
            stopped.Enqueue(Save(5, 15));
        }
        Check(admin.Restore(key) is (4, [12]) && admin.SetFrozen(key, false), "冻结期间仍被覆盖");
        await using (var again = Open())
        {
            Check(again.Restore(key) is (5, [12]), "解冻恢复错误");
            again.Enqueue(Save(6, 16));
        }
        Check(admin.Rollback(key) && admin.Frozen(key) && admin.Restore(key) is (7, [12]), "应回到上次有效检查点并冻结");
        Check(admin.Rollback(key, bytes => [(byte)(bytes[0] + 1)]) && admin.Restore(key) is (8, [13]), "策略回退失败");
        await using (var delayed = Open())
        {
            delayed.Restore(key);
            Check(admin.Reset(key), "重置角色失败");
            delayed.Enqueue(Save(10, 20));
            delayed.Enqueue(Save(8, 21) with {EvolutionState=null});
        }
        Check(admin.Recent(key).Count==0,"late collection resurrected a reset battle");
        sql.CommandText="SELECT COUNT(*) FROM Battles";
        Check((long)sql.ExecuteScalar()! == 1,"late records survived reset in the trainer input");
        Check(admin.Restore(key) is (9, null) && admin.Restore(otherKey) is (1, [77]) &&
            admin.Resume(account, player).Model?.Samples == initial, "重置不得串号或恢复已排除的版本");
    }

    private static async Task LongTermAsync(string folder, CombatRecord record)
    {
        var log = new InMemoryAppLogger();
        var account = Guid.NewGuid();
        var player = Guid.NewGuid();
        var key = CombatLearningStore.Profile(account, player, 4, "test")!;
        var initial = RogueLearningModel.Load().Samples;
        var payload = Enumerable.Repeat((byte)22, 40960).ToArray();
        // Apply a continuous series longer than the legacy 512-fight replay ceiling, with
        // identical end timestamps. Reopen often enough to avoid overflowing the writer queue.
        for (var block = 0; block < 17; block++)
        {
            await using var writer = new CombatLearningStore(folder, log);
            var (scope, model) = writer.Resume(account, player);
            Check(writer.Restore(key).Revision == block * 32 && model!.Samples == initial + block * 32,
                "多次重启后经验不连续");
            for (var n = 1; n <= 32; n++)
            {
                var step = record.Steps[0];
                model!.Observe(new(step.Health, step.MaxHealth, step.Energy, step.Points, step.Builder, step.Finisher),
                    step.SpellId, record.DurationMs - step.OffsetMs);
                using var serialized = new MemoryStream();
                model.Save(serialized);
                writer.Enqueue(record with { BattleId = Guid.NewGuid(), ProfileKey = key, ProfileVersion = "test",
                    HistoryKey = scope, ProfileRevision = block * 32 + n, EvolutionState = payload,
                    RogueCheckpoint = serialized.ToArray() });
            }
        }
        await using var reader = new CombatLearningStore(folder, log);
        Check(reader.Restore(key).State!.SequenceEqual(payload) && reader.Resume(account, player).Model?.Samples == initial + 544,
            "超过 512 场后遗漏了早期经验");

        using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(folder, "combat-learning.db"), Pooling = false }.ToString());
        conn.Open();
        using var sql = conn.CreateCommand();
        sql.CommandText = """
            CREATE TRIGGER SimulatedFull BEFORE INSERT ON CombatTimeline
            BEGIN SELECT RAISE(ABORT,'simulated writer failure'); END;
            """;
        sql.ExecuteNonQuery();
        var battle = record with { BattleId = Guid.NewGuid(), ProfileKey = key, ProfileVersion = "test",
            ProfileRevision = 545, EvolutionState = [33] };
        await using (var writer = new CombatLearningStore(folder, log))
        {
            writer.Restore(key);
            writer.Enqueue(battle);
        }
        sql.CommandText = "SELECT COUNT(*) FROM Battles";
        Check((long)sql.ExecuteScalar()! == 544 && reader.Restore(key).Revision == 544 &&
            log.Entries.Any(e => e.EventName == "combat.learning.store_failed"), "写入中断必须完整回滚并上报");
        sql.CommandText = "DROP TRIGGER SimulatedFull";
        sql.ExecuteNonQuery();
        await using (var retry = new CombatLearningStore(folder, log))
        {
            retry.Restore(key);
            retry.Enqueue(battle);
        }
        Check(reader.Restore(key) is (545, [33]), "事务失败后应可准确重放");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
