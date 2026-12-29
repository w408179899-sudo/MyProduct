using System.IO.Compression;
using System.Security.Cryptography;
using Wow.Application.Skills;
using Wow.Infrastructure.Vmm;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Skills;
using Wow.Infrastructure.Paths;

namespace Wow.Tests;

internal static class ModelBundleTests
{
    private static void Check(bool condition,string message)
    {
        if(!condition) throw new InvalidOperationException(message);
    }
    private static void Reject(Action action)
    {
        try {action();}
        catch(InvalidDataException) {return;}
        throw new InvalidOperationException("Invalid upgrade accepted");
    }
    internal static async Task Run()
    {
        var automatic = HuntAutomationPolicy.Resolve(CombatLearningMode.Adaptive, _ => null);
        Check(automatic == new HuntAutomationPolicy(true,true,true,true,true,true),"adaptive defaults");
        var defaults = Wow.Core.Accounts.MonsterAvoidanceSettings.Default;
        var disabled = (defaults with { AutoRetreat = false }).NormalizeOverride();
        Check(disabled != null && automatic.ForAccount(disabled) == automatic with { Escape = false, Pressure = false },
            "account disables retreat and pressure only");
        Check(automatic.ForAccount(defaults) == automatic && default(HuntAutomationPolicy).ForAccount(defaults) == default,
            "enabled account respects the runtime policy");
        foreach(var mode in new[]{CombatLearningMode.Off,CombatLearningMode.Collect,CombatLearningMode.Shadow})
        {
            Check(HuntAutomationPolicy.Resolve(mode, _ => null)==default,"passive defaults");
            Check(HuntAutomationPolicy.Resolve(mode, _ => "1") is
                {Exit:false,Target:false,Adds:false,Pressure:false},"model permissions require adaptive");
        }
        Check(HuntAutomationPolicy.Resolve(CombatLearningMode.Adaptive, _ => "0")==default,"explicit disable");
        Check(HuntAutomationPolicy.Resolve(CombatLearningMode.Adaptive,
            key => key is "WOWWOW_HUNT_ESCAPE" or "WOWWOW_APPLY_ADDS_MODEL" ? "0" : null)
            == automatic with {Escape=false,Pressure=false,Adds=false},"pressure depends on retreat and target families stay independent");
        Reject(()=>ModelBundle.Read([1,2,3],false));
        Check(ModelBundle.Slots.Values.Distinct().Count()==22,"hunt slot count");
#if DEBUG
        using(var db=new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:"))
        {
            db.Open();
            using var sql=db.CreateCommand();
            sql.CommandText="""
                CREATE TABLE Battles(Contested INTEGER,Outcome TEXT);
                CREATE TABLE HuntFrames(Id INTEGER PRIMARY KEY);
                INSERT INTO Battles VALUES(0,'kill'),(0,'kill');
                INSERT INTO HuntFrames VALUES(4);
                """;
            sql.ExecuteNonQuery();
            var firstCheck=ModelWorkshop.CheckProgress(db,"2,4");
            Check(firstCheck.Due,"old progress migration");
            sql.CommandText="""
                DELETE FROM Battles WHERE rowid=1;
                INSERT INTO Battles VALUES(1,'kill'),(0,'death');
                WITH RECURSIVE n(i) AS (VALUES(1) UNION ALL SELECT i+1 FROM n WHERE i<29)
                INSERT INTO Battles SELECT 0,'kill' FROM n;
                """;
            sql.ExecuteNonQuery();
            Check(!ModelWorkshop.CheckProgress(db,firstCheck.Cursor).Due,"ignore contested and death");
            sql.CommandText="INSERT INTO Battles VALUES(0,'kill')";
            sql.ExecuteNonQuery();
            var next=ModelWorkshop.CheckProgress(db,firstCheck.Cursor);
            Check(next.Due && !ModelWorkshop.CheckProgress(db,next.Cursor).Due,"retention cannot hide new kills");
            sql.CommandText="INSERT INTO HuntFrames VALUES(1004)";
            sql.ExecuteNonQuery();
            Check(ModelWorkshop.CheckProgress(db,next.Cursor).Due,"frame threshold");
        }
        if(!CngKey.Exists(ModelBundle.Publisher)) return;
        var root=Directory.CreateTempSubdirectory("wow-model-test-");
        var original=ModelLibrary.Current;
        try
        {
            var app=typeof(ModelBundle).Assembly;
            byte[] Resource(string name)
            {
                using var stream=app.GetManifestResourceStream(name)!;
                using var data=new MemoryStream();
                stream.CopyTo(data);
                return data.ToArray();
            }
            var files=new Dictionary<string,byte[]> {["Combat"]=Resource(RogueLearningModel.ResourceName),
                ["Sequence"]=Resource(CombatSequenceModel.Resource)};
            if(app.GetManifestResourceNames().Contains("Wow.HuntLoss.json")) files["Loss"]=Resource("Wow.HuntLoss.json");
            var customer=new ModelLibrary(root.FullName,false);
            long first=DateTime.UtcNow.Ticks;
            var trial=ModelBundle.Sign(files,"local",first);
            Reject(()=>customer.Install(trial));
            var signed=ModelBundle.Sign(files,"stable",first);
            var next=ModelBundle.Sign(new(){["Sequence"]=files["Sequence"]},"stable",first+1);
            Check(customer.Install(signed)==first,"install");
            await using var worker=new WorkerModels(root.FullName,NoOpAppLogger.Instance,customer);
            worker.Start();
            Check(ModelLibrary.ActiveVersion==first && CombatSequenceModel.SeedSha256==ModelBundle.Digest(files["Sequence"]) &&
                RogueLearningModel.Load().Samples>0,"active bundle");
            if(files.TryGetValue("Loss",out var loss))
                Check(HuntLossModel.Embedded?.Revision==ModelBundle.Digest(loss)[..16],"hunt overlay");
            using(var data=new MemoryStream())
            {
                data.Write(next);
                using(var zip=new ZipArchive(data,ZipArchiveMode.Update,true))
                {
                    zip.GetEntry("Sequence.json")!.Delete();
                    using var changed=zip.CreateEntry("Sequence.json").Open();
                    changed.Write([1,2,3]);
                }
                Reject(()=>customer.Install(data.ToArray()));
            }
            Check(customer.State().Active==first,"bad update changed pointer");
            customer.Install(next);
            worker.Poll();
            Check(worker.Pending && ModelLibrary.ActiveVersion==first,"must wait for boundary");
            await worker.ApplyAsync();
            Check(ModelLibrary.ActiveVersion==first+1 && !worker.Pending,"apply after writer drain");
            Reject(()=>customer.Install(signed));
            Check(customer.Rollback()==first && customer.Install(next,true)==first,"rollback persists across auto updates");
            worker.Poll();
            await worker.ApplyAsync();
            Check(ModelLibrary.ActiveVersion==first,"restore");
            File.WriteAllBytes(customer.Archive(first),[1]);
            int failures=0;
            Check(customer.Startup(_=>failures++)?.Version==first+1 && failures==1,"corrupt archive fallback");
            Reject(()=>ModelBundle.Sign(new(){["Target"]=files["Combat"]},"stable",first+2));
        }
        finally {ModelLibrary.Activate(original);root.Delete(true);}
#endif
    }
}
