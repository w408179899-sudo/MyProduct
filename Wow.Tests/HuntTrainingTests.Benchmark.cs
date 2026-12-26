using System.Diagnostics;
using System.Text.Json;
using Wow.Application.Hunting;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Skills;
using Wow.Infrastructure.Paths;

namespace Wow.Tests;

internal static partial class HuntTrainingTests
{
    // Accelerated replay. No device, client, model training or customer data.
    internal static async Task<int> Benchmark(int streams, bool enabled)
    {
        if (streams is < 1 or > 32) throw new ArgumentOutOfRangeException(nameof(streams));
        const int seconds = 90, hz = 20;
        var root = Directory.CreateTempSubdirectory("hunt-cost-");
        var log = new InMemoryAppLogger();
        var stores = new List<CombatLearningStore>();
        try
        {
            var clock = new Clock();
            var generation = Guid.NewGuid();
            var actors = Enumerable.Range(0,streams).Select(i =>
            {
                var session = new SkillGameSession(1,2,3,Guid.NewGuid(),4);
                var scope = CombatLearningStore.Profile(Guid.NewGuid(),session.Player,4,"test")!;
                var store = new CombatLearningStore(root.FullName,log);
                stores.Add(store);
                var mobs = Enumerable.Range(0,24).Select(j => new NearbyMonster(Guid.NewGuid(),77,"",
                    new(j,5,6),Target:j==0 ? session.Player : Guid.Empty)).ToArray();
                var target = mobs[0].Id;
                var world = new HuntWorld(session,new(4,new(1,2,3),clock.GetUtcNow()),HuntLife.Alive,
                    new(target,50,true,false),null,14) { PlayerHealth=new(100,100), PlayerInCombat=true };
                var recorder = enabled ? new HuntTrainingRecorder(session.Player,4,"Collect",
                    frame => store.RecordHunt(scope,frame),()=>new(HuntState.Fight,false,null,target,target),
                    clock,MonsterAvoidanceSettings.Default,new("Free",null,null,null,null,false,false,false,
                        false,false,false,HuntLossModel.Embedded?.Revision)) : null;
                return (world,mobs,recorder);
            }).ToArray();
            var latencies = new long[streams*seconds];
            using var process = Process.GetCurrentProcess();
            var allocated = GC.GetTotalAllocatedBytes(true);
            var cpu = process.TotalProcessorTime;
            var timer = Stopwatch.StartNew();
            long checksum = 0;
            for (int tick=0; tick<seconds*hz; tick++)
            {
                clock.Ms = tick*(1000/hz);
                for (int i=0; i<streams; i++)
                {
                    var (world,mobs,recorder) = actors[i];
                    var snapshot = world with { PlayerHealth=new(100-tick%30,100) };
                    var survey = tick%hz==0 ? new HuntMonsters(world.Session,mobs) : null;
                    checksum += snapshot.PlayerHealth!.Value.Current + (survey?.Units.Count ?? 0);
                    var start = Stopwatch.GetTimestamp();
                    if (survey != null) recorder?.Survey(survey);
                    recorder?.Observe(snapshot,generation,tick+1,false);
                    if (survey != null) latencies[tick/hz*streams+i] = Stopwatch.GetTimestamp()-start;
                }
            }
            var replayMs = timer.Elapsed.TotalMilliseconds;
            await Task.WhenAll(stores.Select(s=>s.DisposeAsync().AsTask()));
            stores.Clear();
            var drainedMs = timer.Elapsed.TotalMilliseconds;
            process.Refresh();
            var cpuMs = (process.TotalProcessorTime-cpu).TotalMilliseconds;
            var peakBytes = process.PeakWorkingSet64;
            var allocatedBytes = GC.GetTotalAllocatedBytes(true)-allocated;
            var databaseBytes = root.EnumerateFiles("*",SearchOption.AllDirectories).Sum(f=>f.Length);
            Array.Sort(latencies);
            double Us(double p) => latencies[(int)Math.Ceiling(latencies.Length*p)-1]*1000000d/Stopwatch.Frequency;
            await using var reader = new CombatLearningStore(root.FullName,log);
            var rows = enabled ? reader.ExportHunt(null,Path.Combine(root.FullName,"export.jsonl.gz")) : 0;
            Console.WriteLine(JsonSerializer.Serialize(new { streams,enabled,seconds,hz,checksum,rows,
                replayMs,drainedMs,cpuMs,peakBytes,allocatedBytes,databaseBytes,p50Us=Us(.5),p95Us=Us(.95),maxUs=Us(1) }));
            return rows == (enabled ? streams*seconds : 0) ? 0 : 1;
        }
        finally
        {
            foreach (var store in stores) await store.DisposeAsync();
            root.Delete(true);
        }
    }
}
