using System.Diagnostics;
using System.Text.Json;
using Wow.Core.Hunting;

namespace Wow.Infrastructure.Paths;

internal sealed partial class CombatLearningStore
{
    // Shared across controllers so a multi-account restart cannot flood the disk.
    private static readonly SemaphoreSlim PlaceReaders=new(2);
    private const int PlaceFrameLimit=2048;

    internal async Task<PlaceEvent[]> RestorePlacesAsync(string scope,string roleKey,byte role,uint map,
        DateTimeOffset before,CancellationToken token,FightRateTraining? rates=null)
    {
        if (!ValidKey(scope) || !ValidKey(roleKey) || role==0 || token.IsCancellationRequested) return [];
        try
        {
            await PlaceReaders.WaitAsync(token).ConfigureAwait(false);
            try
            {
                return await Task.Run(()=>ReadPlaces(scope,roleKey,role,map,before.ToUnixTimeMilliseconds(),token,rates),
                    token).ConfigureAwait(false);
            }
            finally { PlaceReaders.Release(); }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return []; }
    }

    private PlaceEvent[] ReadPlaces(string scope,string roleKey,byte role,uint map,long now,CancellationToken token,FightRateTraining? rates)
    {
        var timer=Stopwatch.StartNew();
        int read=0,rejected=0,bytes=0,visited=0;
        var result=Inspect<PlaceEvent[]>(db=>
        {
            using var cmd=db.CreateCommand();
            cmd.CommandText="SELECT count(*) FROM sqlite_master WHERE type='table' AND name IN ('HuntFrames','HuntOrigins')";
            if (Convert.ToInt32(cmd.ExecuteScalar())!=2) return [];
            cmd.CommandText="""
                SELECT Id,At,CASE WHEN length(Data) BETWEEN 1 AND 32768 THEN Data END,
                       (SELECT Alias FROM HuntOrigins WHERE LocalKey='installation'),
                       (SELECT Alias FROM HuntOrigins WHERE LocalKey=$role)
                FROM HuntFrames WHERE Scope=$scope ORDER BY Id DESC LIMIT $limit
                """;
            cmd.Parameters.AddWithValue("$scope",scope);
            cmd.Parameters.AddWithValue("$role",roleKey);
            cmd.Parameters.AddWithValue("$limit",PlaceFrameLimit);
            var rows=new List<(long At,byte[] Data)>();
            Guid installation=default,alias=default;
            using (var reader=cmd.ExecuteReader())
            {
                while (reader.Read())
                {
                    if (token.IsCancellationRequested) return [];
                    visited++;
                    if (visited==1 && (reader.IsDBNull(3) || reader.IsDBNull(4) ||
                        !Guid.TryParseExact(reader.GetString(3),"N",out installation) ||
                        !Guid.TryParseExact(reader.GetString(4),"N",out alias))) return [];
                    var at=reader.GetInt64(1);
                    // A new controller can already be appending while this reader waits for its slot.
                    if (at>=now && rows.Count==0) continue;
                    if (at<=now-HuntPlaceMemory.LifetimeMs-12500) break;
                    if (rows.Count>0 && at>rows[^1].At) break;
                    if (reader.IsDBNull(2)) { rejected++; break; }
                    var data=(byte[])reader[2];
                    if (bytes+data.Length>4*1024*1024) break;
                    bytes+=data.Length;
                    rows.Add((at,data));
                }
            }
            // Release the read snapshot before decompression. Never resume pending observations.
            var events=new Queue<PlaceEvent>();
            var seen=new HashSet<(Guid,int)>();
            PlaceWindow? pending=null;
            for (int i=rows.Count-1;i>=0;i--)
            {
                if (token.IsCancellationRequested) return [];
                HuntTrainingFrame f;
                read++;
                try { f=HuntTrainingFrame.Unpack(rows[i].Data); }
                catch (Exception e) when (e is InvalidDataException or JsonException or IOException)
                {
                    rejected++;
                    pending=null;
                    continue;
                }
                if (f.Origin?.Installation!=installation || f.Origin.Role!=alias || f.ClassId!=role ||
                    f.Map!=map || f.At!=rows[i].At || !seen.Add((f.Run,f.Seq)))
                {
                    pending=null;
                    continue;
                }
                rates?.Observe(f);
                if (pending?.Step(f) is { } reason)
                {
                    if (now-f.At<HuntPlaceMemory.LifetimeMs && PlaceEvent.From(pending,f,reason) is { } item)
                    {
                        events.Enqueue(item);
                        if (events.Count>HuntPlaceMemory.Limit) events.Dequeue();
                    }
                    pending=null;
                }
                if (f.Choice?.Places!=null && f.Policy is { HuntMode:"Free" })
                {
                    var window=new PlaceWindow(f);
                    pending=window.Ready ? window : null;
                }
            }
            return events.ToArray();
        },[],[]);
        if (!token.IsCancellationRequested)
            Log("hunt.place.restore",new() {["map"]=map,["frames"]=read,["rejected"]=rejected,
                ["events"]=result.Length,["bytes"]=bytes,["limitReached"]=visited==PlaceFrameLimit,["elapsedMs"]=timer.ElapsedMilliseconds});
        return result;
    }
}
