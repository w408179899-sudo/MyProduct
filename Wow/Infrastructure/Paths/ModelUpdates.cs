using System.Text;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;

namespace Wow.Infrastructure.Paths;

internal sealed class ModelUpdates(IAppLogger log) : IDisposable
{
    private readonly CancellationTokenSource _stop=new();
    private static readonly ModelLibrary Lib=ModelLibrary.Default;
    private static string FeedFile=>Path.Combine(Lib.Root,"feed.txt");
    internal static string Feed=>File.Exists(FeedFile)?File.ReadAllText(FeedFile).Trim():"";
    internal static async Task Subscribe(string address,CancellationToken token)
    {
        if (address.Length==0) {File.Delete(FeedFile);return;}
        var url=new Uri(address,UriKind.Absolute);
        await Lib.UpdateAsync(url,token).ConfigureAwait(false);
        ModelLibrary.Atomic(FeedFile,Encoding.UTF8.GetBytes(url.AbsoluteUri));
    }
    internal void Start()
    {
        ModelLibrary.Activate(Lib.Startup(e=>log.Error("model.startup.failed",e)));
        var token=_stop.Token;
        _=Task.Run(async ()=>{
            using var timer=new PeriodicTimer(TimeSpan.FromMinutes(10));
            do
            {
                try
                {
                    if(Feed.Length>0) await Lib.UpdateAsync(new Uri(Feed),token).ConfigureAwait(false);
                }
                catch(Exception e) when(!token.IsCancellationRequested){log.Error("model.download.failed",e);}
#if DEBUG
                try
                {
                    if(!token.IsCancellationRequested && ModelWorkshop.Available && ModelWorkshop.Automatic)
                        log.Info("model.training.result",new Dictionary<string,object?> {["result"]=ModelWorkshop.Train(true)});
                }
                catch(Exception e){log.Error("model.training.failed",e);}
#endif
                ModelLibrary.Activate(Lib.Startup(e=>log.Error("model.refresh.failed",e)));
            } while(await timer.WaitForNextTickAsync(token).ConfigureAwait(false));
        },token);
    }
    public void Dispose(){_stop.Cancel();_stop.Dispose();}
}
