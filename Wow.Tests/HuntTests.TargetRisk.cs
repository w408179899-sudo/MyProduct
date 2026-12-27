using Wow.Application.Hunting;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;

namespace Wow.Tests;

internal static partial class HuntTests
{
    // Stable identities let equal-distance direct shots exercise the model tie breakers.
    private static NearbyMonster DirectPeer(bool first, int level = 15, decimal x = 20) =>
        FreeMonster(first ? "first" : "second", level, x) with
        {
            Id = new Guid(first ? 1 : 2, 0, 0, new byte[8]),
            // More than eight yards apart keeps the two place histories distinct.
            Position = new(x, first ? 4.1m : -4.1m, 0)
        };

    internal static async Task TargetRiskAsync(HuntLossModel model)
    {
        string[] modes=["collect","shadow","active","ranked","far","defense","partial","unknown"];
        if (model.Model==HuntLossModel.Adds) modes=[..modes,"combat","pet"];
        foreach (var mode in modes)
        {
            var first = DirectPeer(true);
            var other = DirectPeer(false, x: mode=="far" ? 25 : 20);
            var threat = FreeMonster("danger",15,20,true) with { Position=new(20,21,0) };
            if (mode=="defense") first = first with { Target=Scope.Player };
            var game = FreeGame(first,other,threat);
            if (mode=="partial") game.Monsters = game.Monsters with { Incomplete=true };
            if (mode=="unknown") game.Monsters = game.Monsters with { Contacts=[new(Guid.NewGuid(),new(16,0,0),null)] };
            game.World = game.World with { ForwardYaw=0, PlayerHealth=new(100,100) };
            if (mode=="combat") game.World=game.World with { PlayerInCombat=true };
            if (mode=="pet") game.World=game.World with { LocalPets=[new(Guid.NewGuid(),Guid.NewGuid())] };
            var clock = new Clock();
            var nav = new FakeHuntNavigation { ClearShot=true };
            var bot = new HuntController(SmartSettings,game,NoOpAppLogger.Instance,[threat.Name],
                mode=="ranked" ? [first.Name] : [],clock,nav,collectTargets:true,
                targetModel:mode=="collect" ? null : model,applyTargetModel:mode!="shadow",targetClass:4);
            await bot.TickAsync(default);
            var status = bot.TrainingContext();
            if (mode is "defense" or "partial" or "unknown")
            {
                Check(status.Choice==null,"skip model on "+mode);
                continue;
            }
            var pick = status.Choice!;
            Check(pick != null && pick.Options[0] is { Nearby:1, Along:0,Direct:true } &&
                pick.Selected==(mode=="active" ? 1 : 0) && pick.Suggested==(mode is "active" or "shadow" ? 1 : 0) &&
                status.ChoiceId==(mode=="active" ? other.Id : first.Id),mode+" "+System.Text.Json.JsonSerializer.Serialize(pick));
            var events = new List<HuntTrainingFrame>();
            var recorder = new HuntTrainingRecorder(Scope.Player,4,"Adaptive",events.Add,bot.TrainingContext,clock);
            var gen = Guid.NewGuid();
            recorder.Observe(game.World,gen,1,false);
            clock.Advance(4100);
            recorder.Observe(game.World,gen,2,false);
            Check(events.Count==2 && events[0].Choice is { Token:>0 } committed &&
                events[0].Intended==committed.Token && events[1].Choice==null,
                "emit committed choice once");
            events[0].Validate();
            if (mode=="active")
            {
                game.World=game.World with { Target=new(other.Id,80,true,false,other.Position,other.Level,Defending:true) };
                await bot.TickAsync(default);
                var defending=bot.TrainingContext();
                Check(defending.Engaged==other.Id && defending.Intended==other.Id,
                    $"return fire must not relabel an intentional pull {defending} expected {other.Id}");
            }
        }
    }
}
