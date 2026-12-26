using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Wow.Core.Skills;

namespace Wow.Core.Hunting;

// The signed manifest describes a complete overlay on the built-in resources.
// No filename supplied by an archive is used as a destination path.
internal sealed record ModelManifest(int Format, long Version, string Channel, Dictionary<string,string> Files);
internal sealed class ModelBundle
{
    internal const int Limit = 16*1024*1024;
    internal const string Publisher = "WOWwow.ModelPublisher.v1";
    private const string PublicKey = "RUNTMSAAAACjDg/TYr1iGtGZHDE100bEzVQqRWyPi45mKdN7VCih8vn6wLdeMRQhCZJZCJUE/wWMk43GsQccggXU7Kk8h0we";
    internal static readonly Dictionary<string,string> Slots = new(StringComparer.Ordinal)
    {
        ["hunt-loss-v1"]="Loss", ["hunt-loss-v2"]="Loss", ["hunt-exit-v1"]="Exit",
        ["hunt-retreat-v1"]="Retreat", ["hunt-target-v1"]="Target", ["hunt-target-adds-v1"]="Target",
        ["hunt-pressure-v1"]="Pressure", ["hunt-pressure-v2"]="Pressure", ["hunt-pull-v1"]="Pull",
        ["hunt-shift-v1"]="Shift", ["hunt-route-loss-v1"]="RouteLoss", ["hunt-clearance-v1"]="Clearance",
        ["hunt-patrol-v1"]="Patrol", ["hunt-area-v1"]="Area", ["hunt-area-v2"]="Area",
        ["hunt-cycle-v1"]="Cycle", ["hunt-approach-v1"]="Approach", ["hunt-switch-risk-v1"]="SwitchRisk",
        ["hunt-return-v1"]="Return", ["hunt-respawn-v1"]="Respawn", ["hunt-place-v1"]="Place",
        ["hunt-leg-v1"]="Leg", ["hunt-trail-v1"]="Trail", ["hunt-pack-v1"]="Pack",
        ["hunt-finish-v1"]="Finish", ["hunt-capacity-v1"]="Capacity"
    };
    internal ModelManifest Manifest {get;}
    internal Dictionary<string,byte[]> Files {get;} = new(StringComparer.Ordinal);
    internal Dictionary<string,HuntLossModel> Hunt {get;} = new(StringComparer.Ordinal);
    internal CombatSequenceModel? Seed {get; private set;}
    internal long Version => Manifest.Version;
    private ModelBundle(ModelManifest manifest) => Manifest=manifest;
    internal static string Digest(byte[] bytes)=>Convert.ToHexString(SHA256.HashData(bytes));
    internal static ModelBundle Read(byte[] bytes,bool allowLocal)
    {
        if (bytes.Length>Limit) throw new InvalidDataException("Model archive exceeds 16 MiB.");
        using var zip=new ZipArchive(new MemoryStream(bytes),ZipArchiveMode.Read);
        int remaining=Limit;
        byte[] Entry(string name,int max)
        {
            var entry=zip.GetEntry(name) ?? throw new InvalidDataException("Missing "+name);
            if (entry.Length<=0 || entry.Length>Math.Min(max,remaining)) throw new InvalidDataException("Invalid model length.");
            remaining-=(int)entry.Length;
            using var stream=entry.Open();
            var content=new byte[(int)entry.Length];
            stream.ReadExactly(content);
            if(stream.ReadByte()!=-1) throw new InvalidDataException("Extra model data.");
            return content;
        }
        var raw=Entry("manifest.json",8192);
        using var key=CngKey.Import(Convert.FromBase64String(PublicKey),CngKeyBlobFormat.EccPublicBlob);
        using var verifier=new ECDsaCng(key);
        if (!verifier.VerifyData(raw,Entry("signature.bin",128),HashAlgorithmName.SHA256))
            throw new InvalidDataException("模型包签名验证失败");
        var metadata=JsonSerializer.Deserialize<ModelManifest>(raw);
        if (metadata is not { Format:1,Version:>0,Files.Count:>0 and <=24 } ||
            metadata.Channel!="stable" && !(allowLocal && metadata.Channel=="local") ||
            zip.Entries.Count!=metadata.Files.Count+2)
            throw new InvalidDataException("模型包格式或发布渠道不兼容");
        var bundle=new ModelBundle(metadata);
        foreach(var (slot,hash) in metadata.Files)
        {
            var data=Entry(slot+".json",slot=="Sequence"?512*1024:4*1024*1024);
            if (Digest(data)!=hash) throw new InvalidDataException("模型文件损坏 "+slot);
            using var input=new MemoryStream(data,false);
            switch(slot)
            {
                case "Combat":
                    if(RogueLearningModel.Read(input).Samples<=0) throw new InvalidDataException("Invalid combat model");
                    break;
                case "Sequence":
                    var seed=CombatSequenceModel.Read(data);
                    if(seed.Samples<=0 || seed.Cells.Any(c=>c.Kit!="seed")) throw new InvalidDataException("Invalid seed");
                    bundle.Seed=seed;
                    break;
                default:
                    var model=HuntLossModel.Load(input,null);
                    if(model==null || Slots.GetValueOrDefault(model.Model)!=slot)
                        throw new InvalidDataException("模型类型不匹配 "+slot);
                    bundle.Hunt.Add(slot,model);
                    break;
            }
            bundle.Files.Add(slot,data);
        }
        if ((bundle.Hunt.ContainsKey("Pull") || bundle.Hunt.ContainsKey("Shift")) &&
            bundle.Hunt.GetValueOrDefault("Target")?.Model!=HuntLossModel.Adds)
            throw new InvalidDataException("拉怪模型需要额外引怪预测模型");
        return bundle;
    }
#if DEBUG
    internal static byte[] Sign(Dictionary<string,byte[]> files, string channel, long version)
    {
        using var key=CngKey.Open(Publisher);
        using var signer=new ECDsaCng(key);
        var manifest=JsonSerializer.SerializeToUtf8Bytes(new ModelManifest(1,version,channel,
            files.ToDictionary(x=>x.Key,x=>Digest(x.Value))));
        using var output=new MemoryStream();
        using (var zip=new ZipArchive(output,ZipArchiveMode.Create,true))
        {
            void Put(string name,byte[] value)
            {
                using var stream=zip.CreateEntry(name).Open();
                stream.Write(value);
            }
            Put("manifest.json",manifest);
            Put("signature.bin",signer.SignData(manifest,HashAlgorithmName.SHA256));
            foreach(var file in files) Put(file.Key+".json",file.Value);
        }
        var bytes=output.ToArray();
        Read(bytes,true);
        return bytes;
    }
#endif
}
