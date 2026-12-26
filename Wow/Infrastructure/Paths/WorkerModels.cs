using Wow.Core.Diagnostics;
using Wow.Core.Hunting;

namespace Wow.Infrastructure.Paths;

// A worker process owns a single active character. Stage on a background thread,
// then drain both writers before replacing the policy and recording a new run.
internal sealed class WorkerModels(string directory,IAppLogger log,ModelLibrary library) : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop=new();
    private Task? _watch;
    private sealed record Change(ModelBundle? Bundle);
    private Change? _pending;
    internal bool Pending=>Volatile.Read(ref _pending)!=null;
    internal CombatLearningStore Store {get;private set;}=new(directory,log);
    private void Error(Exception e)=>log.Error("model.update.rejected",e);
    internal void Start()
    {
        Activate(library.Startup(Error));
        _watch=Task.Run(async ()=>{
            using var timer=new PeriodicTimer(TimeSpan.FromSeconds(5));
            while(await timer.WaitForNextTickAsync(_stop.Token).ConfigureAwait(false))
            {
                try { Poll(); }
                catch(Exception e) { Error(e); }
            }
        });
    }
    internal void Poll()
    {
        var state=library.State();
        // Keep an advertised transition pending until the controller yields, even
        // if an operator rolls it back while the last fight is still finishing.
        if (state.Active==ModelLibrary.ActiveVersion && !Pending) return;
        if(Volatile.Read(ref _pending) is {} staged && (staged.Bundle?.Version??0)==state.Active) return;
        Volatile.Write(ref _pending,new(library.Load(state.Active)));
    }
    private void Activate(ModelBundle? next)
    {
        ModelLibrary.Activate(next);
        log.Info("model.bundle.active",new Dictionary<string,object?> {
            ["version"]=ModelLibrary.ActiveVersion,["channel"]=next?.Manifest.Channel??"embedded",
            ["slots"]=next==null ? "" : string.Join(",",next.Files.Keys),
            ["loss"]=HuntLossModel.Embedded?.Revision,["exit"]=HuntLossModel.ExitModel?.Revision});
    }
    internal async Task ApplyAsync()
    {
        if(Interlocked.Exchange(ref _pending,null) is not {} change ||
            (change.Bundle?.Version??0)==ModelLibrary.ActiveVersion) return;
        await Store.DisposeAsync().ConfigureAwait(false);
        Activate(change.Bundle);
        Store=new(directory,log);
    }
    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        if(_watch!=null) try {await _watch.ConfigureAwait(false);} catch(OperationCanceledException){}
        _stop.Dispose();
        await Store.DisposeAsync().ConfigureAwait(false);
    }
}
