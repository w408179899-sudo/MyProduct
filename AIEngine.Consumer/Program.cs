using AIEngine.Core;
using AIEngine.Host;
using System.Text.Json;

// A non-game host. The publisher and the only executor both stay in this application.
var port=new QueueHost();
using var ledger=new ControlStore(args.Single());
string launch=Guid.NewGuid().ToString("N");
var profile=ledger.ProfileForLaunch("queue","local",launch,17);
var scope=new Binding("queue","local",launch,"batch","dispatch","queue-v1",profile.Id.ToString("N"),"mechanical",1);
using var host=new Coordinator(ledger,port,scope,()=>10,TimeSpan.FromMilliseconds(50));
var result=await host.TickAsync(port);
if(result is not {Source:Choice.Mechanical,Selected:"first",Status:"Submitted"} ||
    !ledger.Record(result.Scope,result.ActionId,"processed-"+launch,"Confirmed","{}") ||
    ledger.Pending(scope.Project,scope.Instance).Count!=0 || port.Done!=1) return 1;
Console.WriteLine(JsonSerializer.Serialize(new {result.Selected,port.Done,level=host.State.Level.ToString()}));
return 0;

sealed class QueueHost:IPublishedHost,ITeacher
{
    public int Done {get;private set;}
    public Frame CapturePublished(Binding scope)=>new(FrameSource.Published,
        new Request("choose",scope,new("batch",10,1000,"local","{\"queueLength\":2}",true),
            [new("first","instant","{}",["queue"],false),new("last","instant","{}",["queue"],false)],100));
    public string Suggest(Request r)=>"first";
    public bool StillLegal(Request r,Candidate intent)=>Done==0 && r.State.Id=="batch" && intent.Id is "first" or "last";
    public bool TrySubmit(string actionId,Candidate intent){Done++;return true;}
}
