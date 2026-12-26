using System.Security.Cryptography;
using System.Net.Http;
using System.Reflection;

namespace Wow.Core.Hunting;

internal sealed class ModelLibrary(string root, bool local)
{
#if DEBUG
    internal const bool Developer=true;
#else
    internal const bool Developer=false;
#endif
    internal static readonly ModelLibrary Default=new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"WOWwow",
        Developer ? "DailyModels" : "Models"),Developer);
    internal string Root => root;
    private string Pointer => Path.Combine(root,"active.txt");
    internal string Archive(long version)=>Path.Combine(root,version+".zip");
    internal static ModelBundle? Current {get; private set;}
    internal static long ActiveVersion => Current?.Version ?? 0;
    internal static void Activate(ModelBundle? next) => Current=next;
    internal static byte[] ReadFile(string path)
    {
        using var input=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete);
        if(input.Length>ModelBundle.Limit) throw new InvalidDataException("Model package too large");
        var bytes=new byte[input.Length];
        input.ReadExactly(bytes);
        return bytes;
    }
    internal static void Atomic(string path,byte[] bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            File.WriteAllBytes(temp,bytes);
            File.Move(temp,path,true);
        }
        finally {File.Delete(temp);}
    }
    private static readonly Lazy<ModelBundle?> Stable = new(()=>
    {
        using var stream=typeof(ModelLibrary).Assembly.GetManifestResourceStream("Wow.StableModels.zip");
        if (stream==null) return null;
        if (stream.Length>ModelBundle.Limit) throw new InvalidDataException();
        var bytes=new byte[stream.Length];
        stream.ReadExactly(bytes);
        var bundle=ModelBundle.Read(bytes,false);
        ShippedHash=ModelBundle.Digest(bytes);
        return bundle;
    });
    internal static long ShippedVersion => Stable.Value?.Version??0;
    internal static string? ShippedHash {get;private set;}
    internal (long Active,long Previous,long Highest) State()
    {
        if (!File.Exists(Pointer)) return (ShippedVersion,0,ShippedVersion);
        using var file=new FileStream(Pointer,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete);
        if(file.Length>128) throw new InvalidDataException();
        using var input=new StreamReader(file);
        var ids=input.ReadToEnd().Split(',').Select(long.Parse).ToArray();
        if(ids.Length!=3 || ids.Any(i=>i<0) || ids[2]<Math.Max(ids[0],ids[1])) throw new InvalidDataException();
        return ids[2]<ShippedVersion ? (ShippedVersion,0,ShippedVersion) : (ids[0],ids[1],ids[2]);
    }
    internal ModelBundle? Load(long id)
    {
        if(id==0) return null;
        if(id==ShippedVersion) return Stable.Value;
        var bundle=ModelBundle.Read(ReadFile(Archive(id)),local);
        if(bundle.Version!=id) throw new InvalidDataException("模型版本不匹配");
        return bundle;
    }
    internal ModelBundle? Startup(Action<Exception> error)
    {
        try
        {
            var state=State();
            try {return Load(state.Active);}
            catch(Exception e) {error(e);return Load(state.Previous);}
        }
        catch(Exception e){error(e);return null;}
    }
    private void Select(long id,long previous,long highest) =>
        Atomic(Pointer,System.Text.Encoding.ASCII.GetBytes($"{id},{previous},{highest}"));
    private FileStream Lock()
    {
        Directory.CreateDirectory(root);
        return new FileStream(Path.Combine(root,"update.lock"),FileMode.OpenOrCreate,FileAccess.Write,FileShare.None);
    }
    internal long Install(byte[] bytes,bool automatic=false,long? expectedActive=null)
    {
        var bundle=ModelBundle.Read(bytes,local);
        using var gate=Lock();
        var state=State();
        if(expectedActive!=null && state.Active!=expectedActive)
            throw new InvalidOperationException("训练期间版本已切换，已保留新选择，请重新训练");
        if(bundle.Version<=state.Highest)
        {
            if(automatic || bundle.Version==state.Active) return state.Active;
            throw new InvalidDataException("已有更新版本，请使用版本回滚");
        }
        Atomic(Archive(bundle.Version),bytes);
        Select(bundle.Version,state.Active,bundle.Version);
        return bundle.Version;
    }
    internal long Rollback()
    {
        using var gate=Lock();
        var state=State();
        if(state.Active==state.Previous) throw new InvalidOperationException("没有可回滚的版本");
        Load(state.Previous);
        Select(state.Previous,state.Active,state.Highest);
        return state.Previous;
    }
    internal async Task UpdateAsync(Uri endpoint,CancellationToken cancellation)
    {
        if(endpoint.Scheme!="https" || endpoint.UserInfo.Length>0) throw new InvalidDataException("需要 HTTPS 模型地址");
        using var client=new HttpClient(new HttpClientHandler{AllowAutoRedirect=false}) {
            MaxResponseContentBufferSize=ModelBundle.Limit,Timeout=TimeSpan.FromSeconds(45)};
        using var reply=await client.GetAsync(endpoint,cancellation).ConfigureAwait(false);
        reply.EnsureSuccessStatusCode();
        Install(await reply.Content.ReadAsByteArrayAsync(cancellation).ConfigureAwait(false),true);
    }
}
