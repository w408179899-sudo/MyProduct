using System.Text.Json;
using Wow.Core.Diagnostics;
using Wow.Infrastructure.Diagnostics;

internal static class FileLogCompactionTests
{
    public static Task WorkerRetryEpisodesAsync()
    {
        var root = NewRoot();
        try
        {
            using var log = new FileAppLogger(root);
            var retry = new Dictionary<string, object?> { ["workerId"] = "A", ["attempt"] = 1, ["error"] = "short read" };
            log.Warn("worker.task_retry", retry);
            log.Warn("worker.task_retry", retry);
            log.Info("worker.task_resumed", new Dictionary<string, object?> { ["workerId"] = "A" });
            log.Warn("worker.task_retry", retry);
            var rows = Read(root);
            Require(rows.Length == 4 && rows[1].GetProperty("Fields").GetProperty("suppressedCount").GetInt32() == 1 &&
                rows[2].GetProperty("EventName").GetString() == "worker.task_resumed" &&
                !rows[3].GetProperty("Fields").TryGetProperty("suppressedCount", out _),
                "a new outage after recovery must preserve its first warning");
        }
        finally { Directory.Delete(root, true); }
        return Task.CompletedTask;
    }

    public static Task LootInputEpisodesAsync()
    {
        var root = NewRoot();
        try
        {
            using var log = new FileAppLogger(root);
            var blocked = new Dictionary<string, object?>
            {
                ["target"] = Guid.NewGuid(), ["processId"] = 17, ["action"] = "Loot",
                ["result"] = "blocked", ["reason"] = "busy"
            };
            var sent = new Dictionary<string, object?>(blocked) { ["result"] = "acknowledged", ["reason"] = null };
            log.Warn("hunt.loot.input", blocked);
            log.Warn("hunt.loot.input", blocked);
            log.Info("hunt.loot.input", new Dictionary<string, object?>(sent) { ["target"] = Guid.NewGuid() });
            log.Info("hunt.loot.input", sent);
            log.Warn("hunt.loot.input", blocked);
            var fields = Read(root).Select(row => row.GetProperty("Fields")).ToArray();
            Require(fields.Length == 5 && fields[1].GetProperty("result").GetString() == "acknowledged" &&
                fields[2].GetProperty("suppressedCount").GetInt32() == 1 &&
                fields[3].GetProperty("result").GetString() == "acknowledged" &&
                fields[4].GetProperty("result").GetString() == "blocked" &&
                !fields[4].TryGetProperty("suppressedCount", out _),
                "flush only the matching blocked attempts before the device result and keep the next incident");
        }
        finally { Directory.Delete(root, true); }
        return Task.CompletedTask;
    }

    public static Task InterruptedTailAsync()
    {
        var root = NewRoot();
        try
        {
            var path = Path.Combine(root, "latest.log");
            using var logger = new FileAppLogger(root);
            logger.Info("before");
            File.AppendAllText(path, "[\"R1\",123");
            var bytes = File.ReadAllBytes(path);
            logger.Info("after");
            logger.Info("next");
            var lines = File.ReadAllLines(path);
            Require(lines.Length == 4 && lines[1] == "[\"R1\",123" &&
                FileLogCodec.Parse(lines[2]).EventName == "after" && FileLogCodec.Parse(lines[3]).EventName == "next" &&
                File.ReadAllBytes(path).AsSpan().StartsWith(bytes), "never attach fresh events to a truncated tail");

            var other = Directory.CreateDirectory(Path.Combine(root, "restart")).FullName;
            var existing = Path.Combine(other, "latest.log");
            File.WriteAllText(existing, lines[0]);
            using var resumed = new FileAppLogger(other);
            resumed.Info("resumed");
            Require(File.ReadAllLines(existing).Select(FileLogCodec.Parse).Select(x => x.EventName)
                .SequenceEqual(new[] { "before", "resumed" }), "preserve a complete final row missing its newline");
        }
        finally { Directory.Delete(root, true); }
        return Task.CompletedTask;
    }

    public static Task WriteGapRecoveryAsync()
    {
        var root = NewRoot();
        try
        {
            var folder = Path.Combine(root, "temporarily-blocked");
            File.WriteAllText(folder, "fixture");
            using var log = new FileAppLogger(folder);
            log.Info("test.first", new Dictionary<string, object?> { ["detail"] = "discarded-payload" });
            log.Warn("skill.snapshot.read", new Dictionary<string, object?> { ["channel"] = "world" });
            File.Delete(folder);
            log.Warn("skill.snapshot.read", new Dictionary<string, object?> { ["channel"] = "world" });
            log.Info("test.after");
            var rows = Read(folder);
            Require(rows.Select(x => x.GetProperty("EventName").GetString()).SequenceEqual(
                new[] { "log.write_recovered", "skill.snapshot.read", "test.after" }),
                "write failure must not silence the next identical warning or hide the gap");
            var fields = rows[0].GetProperty("Fields");
            Require(fields.GetProperty("lostRecords").GetInt32() == 2 &&
                fields.GetProperty("firstEvent").GetString() == "test.first" &&
                fields.GetProperty("lastEvent").GetString() == "skill.snapshot.read" &&
                fields.GetProperty("failureStage").GetString() == "directory" &&
                fields.GetProperty("errorType").GetString() == "IOException" &&
                !File.ReadAllText(Path.Combine(folder, "latest.log")).Contains("discarded-payload"),
                "gap diagnostics contain stage and event names without replaying payloads");
        }
        finally { Directory.Delete(root, true); }
        return Task.CompletedTask;
    }

    public static Task NonFiniteAndFinalSummaryAsync()
    {
        var root = NewRoot();
        try
        {
            using (var log = new FileAppLogger(root))
            {
                log.Warn("test.navigation", new Dictionary<string, object?>
                    { ["distance"] = double.PositiveInfinity, ["heading"] = float.NaN, ["height"] = double.NegativeInfinity });
                for (var i = 0; i < 4; i++) log.Warn("skill.snapshot.read");
            }
            var rows = Read(root);
            Require(rows.Length == 3 && rows[0].GetProperty("Fields").GetProperty("heading").GetString() == "NaN" &&
                rows[0].GetProperty("Fields").GetProperty("distance").GetString() == "Infinity" &&
                rows[0].GetProperty("Fields").GetProperty("height").GetString() == "-Infinity" &&
                rows[^1].GetProperty("Fields").GetProperty("suppressedCount").GetInt32() == 3,
                "non-finite fields preserve the record and disposal drains pending summaries");
            var settings = new FileLogSettings();
            using (var log = new FileAppLogger(root, globalSettings: () => settings))
            {
                log.Warn("worker.task_retry");
                log.Warn("worker.task_retry");
                settings = settings with { EnableFileLogging = false };
            }
            Require(Read(root).Length == 4, "disabled logging must not flush previously suppressed records");
        }
        finally { Directory.Delete(root, true); }
        return Task.CompletedTask;
    }

    public static Task SnapshotFailureCorrelationAsync()
    {
        var root = NewRoot();
        try
        {
            using var log = new FileAppLogger(root);
            void Issue(long id, string partition, string address) => log.Warn("skill.snapshot.read", new Dictionary<string, object?>
            {
                ["readId"] = id, ["processId"] = 33, ["channel"] = "inventory.transaction_item",
                ["readStage"] = "observe", ["reason"] = "short", ["partitionId"] = partition,
                ["readAddress"] = address, ["sessionGeneration"] = "session"
            });
            Issue(1, "a", "0x1");
            Issue(2, "b", "0x1");
            Issue(3, "b", "0x2");
            Issue(4, "b", "0x2");
            Issue(5, "b", "0x2");
            log.Warn("skill.snapshot.wait_timeout", new Dictionary<string, object?> { ["readId"] = 5L });
            var rows = Read(root);
            Require(rows.Select(row => row.GetProperty("Fields").GetProperty("readId").GetInt64())
                .SequenceEqual(new long[] { 1, 2, 3, 5, 5 }) &&
                rows[^2].GetProperty("Fields").GetProperty("suppressedCount").GetInt32() == 2,
                "preserve changed partition and address, flush matching summary before timeout");
        }
        finally { Directory.Delete(root, true); }
        return Task.CompletedTask;
    }

    public static async Task ConcurrentRotationAsync()
    {
        var root = NewRoot();
        try
        {
            using var first = new FileAppLogger(root, maxLogFileBytes: 512);
            using var second = new FileAppLogger(Path.Combine(root, "."), maxLogFileBytes: 512);
            await Task.WhenAll(Enumerable.Range(0, 80).Select(index => Task.Run(() =>
                (index % 2 == 0 ? first : second).Info("test.rotation", new Dictionary<string, object?>
                    { ["index"] = index, ["payload"] = new string('x', 130) }))));
            var records = Read(root);
            Require(records.Length == 80, "single active file plus archives must contain each record exactly once");
            Require(records.Select(e => e.GetProperty("Fields").GetProperty("index").GetInt32()).Distinct().Count() == 80,
                "two loggers sharing a canonical directory must not lose or duplicate records during rotation");
            Require(Directory.GetFiles(root, "wowwow-*.log").Length > 0 && File.Exists(Path.Combine(root, "latest.log")),
                "rotation retains the active latest path and timestamped archives");
            Require(Directory.GetFiles(root, "*.log").All(path => new FileInfo(path).Length <= 512), "ordinary segments stay within cap");
        }
        finally { Directory.Delete(root, true); }
    }

    public static Task RetentionAndCapacityAsync()
    {
        var root = NewRoot();
        try
        {
            var clock = new Clock();
            using var logger = new FileAppLogger(root, maxLogFileBytes: 512, maxDirectoryBytes: 2048, timeProvider: clock);
            logger.Info("test.first");
            var expired = Path.Combine(root, "wowwow-20200101.log");
            var unrelated = Path.Combine(root, "customer.log");
            File.WriteAllText(expired, "expired");
            File.WriteAllText(unrelated, "preserve");
            File.SetLastWriteTimeUtc(expired, clock.GetUtcNow().UtcDateTime.AddDays(-2));
            File.SetLastWriteTimeUtc(unrelated, clock.GetUtcNow().UtcDateTime.AddDays(-2));
            clock.Advance(TimeSpan.FromMinutes(6));
            logger.Info("test.periodic");
            Require(!File.Exists(expired), "the same logger must clean expired archives again after its first write");
            Require(File.ReadAllText(unrelated) == "preserve", "retention must never delete unrelated log files");
            for (var i = 0; i < 40; i++) logger.Info("test.cap", new Dictionary<string, object?>
                { ["index"] = i, ["payload"] = new string('x', 140) });
            var owned = Directory.GetFiles(root, "wowwow-*.log").Append(Path.Combine(root, "latest.log"));
            Require(owned.Sum(path => new FileInfo(path).Length) <= 2048, "capacity includes active and archived segments");
            Require(Read(root).Any(e => e.GetProperty("Fields").TryGetProperty("index", out var value) && value.GetInt32() == 39),
                "newest record survives pruning");
        }
        finally { Directory.Delete(root, true); }
        return Task.CompletedTask;
    }

    public static Task GlobalRetentionAndCapacityAsync()
    {
        var root = NewRoot();
        try
        {
            var clock = new Clock();
            var settings = new FileLogSettings { LogRetentionHours = 72, LogDirectoryMiB = 2 };
            using var logger = new FileAppLogger(root, maxLogFileBytes: 512, timeProvider: clock, globalSettings: () => settings);
            var oldest = Path.Combine(root, "wowwow-oldest.log");
            var newest = Path.Combine(root, "wowwow-newest.log");
            foreach (var path in new[] { oldest, newest })
            {
                using var archive = File.Create(path);
                archive.SetLength(700 * 1024);
            }
            File.SetLastWriteTimeUtc(oldest, clock.GetUtcNow().UtcDateTime.AddHours(-36));
            File.SetLastWriteTimeUtc(newest, clock.GetUtcNow().UtcDateTime.AddHours(-12));
            logger.Info("test.within_global_limits");
            Require(File.Exists(oldest) && File.Exists(newest), "extended retention and the larger cap preserve both archives");

            settings = settings with { LogDirectoryMiB = 1 };
            clock.Advance(TimeSpan.FromMinutes(6));
            logger.Info("test.after_cap_change");
            Require(!File.Exists(oldest) && File.Exists(newest), "the updated cap prunes the oldest archive first");

            settings = settings with { LogRetentionHours = 10 };
            clock.Advance(TimeSpan.FromMinutes(6));
            logger.Info("test.after_retention_change");
            Require(!File.Exists(newest) && Read(root).Any(entry => entry.GetProperty("EventName").GetString() == "test.after_retention_change"),
                "the updated retention prunes the now expired archive and preserves the active log");
        }
        finally { Directory.Delete(root, true); }
        return Task.CompletedTask;
    }

    public static Task EvidenceAndSummariesAsync()
    {
        var root = NewRoot();
        try
        {
            var clock = new Clock();
            using var logger = new FileAppLogger(root, timeProvider: clock);
            for (var i = 0; i < 10; i++) logger.Warn("worker.task_retry",
                new Dictionary<string, object?> { ["workerId"] = "后台任务", ["error"] = "transient", ["captureSequence"] = i });
            logger.Warn("worker.task_retry", new Dictionary<string, object?>
                { ["workerId"] = "后台任务", ["error"] = "changed" });
            try { throw new InvalidOperationException("完整异常"); }
            catch (Exception ex) { logger.Error("worker.loop.exception", ex); }
            var rows = Read(root);
            var warnings = rows.Where(e => e.GetProperty("EventName").GetString() == "worker.task_retry")
                .Select(e => e.GetProperty("Fields")).ToArray();
            Require(warnings.Length == 3 && warnings.Where(e => e.GetProperty("error").GetString() == "transient")
                .Sum(e => e.TryGetProperty("suppressedCount", out var count) ? count.GetInt32() : 1) == 10,
                "first warning plus suppressed count preserve all occurrences; changed cause is immediate");
            var error = rows.Single(e => e.GetProperty("Level").GetString() == "error").GetProperty("Fields");
            Require(error.GetProperty("exceptionMessage").GetString() == "完整异常" &&
                error.GetProperty("stackTrace").GetString()!.Contains(nameof(EvidenceAndSummariesAsync)), "error text and stack remain intact");
            Require(File.ReadAllText(Path.Combine(root, "latest.log")).Contains("后台任务"), "Chinese remains readable UTF-8 instead of ASCII escapes");

            logger.Warn("worker.task_retry", new Dictionary<string, object?> { ["workerId"] = "second" });
            logger.Warn("worker.task_retry", new Dictionary<string, object?> { ["workerId"] = "second" });
            clock.Advance(TimeSpan.FromSeconds(31));
            logger.Info("test.heartbeat");
            Require(Read(root).Any(e => e.GetProperty("EventName").GetString() == "worker.task_retry" &&
                e.GetProperty("Fields").TryGetProperty("suppressedCount", out _)), "due summaries flush even when the repeated event stops");
        }
        finally { Directory.Delete(root, true); }
        return Task.CompletedTask;
    }

    public static Task ReadQualityVolumeAsync()
    {
        var root = NewRoot();
        try
        {
            const int repeats = 100;
            const string eventName = "skill.snapshot.read";
            var clock = new Clock();
            using var logger = new FileAppLogger(root, timeProvider: clock);
            var fields = new Dictionary<string, object?>
                { ["channel"] = "skills", ["processId"] = 7, ["reason"] = "incomplete read" };
            for (var i = 0; i < repeats; i++) logger.Warn(eventName, fields);
            logger.Warn(eventName, new Dictionary<string, object?>(fields) { ["channel"] = "cooldowns" });
            logger.Warn(eventName, new Dictionary<string, object?>(fields) { ["reason"] = "unavailable" });
            logger.Info("worker.loop.exit");

            var rows = Read(root);
            var warnings = rows.Where(row => row.GetProperty("EventName").GetString() == eventName)
                .Select(row => row.GetProperty("Fields")).ToArray();
            Require(warnings.Length == 4 && warnings.Count(warn => warn.TryGetProperty("suppressedCount", out _)) == 1 &&
                warnings.Single(warn => warn.TryGetProperty("suppressedCount", out _))
                    .GetProperty("suppressedCount").GetInt32() == repeats - 1,
                "unchanged snapshots aggregate while another channel and a changed cause each get their own record");
            Require(rows[^1].GetProperty("EventName").GetString() == "worker.loop.exit", "shutdown preserves the final summary");
            var uncompressedLine = FileLogCodec.Encode(new(clock.GetLocalNow(), "warn", eventName, fields, null));
            var uncompressedBytes = repeats * System.Text.Encoding.UTF8.GetByteCount(uncompressedLine + Environment.NewLine);
            var actualBytes = new FileInfo(Path.Combine(root, "latest.log")).Length;
            Require(actualBytes < uncompressedBytes / 10, "repeated read-quality warnings must use at least 90% fewer bytes");

            foreach (var spell in new[] { 14283, 20900, 20900 })
                logger.Warn(eventName, new Dictionary<string, object?>(fields) { ["spellId"] = spell });
            var skillWarnings = Read(root).Select(row => row.GetProperty("Fields"))
                .Where(row => row.TryGetProperty("spellId", out _)).ToArray();
            Require(skillWarnings.Select(row => row.GetProperty("spellId").GetInt32()).SequenceEqual([14283, 20900]),
                "the first warning for each spell must be written immediately");

            var status = new Dictionary<string, object?>(fields)
            {
                ["channel"] = "skill.status", ["spellId"] = 13165, ["actionPage"] = 1, ["readAddress"] = "0x10030"
            };
            foreach (var slot in new[] { 6, 6, 8 })
                logger.Warn(eventName, new Dictionary<string, object?>(status) { ["slot"] = slot });
            var bindingWarnings = Read(root).Select(row => row.GetProperty("Fields"))
                .Where(row => row.TryGetProperty("slot", out _) && !row.TryGetProperty("suppressedCount", out _));
            Require(bindingWarnings.Select(row => row.GetProperty("slot").GetInt32()).SequenceEqual([6, 8]),
                "record changed status binding evidence immediately and summarize duplicate warnings");

            var taxi = new Dictionary<string, object?>(fields)
            {
                ["channel"] = "maintenance.taxi_map", ["taxiReadStep"] = "blocking_panels",
                ["observedTaxiFrame"] = "hidden", ["sessionGeneration"] = Guid.NewGuid()
            };
            foreach (var frame in new[] { "hidden", "hidden", "visible" })
                logger.Warn(eventName, new Dictionary<string, object?>(taxi) { ["observedTaxiFrame"] = frame });
            logger.Warn(eventName, new Dictionary<string, object?>(taxi)
                { ["observedTaxiFrame"] = "visible", ["taxiReadStep"] = "verify_frame" });
            var taxiWarnings = Read(root).Select(row => row.GetProperty("Fields"))
                .Where(row => row.TryGetProperty("taxiReadStep", out _) && !row.TryGetProperty("suppressedCount", out _))
                .Select(row => (row.GetProperty("observedTaxiFrame").GetString(), row.GetProperty("taxiReadStep").GetString()));
            Require(taxiWarnings.SequenceEqual([("hidden", "blocking_panels"), ("visible", "blocking_panels"),
                ("visible", "verify_frame")]), "taxi frame status and read step changes must survive file log sampling");

            var shop = new Dictionary<string, object?>(fields)
            {
                ["channel"] = "maintenance.merchant_services", ["merchantReadStep"] = "item_kind",
                ["merchantEntryId"] = 12027, ["itemEntryId"] = 2512, ["itemClass"] = 40
            };
            logger.Warn(eventName, shop);
            logger.Warn(eventName, shop);
            var changed = new Dictionary<string, object?>(shop) { ["itemClass"] = 42 };
            logger.Warn(eventName, changed);
            clock.Advance(TimeSpan.FromSeconds(2));
            logger.Warn(eventName, changed);
            var shopWarnings = Read(root).Select(row => row.GetProperty("Fields"))
                .Where(row => row.TryGetProperty("merchantReadStep", out _) && !row.TryGetProperty("suppressedCount", out _))
                .Select(row => row.GetProperty("itemClass").GetInt32());
            Require(shopWarnings.SequenceEqual([40, 42, 42]),
                "merchant classification changes and the repeated fault after reopening must survive file log sampling");
        }
        finally { Directory.Delete(root, true); }
        return Task.CompletedTask;
    }

    public static Task RoadhogOutputPolicyAsync()
    {
        var root = NewRoot();
        try
        {
            var clock = new Clock();
            using var logger = new FileAppLogger(root, timeProvider: clock);
            const string keyEvent = "quickbar_skill.key.pressed";
            var key = new Dictionary<string, object?> { ["skillId"] = 7, ["key"] = "5" };
            for (var i = 0; i < 4; i++) logger.Info(keyEvent, key);
            logger.Info(keyEvent, new Dictionary<string, object?>(key) { ["skillId"] = 8 });
            logger.Info("semi_auto.opening_skill.input_sent", new Dictionary<string, object?> { ["pressCount"] = 1 });
            logger.Info("semi_auto.opening_skill.input_sent", new Dictionary<string, object?> { ["pressCount"] = 2 });
            logger.Info("semi_auto.opening_skill.entry_finished", new Dictionary<string, object?> { ["pressCount"] = 2 });
            logger.Info("account.stop_requested");

            var rows = Read(root);
            var presses = rows.Where(row => row.GetProperty("EventName").GetString() == keyEvent)
                .Select(row => row.GetProperty("Fields")).ToArray();
            Require(presses.Length == 3 && presses[1].GetProperty("skillId").GetInt32() == 8 &&
                presses[2].GetProperty("suppressedCount").GetInt32() == 3, "individual skill keys and the stop summary remain traceable");
            Require(rows.Count(row => row.GetProperty("EventName").GetString() == "semi_auto.opening_skill.input_sent") == 1 &&
                rows.Any(row => row.GetProperty("EventName").GetString() == "semi_auto.opening_skill.entry_finished" &&
                    row.GetProperty("Fields").GetProperty("pressCount").GetInt32() == 2),
                "only the first opening press is written when the final event already reports the total");
        }
        finally { Directory.Delete(root, true); }
        return Task.CompletedTask;
    }

    public static Task OversizedErrorAsync()
    {
        var root = NewRoot();
        try
        {
            using var logger = new FileAppLogger(root, maxLogFileBytes: 1024, maxDirectoryBytes: 8192);
            logger.Error("test.large_error", new Exception(new string('x', 5000)));
            Require(Read(root).Single(e => e.GetProperty("EventName").GetString() == "test.large_error")
                .GetProperty("Error").GetString()!.Length == 5000, "oversized exceptions remain whole rather than truncated or dropped");
        }
        finally { Directory.Delete(root, true); }
        return Task.CompletedTask;
    }

    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan amount) => now += amount;
    }
    private static string NewRoot()
    {
        var path = Path.Combine(Path.GetTempPath(), "WowCompactLog-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }
    private static JsonElement[] Read(string root) => Directory.GetFiles(root, "wowwow-*.log")
        .Append(Path.Combine(root, "latest.log")).Where(File.Exists).SelectMany(File.ReadLines)
        .Select(line => { using var json = JsonDocument.Parse(FileLogCodec.Decode(line)); return json.RootElement.Clone(); }).ToArray();
    private static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
}
