using System.Text.Json;
using Wow.Core.Hunting;
using Wow.Training;

namespace Wow.Tests;

internal static partial class HuntTrainingTests
{
    private static async Task VerifyPlaces(string root,string file,Action<HuntTrainingFrame[]> write,
        Func<bool,HuntTrainingFrame> start,Func<HuntTrainingFrame,HuntTrainingFrame> fight,
        Func<HuntTrainingFrame,bool,HuntTrainingFrame> end)
    {
        var db=Path.Combine(root,"places.db");
        var clear=new PlaceOption(20.5f,-4,0,0,0,0,null);
        var dangerous=new PlaceOption(20,4,0,0,0,1,5000);
        HuntTrainingFrame[] Visit(string reason)
        {
            bool risky=reason!="clean";
            var f=start(risky);
            var history=new PlaceDecision(risky?[dangerous,clear]:[clear,dangerous],null,0,false);
            var a=f with {Publication=2,SurveyVersion=1,Blocks=0,Choice=f.Choice! with {Places=history}};
            var b=fight(a) with {Publication=4,SurveyVersion=3};
            var c=end(a,risky) with {Publication=6,SurveyVersion=5};
            c=reason switch
            {
                "death"=>c with {Life="Dead"},
                "blocked"=>c with {Blocks=1},
                "gap"=>c with {Seq=5},
                "partial"=>c with {SurveyComplete=false},
                "stale"=>c with {SurveyVersion=3},
                _=>c
            };
            return [a,b,c];
        }
        await VerifyPlaceResume(root,Visit);
        var memory=new HuntPlaceMemory();
        var generation=Guid.NewGuid();
        uint map=0;
        int time=0;
        foreach (var kind in new[]{"death","blocked","added","partial","gap","stale","clean"})
        {
            foreach (var f in Visit(kind))
            {
                map=f.Map;
                memory.Observe(generation,f with {At=f.At+time,Choice=f.Choice is { } p?p with {Started=p.Started+time}:null});
            }
            time+=3000;
        }
        long now=10000+time;
        Check(memory.Describe(generation,map,now,20,4,0) is {Deaths:1,Blocks:1,Adds:1} &&
            memory.Describe(generation,map,now,20,4,5).Count==0 &&
            memory.Describe(generation,map,now,20.5f,-4,0).Count==0,"local reasons and floor");
        Check(memory.Describe(generation,map,now+900000,20,4,0).Count==0,"expire history");
        foreach (var owner in new[]{"A","B"})
        {
            write(Enumerable.Range(0,40).SelectMany(i=>Visit(i<20?"added":"clean"))
                .Concat(Visit("partial")).Concat(Visit("gap")).Concat(Visit("stale")).ToArray());
            HuntDataset.Import(db,owner,file);
        }
        Check(HuntDataset.Places(db).Where(x=>x.Result=="unknown").Sum(x=>x.Count)==6,"uncertain history");
        var training=HuntDataset.Train(db,"B",PlaceDecision.Family,requireVariation:true);
        var model=HuntLossModel.Load(new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(training)),PlaceDecision.Family)!;
        Check(model is {Train:40,Validation:40,Buckets.Count:2},"selected history training");
        var visit=Visit("clean");
        var pick=Visit("added")[0].Choice!;
        var policy=new HuntPolicy("Free",null,null,null,null,false,false,false,false,false,false,visit[0].ShadowModel)
            {PlaceModel=model!.Revision,ApplyPlace=true};
        PlaceDecision Score(TargetChoice choice,PlaceOption first,bool apply=true)=>
            PlaceDecision.Score(choice,[first,clear],4,model,apply);
        var decision=Score(pick,dangerous);
        Check(decision is {Suggested:1,Applied:true} && !Score(pick,dangerous,false).Applied &&
            !Score(pick,dangerous with {AgeMs=300000}).Applied &&
            !Score(pick with {Model="0123456789ABCDEF"},dangerous).Applied,"conservative place switch");
        for(int i=0;i<visit.Length;i++) visit[i]=visit[i] with {Policy=policy,Mode="Adaptive",
            Choice=i==0?pick with {Selected=1,Places=decision}:null};
        write(visit);
        HuntDataset.Import(db+".feedback","new",file);
        Check(HuntDataset.Places(db+".feedback").Single() is {Result:"clean",Changed:true} &&
            HuntDataset.Performance(db+".feedback").Single() is {PlaceSwitches:1,PlaceDecisions:1} &&
            HuntDataset.ReviewShadow(db+".feedback",model).Single(x=>x.Phase=="*") is {Labelled:1,Losses:0},
            "applied place review");
        try {(visit[0] with {Policy=policy with {ApplyPlace=false}}).Validate();throw new Exception("unsupported change");}
        catch (InvalidDataException){}
        await HuntTests.PlaceControllerAsync(model);
    }
}
