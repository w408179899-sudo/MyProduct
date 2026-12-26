using System.Text.Json;
using Microsoft.Data.Sqlite;
using Wow.Core.Hunting;

namespace Wow.Training;

internal static partial class HuntDataset
{
    internal sealed record UpgradeScore(int Events,int Adverse,double Current,double Candidate)
    {
        public double Change=>Candidate-Current;
    }
    internal sealed record UpgradeEvidence(string PreviousVersion,string PreviousPackage,string PreviousModel,
        UpgradeScore All,UpgradeScore Matched,int LostCoverage,int GainedCoverage,int Unknown,int RegressedScenes)
    {
        public bool Improved=>All.Change<0 && Matched.Change<0 && LostCoverage==0;
    }
    internal sealed record UpgradeScene(byte ClassId,uint Map,string Health,string Phase,UpgradeScore Scores);
    internal sealed record UpgradeReview(UpgradeEvidence Evidence,UpgradeScene[] Scenes);
    private sealed class PairedErrors
    {
        private int _events,_adverse;
        private decimal _old,_next;
        internal void Add(bool loss,double previous,double proposed)
        {
            _events++;
            if (loss) _adverse++;
            var actual=loss?1:0;
            _old+=(decimal)Math.Pow(previous-actual,2);
            _next+=(decimal)Math.Pow(proposed-actual,2);
        }
        internal UpgradeScore Score()=>_events==0?throw new InvalidDataException("No shared supported final-test observations"):
            new(_events,_adverse,(double)(_old/_events),(double)(_next/_events));
    }

    private static void CheckIndependent(string previous,string current,string reserved)
    {
        // Read the actual frozen rows, including runs imported before the batch index existed.
        var identities=new HashSet<(string,Guid)>();
        void Scan(string file,bool holdout)
        {
            using var db=Open(file,SqliteOpenMode.ReadOnly);
            using var cmd=db.CreateCommand();
            cmd.CommandText="SELECT Source,Frame FROM Samples JOIN Runs USING(Run)"+
                (holdout?" WHERE Source=$reserved":"");
            if (holdout) cmd.Parameters.AddWithValue("$reserved",reserved);
            using var rows=cmd.ExecuteReader();
            while (rows.Read())
            {
                var f=HuntTrainingFrame.Parse((byte[])rows[1]);
                if (f.Origin==null) throw new InvalidDataException("Missing installation identity for upgrade comparison");
                if (holdout)
                {
                    identities.UnionWith(Identities(f));
                }
                else if (string.Equals(rows.GetString(0),reserved,StringComparison.OrdinalIgnoreCase) ||
                    Identities(f).Any(identities.Contains))
                    throw new InvalidDataException("Final test customer overlaps the previous training round");
            }
        }
        Scan(current,true);
        Scan(previous,false);
    }

    internal static TrialModel StageUpgrade(string folder,string model,string receipt,string oldFolder,
        string destination,Action<UpgradeReview>? report=null)
    {
        using var lease=LockStage(folder,model);
        var path=Path.GetFullPath(destination);
        if (Directory.Exists(path) || File.Exists(path)) throw new IOException("Use a new trial directory");
        var (manifest,run,data,bytes,next)=VerifiedCandidate(folder,model);
        var release=ReadReceipt(receipt);
        var archive=Path.Combine(Path.GetDirectoryName(Path.GetFullPath(receipt))!,release.Archive);
        if (Digest(archive)!=release.ArchiveSha256) throw new InvalidDataException("Release archive changed");
        var item=release.Models.SingleOrDefault(x=>x.Slot==Slot(model));
        if (item==null || item.Model!=model)
            throw new InvalidDataException("Need a released model of the same family");
        var trial=ReadTrial(receipt,item);
        var oldManifest=Path.Combine(oldFolder,Manifest);
        var oldData=Path.Combine(oldFolder,Frozen);
        var priorPath=Path.Combine(oldFolder,model+".json");
        var prior=JsonSerializer.Deserialize<TrainingRun>(File.ReadAllBytes(oldManifest));
        if (prior==null || Digest(oldManifest)!=trial.Round || Digest(oldData)!=prior.Snapshot ||
            File.Exists(oldData+"-wal") || File.Exists(oldData+"-journal") ||
            File.ReadAllText(Path.Combine(oldFolder,"validated-"+model+".sha256"))!=item.TrialSha256 ||
            Digest(priorPath)!=trial.ModelSha256)
            throw new InvalidDataException("Previous training evidence changed");
        using var file=File.OpenRead(priorPath);
        var current=HuntLossModel.Load(file,model);
        if (current==null || current.Revision!=trial.Version || current.Revision==next.Revision)
            throw new InvalidDataException("Need distinct verified revisions");
        CheckIndependent(oldData,data,run.Reserved);

        // Bind this private round to its comparator before inspecting any final outcomes.
        var binding=UpgradeBinding(folder,model);
        var identity=release.ArchiveSha256+" "+item.TrialSha256+" "+next.Revision+" "+
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(manifest));
        if (!File.Exists(binding))
        {
            if (File.Exists(Path.Combine(folder,"validated-"+model+".sha256")))
                throw new InvalidDataException("Final test already performed without this comparator");
            using var stream=new FileStream(binding,FileMode.CreateNew,FileAccess.Write,FileShare.None);
            stream.Write(System.Text.Encoding.UTF8.GetBytes(identity));
        }
        if (File.ReadAllText(binding)!=identity) throw new InvalidDataException("Upgrade comparator changed");

        ReserveFinal(folder,data,run,model);
        var all=new PairedErrors();
        var matched=new PairedErrors();
        var groups=new Dictionary<(byte ClassId,uint Map,string Hp,string Phase),PairedErrors>();
        int lost=0,gained=0,unknown=0;
        foreach (var (owner,f,outcome) in Outcomes(data,model))
        {
            if (owner!=run.Reserved || model==ReturnForecast.Family && f.ReturnPath?.Choice is {Trial:false}) continue;
            if (outcome is not { } loss) { unknown++; continue; }
            var old=current.Buckets.GetValueOrDefault(Key(f,current));
            var proposed=next.Buckets.GetValueOrDefault(Key(f,next));
            var had=HuntLossModel.Supported(model,old);
            var has=HuntLossModel.Supported(model,proposed);
            var a=had?old!.Probability:current.Prior;
            var b=has?proposed!.Probability:next.Prior;
            all.Add(loss,a,b);
            if (had && has) matched.Add(loss,a,b);
            if (had && !has) lost++;
            if (!had && has) gained++;
            var hp=f.Hp switch {null=>"unknown",<35=>"low",<70=>"mid",_=>"high"};
            var scene=(f.ClassId,f.Map,hp,f.Phase);
            if (!groups.TryGetValue(scene,out var group)) groups.Add(scene,group=new());
            group.Add(loss,a,b);
        }
        var scenes=groups.Select(x=>new UpgradeScene(x.Key.ClassId,x.Key.Map,x.Key.Hp,x.Key.Phase,x.Value.Score()))
            .OrderByDescending(x=>x.Scores.Change).ThenByDescending(x=>x.Scores.Events)
            .ThenBy(x=>x.ClassId).ThenBy(x=>x.Map).ThenBy(x=>x.Health,StringComparer.Ordinal)
            .ThenBy(x=>x.Phase,StringComparer.Ordinal).ToArray();
        var evidence=new UpgradeEvidence(trial.Version,release.ArchiveSha256,trial.ModelSha256,
            all.Score(),matched.Score(),lost,gained,unknown,scenes.Count(s=>s.Scores.Change>0));
        report?.Invoke(new(evidence,scenes));
        if (!evidence.Improved)
            throw new InvalidDataException("Upgrade must improve overall and shared predictions without losing coverage");
        if (Digest(data)!=run.Snapshot || Digest(oldData)!=prior.Snapshot)
            throw new InvalidDataException("Training evidence changed during comparison");
        return FinalTest(folder,model,path,manifest,run,data,bytes,next,evidence);
    }

    private static FileStream LockStage(string folder,string model)
    {
        if (!Tasks.Contains(model)) throw new InvalidDataException("Unknown model family");
        return new FileStream(Path.Combine(folder,"stage-"+model+".lock"),FileMode.CreateNew,
            FileAccess.Write,FileShare.None,1,FileOptions.DeleteOnClose);
    }

    private static string UpgradeBinding(string folder,string model)=>Path.Combine(folder,"upgrade-"+model+".txt");
}
