using System.Text.Json;
using Microsoft.Data.Sqlite;
using Wow.Core.Hunting;

namespace Wow.Training;

internal static partial class HuntDataset
{
    private const string Ledger="private-series.log";
    private const string SeriesId="private-series.id";
    private const string Tested="private-final-started.txt";

    private static IEnumerable<(string Kind,Guid Id)> Identities(HuntTrainingFrame f)
    {
        yield return ("run",f.Run);
        if (f.Origin!=null) yield return ("installation",f.Origin.Installation);
        if (f.Search?.Area?.Trial is {} area) yield return ("area",area.Id);
        if (f.PatrolDecision?.Trial is {} trial) yield return ("routeTrial",trial.Id);
        if (f.SwitchTrialId is { } drawId) yield return ("switchTrial",drawId);
        if (f.Choice?.Clearance?.Draw is {} draw) yield return ("clearance",draw.Id);
        if (f.Choice?.Cycle is { } cycle) yield return ("cycle",cycle.Id);
        if (f.Battle is { } battle && battle!=Guid.Empty) yield return ("battle",battle);
        if (f.Skills!=null) foreach (var s in f.Skills) yield return ("battle",s.Battle);
        if (f.Pull!=null) {yield return ("pull",f.Pull.Id); yield return ("battle",f.Pull.Battle);}
        if (f.Shift!=null) {yield return ("shift",f.Shift.Id); yield return ("battle",f.Shift.Battle);}
        if (f.Chain!=null) {yield return ("chain",f.Chain.Id); yield return ("battle",f.Chain.Battle);}
        if (f.Formation!=null) {yield return ("formation",f.Formation.Id); yield return ("battle",f.Formation.Evidence.Battle);}
        if (f.ReturnPath!=null) yield return ("trip",f.ReturnPath.Trip);
        if (f.ReturnResult!=null) yield return ("trip",f.ReturnResult.Trip);
        if (f.Exit!=null) yield return ("exit",f.Exit.Id);
        if (f.Retreat!=null) yield return ("retreat",f.Retreat.Id);
        if (f.RespawnActions!=null) foreach (var a in f.RespawnActions) yield return ("episode",a.Episode);
    }

    internal static Dictionary<string,string> CustomerAliases(string data)
    {
        var owners=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(data)) return owners;
        using var db=Open(data,SqliteOpenMode.ReadOnly);
        using var command=db.CreateCommand();
        command.CommandText="SELECT DISTINCT Source FROM Runs";
        using var rows=command.ExecuteReader();
        while (rows.Read())
        {
            var source=rows.GetString(0);
            if (!owners.TryAdd(source,source)) throw new InvalidDataException("Ambiguous customer aliases");
        }
        return owners;
    }

    private static IEnumerable<(string Owner,HuntTrainingFrame Frame)> PartitionRows(string data,bool ordered=false)
    {
        using var db=Open(data,SqliteOpenMode.ReadOnly);
        using var cmd=db.CreateCommand();
        cmd.CommandText="SELECT Source,Frame FROM Samples JOIN Runs USING(Run)"+(ordered?" ORDER BY Samples.Run,Seq":"");
        using var rows=cmd.ExecuteReader();
        while (rows.Read()) yield return (rows.GetString(0),HuntTrainingFrame.Parse((byte[])rows[1]));
    }

    internal static void CheckPartitions(string data,bool strict=false)
    {
        var owners=new Dictionary<(string,Guid),string>();
        foreach (var (owner,f) in PartitionRows(data))
        {
            if (strict && f.Origin==null) throw new InvalidDataException("Missing installation identity for series");
            foreach (var key in Identities(f))
                if (!owners.TryAdd(key,owner) && owners[key]!=owner)
                    throw new InvalidDataException($"Shared {key.Kind} across customers {owners[key]} and {owner}");
        }
    }

    private static FileStream LockSeries(string root)=>new(Path.Combine(root,"private-series.lock"),
        FileMode.CreateNew,FileAccess.Write,FileShare.None,1,FileOptions.DeleteOnClose);

    internal static TrainingRun TrainSeries(string dataset,string validation,string reserved,string folder,bool rejectRepeat=false)
    {
        var root=Directory.GetParent(Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)))!.FullName;
        Directory.CreateDirectory(root);
        using var lease=LockSeries(root);
        var marker=Path.Combine(root,SeriesId);
        if (!File.Exists(marker))
        {
            if (File.Exists(Path.Combine(root,Ledger))) throw new InvalidDataException("Missing training series identity");
            File.WriteAllText(marker,Guid.NewGuid().ToString("N"));
            File.WriteAllText(Path.Combine(root,Ledger),"");
        }
        var series=Guid.ParseExact(File.ReadAllText(marker),"N");
        var run=TrainAll(dataset,validation,reserved,folder,series,rejectRepeat);
        File.AppendAllLines(Path.Combine(root,Ledger),[Digest(Path.Combine(folder,Manifest))]);
        return run;
    }

    private static string[] CheckHistory(string folder,string data,string reserved,Guid series,string? validation=null)
    {
        var here=Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        var root=Directory.GetParent(here)!.FullName;
        if (File.ReadAllText(Path.Combine(root,SeriesId))!=series.ToString("N"))
            throw new InvalidDataException("Training series changed");
        var holdout=new HashSet<(string,Guid)>();
        foreach (var (owner,f) in PartitionRows(data))
            if (owner==reserved) holdout.UnionWith(Identities(f));
        if (holdout.Count==0) throw new InvalidDataException("Missing final customer");
        var current=validation==null?null:Batches(data).Select(b=>(b.Source,b.Id)).ToHashSet();
        var rounds=new List<string>();
        var ledger=File.ReadAllLines(Path.Combine(root,Ledger)).ToHashSet(StringComparer.Ordinal);
        var seen=new HashSet<string>(StringComparer.Ordinal);
        void Register(string dir,string digest)
        {
            seen.Add(digest);
            if (File.Exists(Path.Combine(dir,Tested))) seen.Add("tested "+digest);
        }
        foreach (var dir in Directory.EnumerateDirectories(root).Order(StringComparer.Ordinal))
        {
            if (dir.Equals(here,StringComparison.OrdinalIgnoreCase)) continue;
            var manifest=Path.Combine(dir,Manifest);
            if (!File.Exists(manifest)) continue;
            var prior=JsonSerializer.Deserialize<TrainingRun>(File.ReadAllBytes(manifest))
                ?? throw new InvalidDataException("Missing previous manifest");
            var old=Path.Combine(dir,Frozen);
            if (prior.Series!=null && prior.Series!=series || File.Exists(old+"-wal") ||
                File.Exists(old+"-journal") || Digest(old)!=prior.Snapshot)
                throw new InvalidDataException("Previous training snapshot changed");
            if (current!=null && prior.Validation==validation && prior.Reserved==reserved &&
                current.SetEquals(prior.Batches.Select(b=>(b.Source,b.Id))))
                throw new InvalidDataException($"Same batches and customer split as {Path.GetFileName(dir)}");
            // Older workflows leave no evidence of failed final tests. Treat them as exposed.
            bool exposed=prior.Series==null || File.Exists(Path.Combine(dir,Tested));
            foreach (var (owner,f) in PartitionRows(old))
            {
                if (!exposed && owner==prior.Reserved) continue;
                if (f.Origin==null) throw new InvalidDataException("Missing previous installation identity");
                if (owner.Equals(reserved,StringComparison.OrdinalIgnoreCase) || Identities(f).Any(holdout.Contains))
                    throw new InvalidDataException($"Final customer overlaps previous round {Path.GetFileName(dir)}");
            }
            var digest=Digest(manifest);
            Register(dir,digest);
            rounds.Add(digest);
        }
        var active=Path.Combine(here,Manifest);
        if (File.Exists(active)) Register(here,Digest(active));
        if (!ledger.IsSubsetOf(seen)) throw new InvalidDataException("A registered round was removed or changed");
        return rounds.ToArray();
    }

    private static void ReserveFinal(string folder,string data,TrainingRun run,string model,string[]? selection=null)
    {
        if (run.Series is not { } series)
        {
            if (selection!=null) throw new InvalidDataException("Use a series training round");
            return;
        }
        var root=Directory.GetParent(Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)))!.FullName;
        using var lease=LockSeries(root);
        var history=CheckHistory(folder,data,run.Reserved,series);
        if (run.History==null || run.History.Except(history).Any())
            throw new InvalidDataException("Previous training round removed or changed");
        var marker=Path.Combine(folder,Tested);
        var list=Path.Combine(folder,"private-final-models.json");
        if (File.Exists(list))
        {
            var fixedModels=JsonSerializer.Deserialize<string[]>(File.ReadAllBytes(list))!;
            if (!fixedModels.Contains(model) || selection!=null && !fixedModels.SequenceEqual(selection))
                throw new InvalidDataException("Model outside the fixed final test selection");
        }
        else if (selection!=null)
        {
            if (File.Exists(marker)) throw new InvalidDataException("Final test has already started");
            using var output=new FileStream(list,FileMode.CreateNew,FileAccess.Write,FileShare.None);
            JsonSerializer.Serialize(output,selection);
        }
        if (!File.Exists(marker))
        {
            File.WriteAllLines(marker,history);
            File.AppendAllLines(Path.Combine(root,Ledger),["tested "+Digest(Path.Combine(folder,Manifest))]);
        }
    }
}
