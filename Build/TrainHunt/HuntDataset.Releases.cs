using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Wow.Training;

internal static partial class HuntDataset
{
    internal sealed record ReleaseEntry(string Slot,string Model,string Version,string TrialSha256,string TrialJson);
    internal sealed record ReleaseReceipt(int Format,string Client,string Archive,string ArchiveSha256,
        DateTimeOffset CreatedUtc,ReleaseEntry[] Models)
    {
        public string? PreviousArchiveSha256 {get;init;}
        public string? RollbackSourceSha256 {get;init;}
        public RollbackEntry[]? Rollback {get;init;}
    }
    internal sealed record RollbackEntry(string Slot,string From,string? To);
    internal sealed record ReleaseImpact(string Receipt,string Client,string ArchiveSha256,string ArchiveStatus,
        string Model,string Version,string Round,string Role,int? Effective,string[] Batches);
    internal sealed record ImpactReport(int Packages,int Models,int Unlinked,ReleaseImpact[] Results);

    private static ReleaseReceipt ReadReceipt(string file)
    {
        var release=JsonSerializer.Deserialize<ReleaseReceipt>(File.ReadAllBytes(file));
        if (release is not {Format:1,Models:not null,ArchiveSha256.Length:64,Archive.Length:>0} ||
            release.CreatedUtc==default || !Version.TryParse(release.Client,out _) || Path.GetFileName(release.Archive)!=release.Archive ||
            !release.Archive.EndsWith(".zip",StringComparison.OrdinalIgnoreCase) ||
            !release.ArchiveSha256.All(char.IsAsciiHexDigit) ||
            release.Models.Length==0 && release.Rollback is not {Length:>0} ||
            release.Rollback!=null && (release.PreviousArchiveSha256 is not {Length:64} ||
                release.RollbackSourceSha256 is not {Length:64} || release.Rollback.Length==0 ||
                release.Rollback.Any(x=>x==null || string.IsNullOrEmpty(x.Slot) || x.From is not {Length:16} ||
                    x.To!=release.Models.SingleOrDefault(m=>m.Slot==x.Slot)?.Version)))
            throw new InvalidDataException($"Invalid release receipt {file}");
        return release;
    }

    internal sealed record ReleaseChange(string Slot,string? Previous,string? Current,string Action);
    internal static ReleaseChange[] VerifyTransition(string previous,string current,string root,string? rollback)
    {
        var (old,oldModels)=VerifyRelease(previous,root);
        var (next,nextModels)=VerifyRelease(current,root);
        if (next.PreviousArchiveSha256!=old.ArchiveSha256 || Version.Parse(next.Client)<=Version.Parse(old.Client))
            throw new InvalidDataException("Release lineage or client version mismatch");
        var restored=new Dictionary<string,VerifiedTrial>();
        if (next.Rollback!=null)
        {
            if (rollback==null) throw new InvalidDataException("Missing rollback source");
            var source=VerifyRelease(rollback,root);
            if (source.Item1.ArchiveSha256!=next.RollbackSourceSha256 ||
                Version.Parse(source.Item1.Client)>=Version.Parse(old.Client))
                throw new InvalidDataException("Wrong rollback source");
            restored=source.Item2;
        }
        else if (rollback!=null) throw new InvalidDataException("Unexpected rollback source");
        var changes=new List<ReleaseChange>();
        foreach(var slot in oldModels.Keys.Union(nextModels.Keys))
        {
            var before=oldModels.GetValueOrDefault(slot)?.Trial;
            var after=nextModels.GetValueOrDefault(slot)?.Trial;
            var action=next.Rollback?.SingleOrDefault(x=>x.Slot==slot);
            string kind;
            if (action!=null)
            {
                if (before==null || action.From!=before.Version || action.To==action.From ||
                    restored.GetValueOrDefault(slot)?.Trial.ModelSha256!=after?.ModelSha256 ||
                    after!=null && after.Model!=before.Model)
                    throw new InvalidDataException($"Invalid rollback for {slot}");
                kind=after==null?"removed":"restored";
            }
            else if (before==null) kind="added";
            else if (after==null) throw new InvalidDataException($"Unrecorded removal of {slot}");
            else if (before.ModelSha256==after.ModelSha256) kind="retained";
            else if (after.Upgrade is {Improved:true} upgrade && after.Model==before.Model &&
                upgrade.PreviousVersion==before.Version && upgrade.PreviousPackage==old.ArchiveSha256 &&
                upgrade.PreviousModel==before.ModelSha256) kind="upgraded";
            else throw new InvalidDataException($"Unverified replacement of {slot}");
            changes.Add(new(slot,before?.Version,after?.Version,kind));
        }
        if (next.Rollback!=null && next.Rollback.Any(x=>!oldModels.ContainsKey(x.Slot)))
            throw new InvalidDataException("Unknown rollback slot");
        return changes.ToArray();
    }

    private static TrialModel ReadTrial(string file,ReleaseEntry item)
    {
        var trial=JsonSerializer.Deserialize<TrialModel>(item.TrialJson);
        if (trial==null || !Tasks.Contains(item.Model) || trial.Model!=item.Model ||
            trial.Version!=item.Version || trial.ModelSha256.Length!=64 ||
            trial.ModelSha256[..16]!=trial.Version ||
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(item.TrialJson)))!=item.TrialSha256)
            throw new InvalidDataException($"Inconsistent trial record {file}");
        return trial;
    }

    // Neither a release nor a validation receipt proves installation. Keep unresolved releases
    // visible so a missing private folder cannot be mistaken for an unaffected customer.
    internal static ImpactReport Impact(string customer,string trainingRoot,string releaseRoot)
    {
        if (string.IsNullOrWhiteSpace(customer)) throw new ArgumentException("Missing customer alias");
        static IEnumerable<string> Files(string root,string name) => Directory.EnumerateFiles(root,name,
            new EnumerationOptions {RecurseSubdirectories=true,IgnoreInaccessible=false,
                AttributesToSkip=FileAttributes.ReparsePoint}).Order(StringComparer.Ordinal);
        var rounds=Files(trainingRoot,Manifest).ToLookup(Digest,StringComparer.Ordinal);
        var matches=new List<ReleaseImpact>();
        int packages=0,models=0,unlinked=0;
        foreach (var file in Files(releaseRoot,"hunt-release.json"))
        {
            var release=ReadReceipt(file);
            packages++;
            var archive=Path.Combine(Path.GetDirectoryName(file)!,release.Archive);
            var status=!File.Exists(archive) ? "missing" :
                Digest(archive)==release.ArchiveSha256 ? "verified" : "changed";
            foreach (var item in release.Models)
            {
                models++;
                var trial=ReadTrial(file,item);
                TrainingRun? run=null;
                foreach (var path in rounds[trial.Round])
                {
                    var proof=Path.Combine(Path.GetDirectoryName(path)!,"validated-"+trial.Model+".sha256");
                    if (!File.Exists(proof) || File.ReadAllText(proof)!=item.TrialSha256) continue;
                    run=JsonSerializer.Deserialize<TrainingRun>(File.ReadAllBytes(path))
                        ?? throw new InvalidDataException("Unreadable private training run");
                    break;
                }
                var role=run==null ? "unlinked" : run.Validation==customer ? "validation" :
                    run.Reserved==customer ? "final-test" : run.Training.Contains(customer) ? "training" : null;
                if (role==null) continue;
                if (run==null) unlinked++;
                var candidate=run?.Results.Single(x=>x.Model==trial.Model && x.Revision==trial.Version);
                int? effective=role=="training" ?
                    candidate?.Weights?.Sources.SingleOrDefault(x=>x.Customer==customer)?.Effective??0 : null;
                matches.Add(new(Path.GetRelativePath(releaseRoot,file),release.Client,release.ArchiveSha256,
                    status,trial.Model,trial.Version,trial.Round,role,effective,
                    run?.Batches.Where(b=>b.Source==customer).Select(b=>b.Id).ToArray()??[]));
            }
        }
        if (packages==0) throw new InvalidDataException("No hunt release receipts found under the release root");
        return new(packages,models,unlinked,matches.ToArray());
    }
}
