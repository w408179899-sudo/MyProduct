using Microsoft.Data.Sqlite;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Infrastructure.Paths;

namespace Wow.Tests;

internal static partial class HuntTrainingTests
{
    private static async Task VerifyPlaceResume(string root,Func<string,HuntTrainingFrame[]> visit)
    {
        var directory=Path.Combine(root,"resume");
        var log=new InMemoryAppLogger();
        var account=Guid.NewGuid();
        var player=Guid.NewGuid();
        string Key(Guid id,string version)=>CombatLearningStore.Profile(account,id,4,version)!;
        var scope=Key(player,"test");
        var role=Key(player,"hunt-role-v1");
        var other=Key(Guid.NewGuid(),"hunt-role-v1");
        var now=DateTimeOffset.UtcNow;
        var stamp=now.ToUnixTimeMilliseconds();
        var first=visit("added")[0];
        var policy=new HuntPolicy("Free",null,null,null,null,false,false,false,false,false,false,first.ShadowModel);
        HuntTrainingFrame[] TestRows(string reason,int offset)=>visit(reason).Select(f=>
            f with {At=stamp+offset+f.At-10000,Policy=policy,Choice=f.Choice is { } p ?
                p with {Started=stamp+offset}:null}).ToArray();
        await using (var initial=new CombatLearningStore(directory,log))
        {
            Check((await initial.RestorePlacesAsync(scope,role,4,first.Map,now,default)).Length==0,
                "no database yet");
            foreach (var row in TestRows("death",-1000000)) initial.RecordHunt(scope,row,role);
            foreach (var row in TestRows("blocked",-50000)) initial.RecordHunt(scope,row,other);
            foreach (var row in TestRows("death",-45000)) initial.RecordHunt(scope,row with {Map=first.Map+1},role);
            foreach (var row in TestRows("stale",-40000)) initial.RecordHunt(scope,row,role);
            foreach (var row in TestRows("added",-35000)) initial.RecordHunt(scope,row,role);
            foreach (var row in TestRows("blocked",-30000)) initial.RecordHunt(scope,row,role);
            foreach (var row in TestRows("death",-25000)) initial.RecordHunt(scope,row,role);
            foreach (var row in TestRows("clean",-20000)) initial.RecordHunt(scope,row,role);
            foreach (var row in TestRows("death",-12000).Take(2)) initial.RecordHunt(scope,row,role);
        }
        await using var read=new CombatLearningStore(directory,log);
        Task<PlaceEvent[]> Load()=>read.RestorePlacesAsync(scope,role,4,first.Map,now,default);
        var events=await Load();
        Check(events.Select(e=>e.Reason).SequenceEqual(["added","blocked","death"]),
            "restore confirmed places only "+string.Join(",",events.Select(x=>x.Reason)));
        Check((await read.RestorePlacesAsync(scope,other,4,first.Map,now,default)) is [{Reason:"blocked"}] &&
            (await read.RestorePlacesAsync(scope,role,4,first.Map+1,now,default)) is [{Reason:"death"}] &&
            (await read.RestorePlacesAsync(scope,role,5,first.Map,now,default)).Length==0 &&
            (await read.RestorePlacesAsync(Key(Guid.NewGuid(),"test"),role,4,first.Map,now,default)).Length==0 &&
            (await read.RestorePlacesAsync(scope,role,4,first.Map,now.AddMinutes(16),default)).Length==0 &&
            (await read.RestorePlacesAsync(scope,role,4,first.Map,now.AddMinutes(-1),default)).Length==0 &&
            (await read.RestorePlacesAsync(scope,role,4,first.Map,now,new CancellationToken(true))).Length==0,
            "role, map, class, profile, expiry, rollback and cancellation");
        var gen=Guid.NewGuid();
        var delayed=new TaskCompletionSource<PlaceEvent[]>();
        var memory=new HuntPlaceMemory(gen,first.Map,delayed.Task);
        foreach (var f in TestRows("death",0)) memory.Observe(gen,f);
        Check(memory.Describe(gen,first.Map,stamp+3000,20,4,0).Count==1,"live learning while disk pending");
        delayed.SetResult([..events,events[0]]);
        Check(memory.Describe(gen,first.Map,stamp+3001,20,4,0) is {Deaths:2,Blocks:1,Adds:1,AgeMs:1001} &&
            !memory.Pending && memory.Blocks==0 && memory.Describe(gen,first.Map,stamp+3002,20,4,0).Count==4,
            "one-time merge, no pending or cumulative state");
        Check(memory.Describe(Guid.NewGuid(),first.Map,stamp+4000,20,4,0).Count==0,
            "generation transition clears restored points");
        var replaced=new HuntPlaceMemory(gen,first.Map,delayed.Task);
        Check(replaced.Describe(Guid.NewGuid(),first.Map,stamp,20,4,0).Count==0,"discard late restore");
        var all=await Task.WhenAll(Enumerable.Range(0,20).Select(_=>Load()));
        Check(all.All(x=>x.Length==3),"concurrent restart");
        using var db=new SqliteConnection(new SqliteConnectionStringBuilder {
            DataSource=Path.Combine(directory,"combat-learning.db"),Pooling=false}.ToString());
        db.Open();
        using var cmd=db.CreateCommand();
        cmd.CommandText="UPDATE HuntFrames SET Data=X'01020304' WHERE At=$at";
        cmd.Parameters.AddWithValue("$at",stamp-34000);
        Check(cmd.ExecuteNonQuery()==1 && (await Load()).Select(x=>x.Reason).SequenceEqual(["blocked","death"]),
            "damaged window cannot bridge a gap");
        cmd.CommandText="""
            WITH RECURSIVE n(i) AS (VALUES(1) UNION ALL SELECT i+1 FROM n WHERE i<2048)
            INSERT INTO HuntFrames(Scope,At,Data)
            SELECT Scope,At,Data FROM (SELECT Scope,At,Data FROM HuntFrames ORDER BY Id DESC LIMIT 1) CROSS JOIN n
            """;
        cmd.ExecuteNonQuery();
        var watch=System.Diagnostics.Stopwatch.StartNew();
        var resumed=await Task.WhenAll(Enumerable.Range(0,20).Select(_=>Load()));
        Check(resumed.All(x=>x.Length==0),"2048-frame restore cap");
        Console.WriteLine($"V3 place concurrent restores=20 rows=40960 elapsed={watch.ElapsedMilliseconds}ms");
        cmd.CommandText="DELETE FROM HuntFrames WHERE Scope=$scope";
        cmd.Parameters.AddWithValue("$scope",scope);
        cmd.ExecuteNonQuery();
        Check((await Load()).Length==0,"reset leaves no independent place cache");
    }
}
