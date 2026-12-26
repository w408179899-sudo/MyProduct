#if DEBUG
using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Wow.Core.Hunting;
using Wow.Core.Skills;

namespace Wow.Infrastructure.Paths;

// Kept out of the customer build. Trainers run once per machine/user, never on the input loop.
internal static class ModelWorkshop
{
    private static string Source([CallerFilePath]string path="")=>Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!,"../../.."));
    private static readonly string Repo=Source();
    internal static readonly string Work=Path.Combine(Repo,".artifacts","model-center");
    internal static readonly string Stable=Path.Combine(Work,"stable.zip");
    internal static readonly string Report=Path.Combine(Work,"latest.txt");
    private static readonly string Input=Path.Combine(Work,"incoming");
    private static readonly string Tools=Path.Combine(Work,"tools");
    private static readonly string SourceDb=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"WOWwow","config","combat-learning.db");
    private static readonly string Dataset=Path.Combine(Work,"observations.db");
    private static readonly ModelLibrary Lib=ModelLibrary.Default;
    internal static bool Available=>File.Exists(Path.Combine(Repo,"Build","TrainHunt","TrainHunt.csproj")) &&
        CngKey.Exists(ModelBundle.Publisher);
    internal static bool Automatic
    {
        get=>File.Exists(Path.Combine(Work,"auto.on"));
        set
        {
            var path=Path.Combine(Work,"auto.on");
            if(value) ModelLibrary.Atomic(path,[]); else File.Delete(path);
        }
    }
    private static FileStream Exclusive()
    {
        if(!Available) throw new InvalidOperationException("本机缺少训练项目或签名密钥");
        Directory.CreateDirectory(Work);
        try {return new(Path.Combine(Work,"training.lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);}
        catch(IOException){throw new InvalidOperationException("训练任务正在运行");}
    }
    private static string Tool(string tool)=>Path.Combine(Tools,"bin",tool,"release",tool+".exe");
    private static string Run(string tool, params string[] args)
    {
        var info=new ProcessStartInfo(tool=="dotnet"?tool:Tool(tool)) {WorkingDirectory=Repo,UseShellExecute=false,
            RedirectStandardOutput=true,RedirectStandardError=true,CreateNoWindow=true,StandardOutputEncoding=Encoding.UTF8,
            StandardErrorEncoding=Encoding.UTF8};
        info.Environment["DOTNET_PROCESSOR_COUNT"]="2";
        info.Environment["DOTNET_GCHeapHardLimit"]="20000000";
        foreach(var arg in args) info.ArgumentList.Add(arg);
        using var p=Process.Start(info)??throw new InvalidOperationException(tool);
        try {p.PriorityClass=ProcessPriorityClass.BelowNormal;} catch(InvalidOperationException){}
        var output=p.StandardOutput.ReadToEndAsync();
        var error=p.StandardError.ReadToEndAsync();
        if(!p.WaitForExit(900000)) {p.Kill(true); throw new TimeoutException(tool);}
        var text=output.GetAwaiter().GetResult();
        if(p.ExitCode!=0 && !(p.ExitCode==3 && args[0] is "--upgrade" or "stage-selected"))
            throw new InvalidDataException(tool+" "+args[0]+" "+error.GetAwaiter().GetResult()+" "+text[..Math.Min(text.Length,800)]);
        return text;
    }
    private static void Build()
    {
        foreach (var tool in new[]{"TrainRogue","TrainHunt"})
            Run("dotnet","build","Build/"+tool,"-c","Release","--artifacts-path",Tools,"-v:q");
    }
    private static string[] CombatFiles()=>!Directory.Exists(Input)?[]:
        Directory.GetFiles(Input,"*.jsonl.gz",SearchOption.AllDirectories);
    internal static int Import(string source,string[] paths)
    {
        using var gate=Exclusive();
        if(source.Length is <1 or >32 || !source.All(c=>char.IsAsciiLetterOrDigit(c)||c=='-'||c=='_') ||
            source.Equals("local",StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("客户代号请用字母、数字、下划线或短横线，local 留给本机");
        Build();
        Directory.CreateDirectory(Input);
        int added=0;
        foreach(var path in paths)
        {
            if(!path.EndsWith(".jsonl.gz",StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("仅支持 .jsonl.gz");
            using var file=File.OpenRead(path);
            var digest=Convert.ToHexString(SHA256.HashData(file));
            file.Position=0;
            using var zip=new GZipStream(file,CompressionMode.Decompress,true);
            using var reader=new StreamReader(zip);
            var first=new char[160];
            var prefix=new string(first,0,reader.ReadBlock(first,0,first.Length));
            if(prefix.Contains("combat-training-v2",StringComparison.Ordinal))
            {
                var target=Path.Combine(Input,digest+".jsonl.gz");
                if(File.Exists(target)) continue;
                Run("TrainRogue","--class-stats",path);
                var temp=target+".tmp";
                File.Copy(path,temp,true);
                File.Move(temp,target);
                added++;
            }
            else
            {
                var result=Run("TrainHunt","import",Dataset,source,path);
                using var doc=JsonDocument.Parse(result);
                if(doc.RootElement.GetProperty("Batch").GetProperty("Added").GetInt32()>0) added++;
            }
        }
        return added;
    }
    // Retention removes older rows, so table size does not measure new kills.
    internal static (bool Due,string Cursor) CheckProgress(SqliteConnection db,string? previous)
    {
        var parts=previous?.Split(',');
        long battle=0,frame=0;
        bool known=parts is ["v2",_,_] && long.TryParse(parts[1],out battle) &&
            long.TryParse(parts[2],out frame) && battle>=0 && frame>=0;
        using var cmd=db.CreateCommand();
        cmd.CommandText="""
            SELECT coalesce((SELECT max(rowid) FROM Battles),0),
                   coalesce((SELECT max(Id) FROM HuntFrames),0),
                   (SELECT count(*) FROM Battles WHERE rowid>$after AND Contested=0 AND Outcome='kill')
            """;
        cmd.Parameters.AddWithValue("$after",battle);
        using var row=cmd.ExecuteReader();
        row.Read();
        var current=row.GetInt64(0);
        var frames=row.GetInt64(1);
        return (!known || current<battle || frames<frame || row.GetInt64(2)>=30 || frames-frame>=1000,
            $"v2,{current},{frames}");
    }
    private static (bool Due,string Cursor) Progress(string cursor)
    {
        if(!File.Exists(SourceDb)) return (false,"v2,0,0");
        using var db=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=SourceDb,Mode=SqliteOpenMode.ReadOnly,Pooling=false}.ToString());
        db.Open();
        return CheckProgress(db,File.Exists(cursor)?File.ReadAllText(cursor):null);
    }
    private static byte[] BuiltIn(string name)
    {
        using var stream=typeof(ModelWorkshop).Assembly.GetManifestResourceStream(name)??throw new InvalidDataException(name);
        using var buffer=new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }
    internal static string Train(bool automatic=false,bool activate=true)
    {
        using var gate=Exclusive();
        var cursor=Path.Combine(Work,"progress.txt");
        var progress=Progress(cursor);
        if(automatic && !progress.Due) return "等待新增样本";
        Build();
        var stamp=DateTime.UtcNow.Ticks;
        var folder=Path.Combine(Work,"rounds",stamp.ToString());
        var previous=Path.Combine(folder,"previous");
        Directory.CreateDirectory(previous);
        var active=Lib.Load(Lib.State().Active);
        var files=active==null?new Dictionary<string,byte[]>():new(active.Files);
        var report=new StringBuilder().AppendLine(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
        var changes=new List<string>();
        var logs=new List<string>();
        if(CombatFiles().Length>0) logs.Add(Input);
        if(File.Exists(SourceDb))
        {
            logs.Add(SourceDb);
            Run("TrainHunt","import",Dataset,"local",SourceDb);
        }
        foreach(var slot in new[]{"Combat","Sequence"})
        {
            if(logs.Count==0) break;
            var old=Path.Combine(previous,slot+".json");
            File.WriteAllBytes(old,files.GetValueOrDefault(slot)??BuiltIn(slot=="Combat"?RogueLearningModel.ResourceName:CombatSequenceModel.Resource));
            var output=Path.Combine(folder,slot+".json");
            var result=Run("TrainRogue",["--upgrade",slot,old,output,..logs]);
            using var doc=JsonDocument.Parse(result);
            var summary=doc.RootElement;
            report.AppendLine($"{slot}  对比 {summary.GetProperty("Matched")} 步，平均误差 {summary.GetProperty("OldMae").GetDouble():F0} → {summary.GetProperty("NewMae").GetDouble():F0} 毫秒");
            if(summary.GetProperty("Improved").GetBoolean()) {files[slot]=File.ReadAllBytes(output);changes.Add(slot);}
        }
        if(File.Exists(Dataset))
        {
            var existing=new Dictionary<string,string>();
            foreach(var slot in ModelBundle.Slots.Values.Distinct())
            {
                var resource="Wow.Hunt"+slot+".json";
                var data=files.GetValueOrDefault(slot);
                if(data==null && typeof(ModelWorkshop).Assembly.GetManifestResourceNames().Contains(resource))
                    data=BuiltIn(resource);
                if(data==null) continue;
                var model=HuntLossModel.Load(new MemoryStream(data),null)??throw new InvalidDataException(slot);
                existing[slot]=model.Model;
                File.WriteAllBytes(Path.Combine(previous,model.Model+".json"),data);
            }
            var result=Run("TrainHunt","daily",Dataset,previous,folder);
            File.WriteAllText(Path.Combine(folder,"scores.jsonl"),result);
            var candidates=new Dictionary<string,(string Family,double Error)>();
            foreach(var line in result.Split('\n',StringSplitOptions.RemoveEmptyEntries))
            {
                using var doc=JsonDocument.Parse(line);
                var row=doc.RootElement;
                string family=row.GetProperty("Model").GetString()!;
                var slot=ModelBundle.Slots[family];
                if(!row.GetProperty("Improved").GetBoolean() ||
                    existing.TryGetValue(slot,out var current) && current!=family) continue;
                var score=row.GetProperty("Error").GetDouble();
                if(!candidates.TryGetValue(slot,out var other) || score<other.Error)
                    candidates[slot]=(family,score);
            }
            foreach(var (slot,candidate) in candidates)
            {
                if(slot is "Pull" or "Shift" && (candidates.GetValueOrDefault("Target").Family??
                    existing.GetValueOrDefault("Target"))!=HuntLossModel.Adds) continue;
                files[slot]=File.ReadAllBytes(Path.Combine(folder,candidate.Family+".json"));
                changes.Add(slot);
                report.AppendLine($"{slot}  验证误差 {candidate.Error:F5}");
            }
        }
        if(changes.Count>0)
        {
            var bytes=ModelBundle.Sign(files,"local",stamp);
            ModelLibrary.Atomic(Path.Combine(folder,"local.zip"),bytes);
            if(activate) Lib.Install(bytes,expectedActive:active?.Version??0);
            report.AppendLine((activate?"已启用，等待账号切换 ":"已生成试用包 ")+string.Join("、",changes));
        }
        else report.AppendLine("没有通过比较的新候选，保留当前模型");
        var text=report.ToString();
        ModelLibrary.Atomic(Report,Encoding.UTF8.GetBytes(text));
        if(activate) ModelLibrary.Atomic(cursor,Encoding.ASCII.GetBytes(progress.Cursor));
        return text;
    }

    internal static string ValidateCustomers(string validation,string final)
    {
        using var gate=Exclusive();
        Build();
        var round=Path.Combine(Work,"validation",DateTime.UtcNow.Ticks.ToString());
        var output=Run("TrainHunt","train-series",Dataset,validation,final,round);
        var selected=output.Split('\n',StringSplitOptions.RemoveEmptyEntries)
            .Select(x=>JsonSerializer.Deserialize<JsonElement>(x))
            .Where(x=>x.GetProperty("Status").GetString()=="candidate")
            .GroupBy(x=>ModelBundle.Slots[x.GetProperty("Model").GetString()!])
            .Select(x=>x.MinBy(r=>r.GetProperty("Brier").GetDouble()).GetProperty("Model").GetString()!).ToArray();
        if(selected.Length==0) return "当前没有通过独立验证的挂机候选";
        Run("TrainHunt",["stage-selected",round,Path.Combine(round,"trials"),..selected]);
        return "独立验收完成，结果保存在 "+Path.Combine(round,"trials","results.json");
    }

    internal static string Publish(long reviewedVersion,string? approvedRound)
    {
        using var gate=Exclusive();
        if(reviewedVersion!=Lib.State().Active) throw new InvalidOperationException("版本已变更，请刷新后复核");
        var files=File.Exists(Stable)?ModelBundle.Read(ModelLibrary.ReadFile(Stable),false).Files:new Dictionary<string,byte[]>();
        var changed=new List<string>();
        void Add(string slot,byte[] data)
        {
            if(files.TryGetValue(slot,out var old) && old.AsSpan().SequenceEqual(data)) return;
            files[slot]=data;
            changed.Add(slot);
        }
        if(approvedRound==null)
        {
            var current=Lib.Load(reviewedVersion)??throw new InvalidOperationException("当前没有已启用的训练版");
            foreach(var (slot,data) in current.Files)
                if(slot is "Combat" or "Sequence") Add(slot,data);
        }
        else
        {
            var manifest=ModelBundle.Digest(File.ReadAllBytes(Path.Combine(approvedRound,"private-training.json")));
            foreach(var family in ModelBundle.Slots.Keys)
            {
                var dir=Path.Combine(approvedRound,"trials",family);
                if(!File.Exists(Path.Combine(dir,"trial.json"))) continue;
                var receipt=ModelLibrary.ReadFile(Path.Combine(dir,"trial.json"));
                var model=ModelLibrary.ReadFile(Path.Combine(dir,family+".json"));
                using var doc=JsonDocument.Parse(receipt);
                var r=doc.RootElement;
                if(File.ReadAllText(Path.Combine(approvedRound,"validated-"+family+".sha256"))!=ModelBundle.Digest(receipt) ||
                    r.GetProperty("Round").GetString()!=manifest || r.GetProperty("Format").GetInt32()!=3 ||
                    r.GetProperty("Mode").GetString()!="shadow" || r.GetProperty("Model").GetString()!=family ||
                    r.GetProperty("ModelSha256").GetString()!=ModelBundle.Digest(model) ||
                    r.GetProperty("FinalTest").GetInt32()<2 || r.GetProperty("Covered").GetInt32()<2 ||
                    r.GetProperty("Error").GetDouble()>=r.GetProperty("Baseline").GetDouble())
                    throw new InvalidDataException("验收凭据不匹配 "+family);
                Add(ModelBundle.Slots[family],model);
            }
        }
        if(changed.Count==0) throw new InvalidOperationException("没有新的合格模型");
        var now=DateTime.UtcNow;
        var bytes=ModelBundle.Sign(files,"stable",now.Ticks);
        var path=Path.Combine(Work,"published",$"WOWwow-Models-{now.ToLocalTime():yyyyMMdd-HHmm}-{now.Ticks}.zip");
        ModelLibrary.Atomic(path,bytes);
        ModelLibrary.Atomic(Stable,bytes);
        return string.Join("、",changed)+" 已生成客户升级包，未上传。"+Environment.NewLine+path;
    }
}
#endif
