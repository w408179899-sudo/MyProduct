using Wow.Core.Hunting;
using Wow.Application.Hunting;
using Wow.Core.Accounts;
using Wow.Training;

namespace Wow.Tests;

internal static partial class HuntTrainingTests
{
    private static async Task VerifyPatrols(string root,HuntTrainingFrame seed,string file,Action<HuntTrainingFrame[]> write,HuntWorld world)
    {
        var inbound=new HuntUnit(77,101,14,0,true,false,30,0,0){VelocityX=-2,VelocityY=0};
        var outbound=inbound with {VelocityX=2};
        var player=inbound with {Threat=true,ThreatSide="player",X=15};
        HuntTrainingFrame Frame(int i,params HuntUnit[] units)=>seed with
        {
            X=0,Y=0,Z=0,Level=14,Phase="Fight",Combat=true,Moving=i==0,Life="Alive",Engaged=1,Nominated=1,Intended=1,
            Seq=i+1,Publication=2*i+2,SurveyVersion=2*i+1,SurveyAgeMs=0,At=10000+1000*i,SurveyComplete=true,
            Rules=new(40,3,10,20,20),Units=units,Visible=units.Length,Threats=units.Count(x=>x.Threat)
        };
        var samples=new List<HuntTrainingFrame>();
        void Session(params HuntTrainingFrame[] frames)
        {
            var id=Guid.NewGuid();
            samples.AddRange(frames.Select(f=>f with {Run=id}));
        }
        Session(Frame(0,inbound),Frame(1,inbound),Frame(2,player),Frame(3,outbound),
            Frame(4,inbound),Frame(5,player with {ThreatSide="pet"}) with {Pet=true});
        Session(Frame(0,outbound,inbound with {Token=78,VelocityX=0,VelocityY=3},
            inbound with {Token=79,Z=40},inbound with {Token=80,Tapped=true},
            inbound with {Token=81,VelocityX=null,VelocityY=null},inbound with {Token=82,VelocityX=-1}));
        Session(Enumerable.Range(0,11).Select(i=>Frame(i,i==0?inbound:outbound)).ToArray());
        Session(Frame(0,inbound),Frame(1,inbound) with {SurveyComplete=false});
        Session(Frame(0,inbound),Frame(1,inbound with {Token=78}),Frame(2,player with {Token=78}));
        Session(Frame(0,inbound),Frame(1,inbound) with {Intended=77,Nominated=77});
        Session(Frame(0,inbound),Frame(1,player) with {Nominated=77});
        Session(Frame(0,inbound),Frame(2,player));
        Session(Frame(0,inbound),Frame(1,inbound) with {SurveyVersion=1,SurveyAgeMs=1000},Frame(2,player));
        Session(Frame(0,inbound),Frame(1,inbound) with {Visible=25});
        Session(Frame(0,inbound with {Rank=1,X=46}),Frame(1,player with {Rank=1}));
        Session(Frame(0,inbound),Frame(1,inbound) with {At=14000},Frame(2,inbound) with {At=18000},
            Frame(3,player) with {At=21000});
        Session(Frame(0,inbound),Frame(1) with {Life="Dead",Health=0});
        Session(Frame(0,inbound));
        write(samples.ToArray());
        if (Environment.GetEnvironmentVariable("WOWWOW_TEST_AREA_BATCH") is {Length:>0} batch)
            File.Copy(file,Path.Combine(batch,"patrols.jsonl.gz"));
        var db=Path.Combine(root,"patrols.db");
        HuntDataset.Import(db,"patrol",file);
        var counts=new HuntDataset.PatrolCoverage();
        var passes=HuntDataset.Patrols(db,counts).ToArray();
        Check(counts is {Passes:15,Returns:1,Joined:5,Quiet:1,Unknown:9,RepeatedSurvey:1} &&
            passes.Single(x=>x.Pass==2) is {Result:"pet",Joined:true} &&
            passes.Single(x=>x.Elite) is {Radius:40,EntrySeconds:3,Joined:true} &&
            passes.Single(x=>x.Result=="quiet") is {ObservedMs:10000,MovingMs:1000,Joined:false} &&
            passes.Count(x=>x.Result=="partial")==2 && passes.All(x=>x.EntrySeconds<=5) &&
            new[]{"death","lost","deadline","directed","ambiguous","gap","incomplete"}.All(s=>passes.Count(x=>x.Result==s)==1),
            "incoming patrols, repeated pass, different tokens, partial observations and actual contact "+
            System.Text.Json.JsonSerializer.Serialize(counts));

        HuntTrainingFrame[] Encounter(bool close,bool unknown=false)
        {
            var id=Guid.NewGuid();
            var unit=close?inbound with {X=23}:inbound;
            return Enumerable.Range(0,unknown?1:close?2:4).Select(i=>Frame(i,i==0?unit:close?player:outbound)
                with {At=10000+4000*i,Run=id}).ToArray();
        }
        var combatPolicy=new HuntPolicy("Free",null,null,null,null,false,false,false,true,true,false,seed.ShadowModel);
        HuntTrainingFrame[] Fight(string mode)
        {
            var id=Guid.NewGuid();
            var exit=new ExitDecision(Guid.NewGuid(),true,1,1,[new(5,0,0,5,0,0,5)],"moving",null);
            var flight=new RetreatEvent(Guid.NewGuid(),"running",1,1,1,1,0,1000,80,75,false,1,2,0)
                {FirstPlan=new(3,4,16,4,2,1,0,1,1,true)};
            var rows=Enumerable.Range(0,4).Select(i=>Frame(i,i==0?inbound:player) with
            {
                Run=id,Policy=combatPolicy,Moving=false,Health=100-i*5,
                ConfirmedKills=i==3?1:0,LastKill=i==3?1:0
            }).ToArray();
            if(mode=="move")
                rows[1]=rows[1] with {PatrolDecision=new PatrolDecision(2,3,11000,seed.Map,1,95,1,true,true,"route",4,2,1)
                    {PreviewMs=9,EscapePreview=new(2,3,16,5,3,1,0,1,1,true)}};
            if(mode=="move" || mode=="mixed")
            {
                rows[1]=rows[1] with {Exit=exit,Moving=true};
                rows[2]=rows[2] with {Exit=exit with {Result="Arrived"},X=5};
            }
            if(mode=="escape" || mode=="mixed")
            {
                rows[2]=rows[2] with {Retreat=flight,Escaping=true};
                rows[3]=rows[3] with {Retreat=flight with {Result="safe",Legs=3,Pursuers=0,DurationMs=2000},
                    Combat=false,Engaged=0,ConfirmedKills=0,LastKill=0};
            }
            if(mode=="death") rows[2]=rows[2] with {Life="Dead",Health=0};
            if(mode=="gap") return [rows[0],rows[2]];
            if(mode=="unknown") rows[1]=rows[1] with {Moving=true};
            if(mode=="multi") rows[0]=rows[0] with {Units=[inbound,inbound with {Token=78}],Visible=2};
            if(mode=="partial") rows[1]=rows[1] with {SurveyComplete=false};
            return rows;
        }
        write(new[]{"stay","move","escape","mixed","death","gap","unknown","multi","partial"}.SelectMany(Fight).ToArray());
        if(Environment.GetEnvironmentVariable("WOWWOW_TEST_AREA_BATCH") is {Length:>0} fights)
            File.Copy(file,Path.Combine(fights,"combat-patrol.jsonl.gz"));
        HuntDataset.Import(db+".fight","sample",file);
        Check(HuntDataset.PreviewCoverage(db+".fight").Single() is {Attempts:1,Completed:1,Clear:1,MeanMs:9},
            "retreat option before entering escape");
        var routes=HuntDataset.RetreatRoutes(db+".fight").ToArray();
        Check(routes.Length==2 && routes.All(x=>x.Availability=="clear" && x.Result=="safe"),
            "one first route per retreat, independent of the number of legs");
        var encounters=HuntDataset.PatrolCombat(db+".fight").ToArray();
        Check(encounters.Length==9 && encounters.Count(x=>x.Action=="stationary")==2 &&
            encounters.Single(x=>x.Action=="reposition") is {Decision.SafeRoutes:1,ExitAttempts:1,OriginalResumed:true,OriginalKillMs:3000,ExtraThreats:1} &&
            encounters.Single(x=>x.Action=="escape") is {End:"safe",Legs:3,SafeMs:3000,FirstPlan.ClearSeparation:1} &&
            encounters.Single(x=>x.Action=="reposition-escape").End=="safe" &&
            encounters.Single(x=>x.End=="death").Adverse==true && encounters.Single(x=>x.End=="gap").Adverse==null &&
            encounters.Single(x=>x.Approaching==2).Action=="stationary" &&
            encounters.Count(x=>x.Action=="unknown" && x.End=="kill")==2,"combat patrol episode boundaries");
        HuntTrainingFrame[] ComparePreview(string mode)
        {
            var history=Fight("escape");
            var preview=Fight("move")[1].PatrolDecision!;
            history[1]=history[1] with {PatrolDecision=preview,X=2};
            var actual=history[2].Retreat!.FirstPlan! with {World=4,Survey=5};
            if (mode=="lost") actual=actual with {Pursuers=2,Located=2,Viable=0,ZeroRisk=0,ClearSeparation=0,MinimumRisk=null};
            if (mode=="partial") actual=actual with {Complete=false};
            if (mode=="order") actual=actual with {World=2,Survey=3};
            history[2]=history[2] with {Retreat=history[2].Retreat! with {FirstPlan=actual},Publication=6};
            history[3]=history[3] with {Retreat=history[3].Retreat! with {FirstPlan=actual}};
            if (mode=="gap") return [history[0],history[1],history[3]];
            if (mode=="superseded") history[2]=history[2] with {Retreat=null,PatrolDecision=preview with
                {World=4,Survey=5,At=12000,PreviewMs=null,EscapePreview=null}};
            return history;
        }
        write(new[]{"same","lost","partial","order","gap","superseded"}.SelectMany(ComparePreview).ToArray());
        if(Environment.GetEnvironmentVariable("WOWWOW_TEST_AREA_BATCH") is {Length:>0} comparisonFolder)
            File.Copy(file,Path.Combine(comparisonFolder,"preview-compare.jsonl.gz"));
        HuntDataset.Import(db+".compare","sample",file);
        var comparisons=HuntDataset.PreviewComparisons(db+".compare").ToArray();
        Check(comparisons.Length==6 && comparisons.Single(x=>x.Agreed==true) is {Displacement:2,DelayMs:0} &&
            comparisons.Single(x=>x.LostClearRoute==true).PursuerChange==1 &&
            new[]{"partial","order","gap","superseded"}.All(s=>comparisons.Single(x=>x.Result==s).Agreed==null),
            "compare only ordered, complete retreats without a later decision");
        Check(HuntDataset.PreviewEffectsByField(db+".compare").Single() is
            {Previews:6,Paired:2,Agreed:1,ClearPredicted:2,LostClear:1,AddedPursuers:1,KnownDisplacement:2,
                MovedOverOneYard:2,AgreementRate:.5,ClearLossRate:.5},"report paired and missing data separately");
        var routeDb=db+".route-loss";
        foreach(var alias in new[]{"learn","screen","reserved"})
        {
            var origin=new HuntOrigin(Guid.NewGuid(),Guid.NewGuid(),"1.0.84.1226");
            var routeData=Enumerable.Range(0,24).SelectMany(_=>ComparePreview("same").Concat(ComparePreview("lost")
                .Select(f=>f.PatrolDecision==null?f:f with {PatrolDecision=f.PatrolDecision with {Approaching=2}})))
                .Concat(ComparePreview("gap")).Select(f=>f with {Origin=origin}).ToArray();
            write(routeData);
            if(Environment.GetEnvironmentVariable("WOWWOW_TEST_AREA_BATCH") is {Length:>0} export)
                File.Copy(file,Path.Combine(export,"route-"+alias+".jsonl.gz"));
            HuntDataset.Import(routeDb,alias,file);
        }
        var routeFolder=Path.Combine(root,"route-series","round");
        var routeRun=HuntDataset.TrainSeries(routeDb,"screen","reserved",routeFolder);
        var family=PatrolDecision.RouteLossFamily;
        Check(routeRun.Results.Single(x=>x.Model==family) is {Train:48,Validation:48,Unknown:2,Status:"candidate"},
            "only complete route comparisons have labels");
        var routeTrial=HuntDataset.Stage(routeFolder,family,routeFolder+"-trial");
        var routeModel=HuntDataset.VerifyModel(routeDb,"screen",Path.Combine(routeFolder,family+".json"),"reserved");
        var settings=combatPolicy with {RouteLossModel=routeModel.Revision};
        var decision=ComparePreview("same")[1].PatrolDecision!;
        var routeCapture=new List<HuntTrainingFrame>();
        var previewClock=new Clock();
        var context=new HuntTrainingContext(HuntState.Fight,false,null,Owner:world.Session,
            Patrol:new(Guid.NewGuid(),world.Target.Id,decision with {At=previewClock.GetUtcNow().ToUnixTimeMilliseconds()}));
        var routeRecorder=new HuntTrainingRecorder(world.Session.Player,4,"Shadow",routeCapture.Add,()=>context,
            previewClock,MonsterAvoidanceSettings.Default,settings,routeLossModel:routeModel);
        routeRecorder.Observe(world,context.Patrol!.Generation,4,false);
        var forecast=HuntTrainingFrame.Unpack(routeCapture.Single().Pack()).PatrolDecision!.RouteLoss!;
        Check(routeTrial.FinalTest==48 && forecast is {Support:24,Risk:<.3} &&
            (decision with {Approaching=2}).ScoreRoute(4,routeModel).Risk>.7 &&
            (decision with {Health=40}).ScoreRoute(4,routeModel).Risk==null,"preview score and unknown support");
        var feedbackRoute=ComparePreview("same").Select(f=>f with {Mode="Shadow",Policy=settings,
            PatrolDecision=f.PatrolDecision==null?null:f.PatrolDecision with {RouteLoss=forecast}}).ToArray();
        write(feedbackRoute);
        HuntDataset.Import(routeDb+".review","new",file);
        Check(HuntDataset.ReviewShadow(routeDb+".review",routeModel).Single(x=>x.Phase=="*") is {Labelled:1,Losses:0},
            "reproduce preview forecasts");
        feedbackRoute[1]=feedbackRoute[1] with {PatrolDecision=feedbackRoute[1].PatrolDecision! with {RouteLoss=new(24,.9)}};
        write(feedbackRoute);
        HuntDataset.Import(routeDb+".wrong","new",file);
        try {HuntDataset.ReviewShadow(routeDb+".wrong",routeModel);throw new Exception("altered route forecast");}
        catch(InvalidDataException) {}
        var adviceDb=routeDb+".advice";
        var trainingOrigin=new HuntOrigin(Guid.NewGuid(),Guid.NewGuid(),"1.0.85.1226");
        foreach(var alias in new[]{"training","validation","reserved"})
        {
            var origin=alias=="training"?trainingOrigin:new HuntOrigin(Guid.NewGuid(),Guid.NewGuid(),trainingOrigin.Client);
            write(Enumerable.Range(0,40).SelectMany(_=>ComparePreview("same").Concat(ComparePreview("lost")
                .Select(f=>f.PatrolDecision==null?f:f with {PatrolDecision=f.PatrolDecision with {Approaching=2,SafeRoutes=0,
                    EscapePreview=f.PatrolDecision.EscapePreview! with {Viable=16,ZeroRisk=7,ClearSeparation=7}}})))
                .Select(f=>f with {Origin=origin}).ToArray());
            HuntDataset.Import(adviceDb,alias,file);
            if(Environment.GetEnvironmentVariable("WOWWOW_TEST_AREA_BATCH") is {Length:>0} sourceExport)
                File.Copy(file,Path.Combine(sourceExport,"advice-"+alias+".jsonl.gz"));
        }
        var round=adviceDb+".round";
        HuntDataset.TrainAll(adviceDb,"validation","reserved",round);
        var staged=HuntDataset.Stage(round,family,round+".trial");
        var modelFile=Path.Combine(round+".trial",family+".json");
        var adviceModel=HuntLossModel.Load(new MemoryStream(File.ReadAllBytes(modelFile)),family)!;
        await HuntTests.RouteTrialAsync(adviceModel);
        var advicePolicy=settings with {RouteLossModel=adviceModel.Revision};
        HuntTrainingFrame[] Warning(string mode)
        {
            var frames=ComparePreview(mode);
            var updated=frames[1].PatrolDecision! with {Approaching=2,Health=62,SafeRoutes=0,
                EscapePreview=frames[1].PatrolDecision!.EscapePreview! with {Viable=16,ZeroRisk=7,ClearSeparation=7}};
            frames[1]=frames[1] with {PatrolDecision=updated with {RouteLoss=updated.ScoreRoute(4,adviceModel)}};
            if (mode=="same")
                frames[2]=frames[2] with {Retreat=null,Escaping=false,ConfirmedKills=1,LastKill=1};
            return frames.Select(f=>f with {Mode="Shadow",Policy=advicePolicy}).ToArray();
        }
        write(new[]{"same","lost","gap","superseded"}.SelectMany(Warning).ToArray());
        if (Environment.GetEnvironmentVariable("WOWWOW_TEST_AREA_BATCH") is {Length:>0} advisory)
        {
            File.Copy(file,Path.Combine(advisory,"advice.jsonl.gz"));
            File.Copy(modelFile,Path.Combine(advisory,"advice-model.json"));
        }
        HuntDataset.Import(adviceDb+".review","customer",file);
        var warnings=HuntDataset.EscapeWarnings(adviceDb+".review",adviceModel).ToArray();
        Check(warnings.Length==4 && warnings.All(x=>x.Advice=="reviewEscape") &&
            warnings.Single(x=>x.End=="kill") is {OriginalKillMs:1000,LostClearRoute:null} &&
            warnings.Single(x=>x.End=="safe") is {FirstRetreatMs:1000,LostClearRoute:true} &&
            warnings.Single(x=>x.End=="gap").DroppedBelow45==null &&
            warnings.Single(x=>x.End=="superseded").LostClearRoute==null,
            "warning replay follows actual outcome without assigning a counterfactual result");
        var trialOrigin=new HuntOrigin(Guid.NewGuid(),Guid.NewGuid(),"1.0.85.1226");
        HuntTrainingFrame[] Assignment(bool applied)
        {
            var rows=Warning(applied?"lost":"same");
            var id=Guid.NewGuid();
            while(CycleDecision.Switch(id)!=applied) id=Guid.NewGuid();
            var choice=rows[1].PatrolDecision! with {Decision="continue",Covered=false,Planned=null,Viable=null,SafeRoutes=null,
                Trial=new(id,applied,75)};
            rows[1]=rows[1] with {PatrolDecision=choice};
            if(applied) for(int i=2;i<4;i++) rows[i]=rows[i] with {Retreat=rows[i].Retreat! with {RouteTrialId=id}};
            return rows.Select(f=>f with {Origin=trialOrigin,Mode="Adaptive",Policy=advicePolicy with {RouteTrial=true}}).ToArray();
        }
        write(Assignment(false).Concat(Assignment(true)).ToArray());
        if(Environment.GetEnvironmentVariable("WOWWOW_TEST_AREA_BATCH") is {Length:>0} trialExport)
            File.Copy(file,Path.Combine(trialExport,"escape-trial.jsonl.gz"));
        HuntDataset.Import(adviceDb+".trial","sample",file);
        Check(HuntDataset.EscapeTrials(adviceDb+".trial",adviceModel).Single() is
            {Control:{Assigned:1,Kills:1,Started:0},Early:{Assigned:1,Started:1,Safe:1},Incomplete:false},
            "compare assigned controls and early escapes");
        try {HuntDataset.ReviewShadow(adviceDb+".trial",adviceModel);throw new Exception("trial leakage");}
        catch(InvalidDataException ex) when(ex.Message.Contains("No predictions")) {}
        HuntTrainingFrame[] FollowTrial(bool applied,bool cutoff=false)
        {
            var frames=Assignment(applied).ToList();
            if (!applied) frames.RemoveAt(3);
            var last=frames[^1];
            for(int i=frames.Count;i<=31;i++)
            {
                var kills=(applied?0:1)+(i>=7?1:0);
                frames.Add(last with {Seq=i+1,Publication=2*i+2,At=10000+i*1000+(cutoff && i==31?1000:0),
                    Retreat=null,Escaping=false,Combat=i>=5,Engaged=i>=5?88:0,
                    LastKill=i>=7?88:last.LastKill,ConfirmedKills=kills,SurveyVersion=2*i+1,
                    Health=90,Life=cutoff && i==31?"Dead":"Alive"});
            }
            return frames.ToArray();
        }
        write(FollowTrial(false).Concat(FollowTrial(true)).ToArray());
        if(Environment.GetEnvironmentVariable("WOWWOW_TEST_AREA_BATCH") is {Length:>0} followExport)
            File.Copy(file,Path.Combine(followExport,"escape-follow.jsonl.gz"));
        HuntDataset.Import(adviceDb+".follow","sample",file);
        Check(HuntDataset.EscapeTrials(adviceDb+".follow",adviceModel).Single() is
            {Control:{Complete30s:1,Kills30s:2},Early:{Complete30s:1,Kills30s:1,Resumed:1,MeanResumeMs:2000},
                Kills30sChange:-1},"follow beyond the first retreat or kill");
        HuntTrainingFrame[] PressureTrial(bool applied,int start,bool launched=true)
        {
            var frames=FollowTrial(applied);
            var frame=frames[start];
            frames[start]=frame with {Pressure=new(1,0,0,0,0,1000,5,null),Units=[player],Visible=1,Threats=1};
            if (!launched)
                for (int i=2;i<=3;i++) frames[i]=frames[i] with {Retreat=null,Escaping=false};
            return frames;
        }
        write([..PressureTrial(false,1),..PressureTrial(true,0),..PressureTrial(true,1),
            ..PressureTrial(true,1,false),..PressureTrial(true,0).Skip(2)]);
        if(Environment.GetEnvironmentVariable("WOWWOW_TEST_AREA_BATCH") is {Length:>0} pressureExport)
            File.Copy(file,Path.Combine(pressureExport,"trial-pressure.jsonl.gz"));
        var pressureDb=adviceDb+".trial-pressure";
        HuntDataset.Import(pressureDb,"sample",file);
        Check(HuntDataset.PressureSummary(pressureDb).Single().Contains(
            "windows=4 labelled=1 highLoss=0 unknown=3 rates=4 supported=0 routeTrialUnknown=3"),
            "censor pressure windows at assignment, keep control, including assignments that did not start");
        Check(HuntDataset.RetreatRoutes(pressureDb).Count(x=>x.RouteTrialId!=null)==3,
            "keep trial retreats available for review");
        var trialData=adviceDb+".trial-fit";
        foreach (var source in new[]{"learn","check"})
        {
            var origin=new HuntOrigin(Guid.NewGuid(),Guid.NewGuid(),trialOrigin.Client);
            var ordinary=Enumerable.Range(0,24).SelectMany(i=>Fight("escape").Select(f=>f.Retreat==null?f:
                f with {Retreat=f.Retreat with {StartHealth=60,MinimumHealth=50}}));
            var extra=Enumerable.Range(0,24).SelectMany(i=>Assignment(true).Select(f=>f.Retreat==null?f:
                f with {Retreat=f.Retreat with {StartHealth=60,MinimumHealth=40,DurationMs=f.Retreat.Result=="safe"?10000:1000}}));
            var failures=Enumerable.Range(0,24).SelectMany(i=>Fight("escape").Select(f=>f.Retreat==null?f:
                f with {Retreat=f.Retreat with {StartHealth=20,MinimumHealth=10,Result=f.Retreat.Result=="safe"?"stuck":"running"}}));
            write(ordinary.Concat(extra).Concat(failures).Select(f=>f with {Origin=origin}).ToArray());
            if(Environment.GetEnvironmentVariable("WOWWOW_TEST_AREA_BATCH") is {Length:>0} trialDataExport)
                File.Copy(file,Path.Combine(trialDataExport,"trial-fit-"+source+".jsonl.gz"));
            HuntDataset.Import(trialData,source,file);
        }
        var clean=HuntDataset.Train(trialData,"check",HuntLossModel.Retreats);
        var previousFit=HuntDataset.Train(trialData,"check",HuntLossModel.Retreats,legacyTrials:true);
        Check(clean is {Train:48,Validation:48} && clean.SafeTime(4,60,1)==new SafePace(24,2) &&
            previousFit is {Train:72,Validation:72} && previousFit.SafeTime(4,60,1)==new SafePace(48,6),
            "exclude experimental retreat costs and times from training and validation");
        var oldFile=trialData+".json";
        File.WriteAllBytes(oldFile,System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(previousFit));
        if(Environment.GetEnvironmentVariable("WOWWOW_TEST_AREA_BATCH") is {Length:>0} legacyExport)
            File.Copy(oldFile,Path.Combine(legacyExport,"trial-old.json"));
        Check(HuntDataset.VerifyModel(trialData,"check",oldFile,null).SafeTime(4,60,1)==new SafePace(48,6),
            "verify an earlier candidate byte for byte");
        HuntTrainingFrame[] ChoiceTrial(bool applied)
        {
            var frames=FollowTrial(applied);
            var pick=new TargetChoice([new(0,false,false,0,0,0,5,0,true)],0,0,null,100,100,0,10000,1)
                {Approach=new([1],30)};
            frames[0]=frames[0] with {Choice=pick,Engaged=0,Combat=false,Units=[inbound with {Token=1}]};
            frames[7]=frames[7] with {Choice=pick with {Started=17000,Kills=frames[7].ConfirmedKills,Approach=null}};
            return frames;
        }
        var choiceDb=adviceDb+".choice";
        write([..ChoiceTrial(false),..ChoiceTrial(true)]);
        if(Environment.GetEnvironmentVariable("WOWWOW_TEST_AREA_BATCH") is {Length:>0} choiceExport)
            File.Copy(file,Path.Combine(choiceExport,"choice-trial.jsonl.gz"));
        HuntDataset.Import(choiceDb,"sample",file);
        Check(HuntDataset.TargetSummary(choiceDb).Single().Contains("choices=4 labelled=1 highLoss=0 unknown=3") &&
            HuntDataset.CycleReport(choiceDb).Single() is {Starts:4,Unknown:3,RouteTrialUnknown:1,Productive:1} &&
            HuntDataset.Approaches(choiceDb).Single() is {Choices:2,Labelled:1,SelectedKills:1} &&
            HuntDataset.AddSummary(choiceDb).Single(x=>x.Reason=="routeTrial") is {Count:1,Added:null},
            "only control choices can be scored across an early escape assignment");
        var packTrial=Assignment(true);
        var enemy=player with {Token=1,Health=100,Maximum=100};
        packTrial[0]=packTrial[0] with {Battle=Guid.NewGuid(),Target=1,TargetHealth=100,TargetMaximum=100,
            Units=[enemy,enemy with {Token=2}],Visible=2,Threats=2};
        packTrial[1]=packTrial[1] with {Health=60};
        write(packTrial);
        HuntDataset.Import(choiceDb+".pack","sample",file);
        Check(HuntDataset.Packs(choiceDb+".pack").Single().Group.Reason=="routeTrial",
            "do not attribute losses at assignment to a pack attack");
        var proof=Path.Combine(round+".trial","trial.json");
        var releaseFolder=Directory.CreateDirectory(round+".release").FullName;
        var archive=Path.Combine(releaseFolder,"test.zip");
        var receipt=Path.Combine(releaseFolder,"hunt-release.json");
        string DigestFile(string path)=>Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)));
        File.WriteAllText(archive,"fixture");
        var release=new HuntDataset.ReleaseReceipt(1,trialOrigin.Client,"test.zip",DigestFile(archive),
            DateTimeOffset.FromUnixTimeMilliseconds(10000),
            [new("RouteLoss",family,staged.Version,DigestFile(proof),File.ReadAllText(proof))]);
        File.WriteAllText(receipt,System.Text.Json.JsonSerializer.Serialize(release));
        var evidenceDb=adviceDb+".evidence";
        foreach(var source in new[]{"fresh","second","renamed","old","prior","different"})
        {
            var origin=new HuntOrigin(source=="renamed"?trainingOrigin.Installation:Guid.NewGuid(),Guid.NewGuid(),
                source=="old"?"1.0.84.1226":trialOrigin.Client);
            var offset=source=="prior"?2000:0;
            write(FollowTrial(false).Concat(FollowTrial(true)).Select(f=>f with
            {
                Origin=origin,At=f.At-offset,
                PatrolDecision=f.PatrolDecision==null?null:f.PatrolDecision with {At=f.PatrolDecision.At-offset},
                Policy=source=="different"?f.Policy! with {RouteLossModel="ABCDEF0123456789"}:f.Policy
            }).ToArray());
            HuntDataset.Import(evidenceDb,source,file);
        }
        var evidence=HuntDataset.EscapeEvidence(receipt,round,evidenceDb);
        Check(evidence is {IndependentCustomers:2,Reused:2,OtherClient:2,BeforeRelease:2,OtherRevision:2,
            CompleteHistory:true,NeedsReview:true,Groups.Length:3} &&
            evidence.Groups.Single(g=>g.Pair.Field.Source=="renamed").Independent==false &&
            evidence.Groups.All(g=>g.Pair.Kills30sChange==-1),"release review isolates new customers and flags lost kills");
        File.AppendAllText(archive,"edited");
        try {HuntDataset.EscapeEvidence(receipt,round,evidenceDb);throw new Exception("altered escape archive");}
        catch(InvalidDataException ex) when(ex.Message=="Release archive changed") {}
        write(FollowTrial(true,true));
        HuntDataset.Import(adviceDb+".deadline","sample",file);
        Check(HuntDataset.EscapeFollows(adviceDb+".deadline").Single() is {End:"deadline",Kills:null},
            "do not assign late death to the previous window");
        var costOrigin=new HuntOrigin(Guid.NewGuid(),Guid.NewGuid(),"1.0.74.1226");
        HuntTrainingFrame[] Clearance(string kind)
        {
            var id=Guid.NewGuid();
            var auditPolicy=new HuntPolicy("Free",null,null,null,null,false,false,false,false,false,false,null);
            HuntTrainingFrame Row(int i,params HuntUnit[] units)=>Frame(i,units) with
            {
                Run=id,Origin=costOrigin,Policy=auditPolicy,Combat=false,Engaged=0,Intended=0,Nominated=0,Moving=false,Phase="Explore"
            };
            var other=inbound with {Token=88,Entry=102,VelocityX=null,VelocityY=null};
            var option=new TargetOption(0,false,true,0,0,0,30,15,true);
            var filtered=kind=="filtered";
            var alternative=kind=="other" || filtered;
            int[] tokens=filtered?[88]:alternative?[88,77]:kind=="only"?[77]:[77,88];
            var trace=new ApproachTrace(tokens,20){Filtered=filtered?[new(77,"group",30)]:null};
            var choice=new TargetChoice(tokens.Select(_=>option).ToArray(),0,0,null,100,100,0,
                kind=="late"?10000:11000,tokens[0]){Approach=trace};
            var first=Row(0,inbound,kind=="pair"?other with {VelocityX=-2,VelocityY=0}:other);
            var pick=Row(1,kind=="defense"?player:inbound,other) with
                {Choice=choice,Moving=true,Nominated=choice.Token,Intended=choice.Token};
            var hit=Row(2,player,other with {Threat=alternative}) with {Combat=true,Engaged=choice.Token,
                Health=80,Phase="Fight",SurveyComplete=kind!="partial"};
            var kill=Row(3) with {ConfirmedKills=1,LastKill=choice.Token,Phase="Loot",Health=80};
            var rest=Row(4) with {ConfirmedKills=1,LastKill=choice.Token,Phase="Resting",Health=90};
            var next=Row(5,other with {Threat=true}) with {ConfirmedKills=1,LastKill=choice.Token,
                Choice=new([option],0,0,null,100,100,1,15000,88)};
            if(kind=="gap") return [first,pick,kill,rest,next];
            if(kind=="death") return [first,pick,hit,Row(3) with {Health=0,Life="Dead"}];
            if(kind=="boundary") return [first,pick,hit,kill with {Choice=next.Choice! with {Started=13000}}];
            if(kind=="lateKill") return [first,pick,hit,kill,rest,next with
                {ConfirmedKills=2,LastKill=88,Choice=next.Choice! with {Kills=2}}];
            return [first,pick,hit,kill,rest,next];
        }
        var kinds=new[]{"normal","other","only","filtered","partial","gap","late","defense","death","pair","boundary","lateKill"};
        write(kinds.SelectMany(Clearance).ToArray());
        if (Environment.GetEnvironmentVariable("WOWWOW_TEST_AREA_BATCH") is {Length:>0} costFolder)
            File.Copy(file,Path.Combine(costFolder,"clearance.jsonl.gz"));
        HuntDataset.Import(db+".costs","sample",file);
        var costs=HuntDataset.PatrolCosts(db+".costs").ToArray();
        Check(costs.Length==12 && costs.Count(x=>x.PatrolsInChoice==2)==2 &&
            costs.Single(x=>x.Action=="only") is {CycleMs:4000,KillMs:2000,FirstThreatMs:1000,RemainingCycleMs:2000,
                OtherThreatSeen:false,SoloKillObserved:true,MovingMs:1000,SelectedExtraYards:5,RecoveryMs:1000,
                CombatMs:1000,LootMs:1000,NetDropsPercent:20} &&
            costs.Single(x=>x.Action=="other" && x.PatrolsInChoice==1) is
                {FirstThreatMs:1000,KillMs:null,OtherThreatSeen:true,OtherKillsBefore:1} &&
            costs.Single(x=>x.Action=="filtered-group") is {Candidate:null,KillMs:null} &&
            costs.Single(x=>x.Action=="uncertain").FirstThreatMs==0 &&
            costs.Single(x=>x.End=="gap") is {CycleMs:null,KillMs:null,Kills:null} &&
            costs.Single(x=>x.End=="unfinished") is {DeathsSeen:1,CycleMs:null} &&
            costs.Single(x=>x.CycleMs==2000) is {KillMs:2000,RemainingCycleMs:0} &&
            costs.Single(x=>x.Kills==2).OtherKillsAfter==1 &&
            costs.Single(x=>!x.CompleteSurveys && x.KillMs!=null).SoloKillObserved==null,
            "patrol choice must follow a sighting, preserve filters, separate deaths/gaps and close at the next decision");
        var impact=HuntDataset.PatrolImpact(db+".costs");
        Check(impact is {Choices:11,Multiple:1,Uncertain:1,Only:1,MissingOrigin:0,MatchedScenes:1,ComparableChoices:7} &&
            impact.Filtered["filtered-group"]==1 &&
            impact.Comparisons.Single() is {Selected:{Decisions:6,Complete:4,InterruptedDeaths:1,PatrolKills:4,
                SoloObserved:3,SoloUnknown:1,OtherKillsAfter:1},Other:{Decisions:1,ConcurrentThreat:1,PatrolKills:0},
                KillsPerHourChange:null},"count each choice once, exclude forced selections, suppress interrupted comparisons");
        HuntTrainingFrame[] Follow(string kind)
        {
            var rows=Clearance(kind=="skipped"?"other":"normal").ToList();
            var last=rows[^1];
            if(kind=="overlap")
            {
                rows[4]=rows[4] with {Units=[inbound with {Token=89}],Visible=1};
                rows[5]=last=last with {Units=[inbound with {Token=89}],Threats=0,Intended=88,Nominated=88,
                    Choice=last.Choice! with {Options=[last.Choice.Options[0],last.Choice.Options[0]],Approach=new([88,89],20)}};
            }
            for(int i=6;i<=31;i++)
            {
                bool hit=i==7;
                bool second=kind=="cutoff"?i==31:i>=9 && kind!="skipped";
                var u=player with {Token=kind=="skipped"?77:99};
                rows.Add(last with {Seq=i+1,At=10000+1000*i+(kind=="cutoff" && i==31?1000:0),
                    Publication=2*i+2,SurveyVersion=2*i+1,Choice=null,Combat=hit,Units=hit?[u]:[],
                    Visible=hit?1:0,Threats=hit?1:0,ConfirmedKills=second?2:1,LastKill=second?99:last.LastKill});
            }
            return rows.ToArray();
        }
        var follow=Follow("cleared").Concat(Follow("skipped")).ToArray();
        write(follow);
        if (Environment.GetEnvironmentVariable("WOWWOW_TEST_AREA_BATCH") is {Length:>0} followFolder)
            File.Copy(file,Path.Combine(followFolder,"follow.jsonl.gz"));
        HuntDataset.Import(db+".follow","sample",file);
        var pair=HuntDataset.PatrolImpact(db+".follow").Comparisons.Single();
        Check(pair is {MeanKills30sChange:1,Selected:{FollowComplete:1,FollowOtherSameEntryThreat:1},
            Other:{FollowComplete:1,FollowSameTokenThreat:1},KillsPerHourChange:0},
            "distinguish the same skipped patrol from a different threat of the same type after clearing");
        var intentional=Follow("skipped");
        intentional[5]=intentional[5] with {Choice=intentional[5].Choice! with {Token=77},Intended=77,Nominated=77};
        write(intentional);
        HuntDataset.Import(db+".retarget","sample",file);
        Check(HuntDataset.PatrolCosts(db+".retarget").Single().Follow is
            {LaterSelectedMs:4000,SameTokenThreatAfterNextChoiceMs:null},"later selection cannot be called unplanned interference");
        write(Follow("cutoff").Concat(Follow("overlap")).ToArray());
        HuntDataset.Import(db+".cutoff","sample",file);
        var limited=HuntDataset.PatrolImpact(db+".cutoff").Comparisons.Single();
        Check(limited is {MeanKills30sChange:null,Selected:{FollowUnknown:1,FollowComplete:1},Other.FollowOverlaps:1} &&
            HuntDataset.PatrolCosts(db+".cutoff").Single(x=>x.Follow.End=="deadline").Follow.Kills==null,
            "no second credit for overlapping windows and no interpolation across the deadline");
        var data=db+".fit";
        foreach(var alias in new[]{"learn","screen","reserved"})
        {
            var origin=new HuntOrigin(Guid.NewGuid(),Guid.NewGuid(),"1.0.74.1226");
            write(Enumerable.Range(0,24).SelectMany(_=>Encounter(true).Concat(Encounter(false)))
                .Concat(Encounter(true,true)).Select(x=>x with {Origin=origin}).ToArray());
            if (Environment.GetEnvironmentVariable("WOWWOW_TEST_AREA_BATCH") is {Length:>0} path)
                File.Copy(file,Path.Combine(path,"patrol-"+alias+".jsonl.gz"));
            HuntDataset.Import(data,alias,file);
        }
        var folder=db+".private";
        var fit=HuntDataset.TrainSeries(data,"screen","reserved",Path.Combine(folder,"round"));
        Check(fit.Results.Single(r=>r.Model==PatrolInput.Family) is {Status:"candidate",Train:48,Validation:48,Unknown:2},
            "one opening per pass, unknown contacts excluded");
        var trial=HuntDataset.Stage(Path.Combine(folder,"round"),PatrolInput.Family,folder+"-trial");
        var model=HuntDataset.VerifyModel(data,"screen",Path.Combine(folder,"round",PatrolInput.Family+".json"),"reserved");
        var policy=new HuntPolicy("Free",null,null,null,null,false,false,false,false,false,false,seed.ShadowModel)
            {PatrolModel=trial.Version};
        var capture=new List<HuntTrainingFrame>();
        var clock=new Clock();
        var walker=Guid.NewGuid();
        var generation=Guid.NewGuid();
        var recorder=new HuntTrainingRecorder(world.Session.Player,4,"Shadow",capture.Add,
            ()=>new(HuntState.Fight,false,null),clock,MonsterAvoidanceSettings.Default with {LowAggressorRadius=20},
            policy,patrolModel:model);
        recorder.Observe(world,generation,1,true);
        for(int step=1;step<=3;step++)
        {
            clock.Ms+=1000;
            recorder.Survey(new(world.Session,[new(walker,101,"",new(30-2*step,2,3),Level:14,Aggressive:true)
                {Rank=MonsterRank.Normal}]){Publication=step*2});
            recorder.Observe(world,generation,step*2+1,true);
        }
        capture[^1].Validate();
        Check(capture[^1].PatrolScores is [{Support:24,Risk:>.5}] &&
            capture.Take(capture.Count-1).All(f=>f.PatrolScores==null),"three published sightings required for patrol scores");
        var feedback=Encounter(true).Concat(Encounter(false)).Select(f=>f with {Mode="Shadow",Policy=policy,
            PatrolScores=PatrolForecast.Score(f,model)}).ToArray();
        Check(trial.FinalTest==48 && feedback[0].PatrolScores!.Single().Risk>feedback[2].PatrolScores!.Single().Risk &&
            PatrolForecast.Score(Frame(0,inbound) with {Visible=25},model)==null &&
            PatrolForecast.Score(Frame(0,inbound,inbound with {Token=78,X=23}),model) is {Length:2},
            "only use complete surveys and score every approaching token independently");
        write(feedback);
        HuntDataset.Import(db+".review","new",file);
        Check(HuntDataset.ReviewShadow(db+".review",model).Single(r=>r.Phase=="*") is {Labelled:2,Losses:1},
            "review actual contacts, including quiet expiry");
        feedback[0]=feedback[0] with {PatrolScores=[new(77,24,.1)]};
        write(feedback);
        HuntDataset.Import(db+".tampered","new",file);
        try {HuntDataset.ReviewShadow(db+".tampered",model);throw new Exception("wrong patrol score");}
        catch(InvalidDataException){}
    }
}

internal static partial class HuntTests
{
    internal static async Task RouteTrialAsync(HuntLossModel model)
    {
        foreach(var scenario in new[]{"active","disabled","finish","stale"})
        {
            var enemy=FreeMonster("enemy",15,2,true) with {Target=Scope.Player,Rank=MonsterRank.Normal};
            var first=FreeMonster("first",15,50,true) with {Rank=MonsterRank.Normal};
            var second=FreeMonster("second",15,50,true) with {Rank=MonsterRank.Normal};
            var game=FreeGame(enemy,first,second);
            ConfirmTarget(game,enemy);
            game.WorldGeneration=Guid.NewGuid();
            game.LastWorldVersion=1;
            game.World=game.World with {PlayerHealth=new(62,100),PlayerInCombat=true,
                Target=game.World.Target with {Defending=true,MaximumHealth=100,Health=scenario=="finish"?20:80}};
            var clock=new Clock();
            var log=Wow.Core.Diagnostics.NoOpAppLogger.Instance;
            var learning=new Wow.Application.Skills.CombatLearningSession(4,new SequenceSink(),log,
                Wow.Application.Skills.CombatLearningMode.Adaptive,clock,owner:Scope);
            var bot=new HuntController(SmartSettings,game,log,[],[],clock,new FakeHuntNavigation(),
                learning:learning,collectTargets:true,targetClass:4,combatReposition:true,escapeEnabled:true,
                previewRetreat:true,routeLossModel:model,routeTrial:scenario!="disabled",areaRecording:()=>true);
            game.Combat=game.Combat with {GlobalCooldown=true};
            int reads=0;
            game.CurrentMonsterRead=_=>Task.FromResult<HuntMonsters?>(game.Monsters with
                {Publication=scenario=="stale"?4:++reads+1});
            for(int i=0;i<3;i++)
            {
                int x=52-3*i;
                game.Monsters=new(Scope,[enemy,first with {Position=new(x,0,0)},second with {Position=new(0,x,0)}]);
                await bot.TickAsync(default);
                clock.Advance(750);
            }
            var context=bot.TrainingContext();
            var decision=context.Patrol?.Decision;
            Check(decision is {Decision:"continue",EscapePreview.ClearSeparation:>0} &&
                (decision.Trial!=null)==(scenario is "active" or "stale") &&
                (context.Retreat?.RouteTrialId!=null)==(scenario=="active" && decision.Trial?.Applied==true),
                "route trial "+scenario+" "+bot.TrainingPolicy(null).RouteTrial+" "+decision?.ScoreRoute(4,model)+" "+context.Retreat?.RouteTrialId+" "+decision?.Trial);
        }
    }
}
