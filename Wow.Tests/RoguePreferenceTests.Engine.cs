using System.Text.Json;
using Wow.Application.AIIntegration;
using Wow.Application.Skills;
using Wow.Core.Diagnostics;
using Wow.Infrastructure.Vmm;

namespace Wow.Tests;

internal static partial class RoguePreferenceTests
{
    internal static async Task EngineAsync()
    {
        string? saved = Environment.GetEnvironmentVariable("WOW_AI_EXPORT");
        var path = Environment.GetEnvironmentVariable("WOW_AI_TEST_EXPORT") ??
            Path.Combine(AppContext.BaseDirectory, "engine-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        async Task Play(string? destination, bool switchTarget = false, bool veto = false)
        {
            Environment.SetEnvironmentVariable("WOW_AI_EXPORT", destination);
            var before = Sample(3, 95, 90);
            var reader = new Reader(before);
            var keyboard = new HuntTests.RecordingInput();
            var logger = new InMemoryAppLogger();
            using var provider = new WowSkillSnapshotProvider(reader, logger, keyboard);
            var session = new DmaHuntSession(provider, keyboard, keyboard);
            var rotation = new SkillRotation(Plan, session, logger, huntOpening: true);
            var published = await provider.ReadAsync(default);
            reader.Frame = before with { GameTick = 101, Rogue = before.Rogue! with { Health = 88 } };
            await rotation.TickAsync(published, default, beforeInput: _ => Task.FromResult(!veto));
            if (veto)
            {
                Check(keyboard.Keys.Count == 0 && reader.Reads == 1, "veto must not submit or capture");
                return;
            }
            Check(rotation.HasPendingAction && keyboard.Keys.SequenceEqual(["D2"]), "unchanged dispatch");
            reader.Frame = before with { GameTick = 102, Target = switchTarget ? Guid.NewGuid() : before.Target,
                CanFight = !switchTarget, Rogue = before.Rogue! with { Energy = 45, Points = 4, Health = 72 } };
            await rotation.TickAsync(await provider.ReadAsync(default), default);
            Check(!rotation.HasPendingAction && keyboard.Keys.SequenceEqual(["D2"]) && reader.Reads == 3,
                "no extra input or additional provider read");
            rotation.Reset();
        }
        try
        {
            await Play(null);
            Check(!Directory.EnumerateFiles(path, "*.wow.jsonl").Any(), "disabled exported");
            File.WriteAllText(Path.Combine(path, "file"), "not a directory");
            var lost = CombatExport.Lost;
            await Play(Path.Combine(path, "file"));
            Check(SpinWait.SpinUntil(() => CombatExport.Lost >= lost + 2, 4000), "write fault was not isolated");
            await Play(path, veto: true);
            for (int n = 0; n < 9; n++) await Play(path);
            await Play(path, switchTarget: true);
            string[] Lines()
            {
                try
                {
                    return Directory.GetFiles(path,"*.wow.jsonl").SelectMany(file =>
                    {
                        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                        using var reader = new StreamReader(stream);
                        return reader.ReadToEnd().Split('\n').SkipLast(1).ToArray();
                    }).ToArray();
                }
                catch (IOException) { return []; }
            }
            Check(SpinWait.SpinUntil(() => Lines().Length >= 20, 4000), "missing AIEngine evidence");
            var rows = Lines().Select(s => JsonSerializer.Deserialize<JsonElement>(s)).ToArray();
            Check(rows.Length == 20, "duplicate or phantom events");
            var attempts = rows.GroupBy(x=>x.GetProperty("decision").GetString()).ToArray();
            Check(attempts.Length == 10, "decision collision");
            foreach (var attempt in attempts)
            {
                var first = attempt.First();
                Check(first.GetProperty("kind").GetString()=="submitted" &&
                    first.GetProperty("health").GetInt64()==88 && first.GetProperty("skill").GetInt32()==1757,
                    "must use rechecked pre-input publication");
                Check(attempt.Count()==2 && first.GetProperty("session").GetString()==attempt.Last().GetProperty("session").GetString(),
                    "unlinked feedback");
            }
            Check(rows.Count(x=>x.GetProperty("kind").GetString()=="confirmed")==9 &&
                rows.Count(x=>x.GetProperty("kind").GetString()=="unknown")==1, "target change cannot confirm");
            Check(!Lines().Any(x => x.Contains("\"D2\"") || x.Contains("processId") || x.Contains("module")), "private fields");
            Check(rows.All(x => x.GetProperty("lost").GetInt64() >= 1), "failed output should be counted");
        }
        finally { Environment.SetEnvironmentVariable("WOW_AI_EXPORT", saved); }
    }
}
