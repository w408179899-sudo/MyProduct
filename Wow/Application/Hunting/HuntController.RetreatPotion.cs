using Wow.Core.Accounts;
using Wow.Core.Hunting;

namespace Wow.Application.Hunting;

internal sealed partial class HuntController
{
    private sealed class FlightPotion
    {
        internal DateTimeOffset Next, Deadline;
        internal CareResource Before;
        internal long Publication;
        internal RetreatPotion? Trace;

        internal void Observe(HuntWorld frame,long version,DateTimeOffset now)
        {
            if (Trace is not { Sent:true, Rise:null } used || version<=Publication || now>Deadline ||
                frame.Life!=HuntLife.Alive || frame.PlayerHealth is not {Current:>0} hp ||
                hp.Maximum!=Before.Maximum || hp.Current>hp.Maximum || hp.Current<=Before.Current) return;
            Trace=used with { Rise=100d*(hp.Current-Before.Current)/hp.Maximum };
        }
    }

    // One dispatch attempt per escape. Never open bags or wait for a heal before moving.
    private async Task TryFlightPotionAsync(Retreat run,HuntWorld frame,long version,long survey,CancellationToken token)
    {
        var potion=run.Potion;
        var now=_clock.GetUtcNow();
        if (potion.Trace!=null || now<potion.Next || !_hasCombatCare || game is not IHuntCareSession care ||
            _retreatGeneration==Guid.Empty || version<=0 || survey<=version || game.LastWorldVersion!=version ||
            frame.PlayerInCombat!=true || frame.PlayerCastingOrChanneling || frame.OnTaxi==true ||
            frame.PlayerHealth is not {Current:>0,Maximum:>0} hp || settingsPending?.Invoke()==true) return;

        bool Eligible(CareRule rule) => rule.IsConfigured && rule.Subject==CareSubject.PlayerHealth &&
            rule.Action.Method==CareMethod.Potion && !rule.Action.UsesBagItem && rule.Allows(true) &&
            hp.Below(rule.BelowPercent) && now>=_nextCareAction.GetValueOrDefault(rule.Action);
        var eligible = settings.Care.Rules.Where(Eligible).ToArray();
        if (eligible.Length == 0) return;
        potion.Next=now.AddSeconds(1);
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(150);
        HuntCareSnapshot? snapshot;
        try { snapshot=await ReadCareForHuntAsync(care,frame.Session,limit.Token, rules: eligible).ConfigureAwait(false); }
        catch(OperationCanceledException) when (!token.IsCancellationRequested && limit.IsCancellationRequested) { return; }
        if (limit.IsCancellationRequested || snapshot is not {Life:HuntLife.Alive,InCombat:true,Casting:false} ||
            snapshot.Session!=frame.Session || snapshot.Player.Id!=frame.Session.Player ||
            snapshot.Player.Health is not {Current:>0} before || before.Maximum!=hp.Maximum || before.Current>before.Maximum ||
            game.WorldGeneration!=_retreatGeneration || game.LastWorldVersion!=version || settingsPending?.Invoke()==true ||
            settings.Care.Rules.FirstOrDefault(r=>Eligible(r) && snapshot.CanActivate(r)) is not { } rule) return;

        token.ThrowIfCancellationRequested();
        _nextCareAction[rule.Action]=_clock.GetUtcNow().AddSeconds(rule.RepeatSeconds);
        potion.Trace=new(false,100d*before.Current/before.Maximum,null);
        if (!await care.TryCareActionAsync(snapshot,rule,token).ConfigureAwait(false) ||
            game.WorldGeneration!=_retreatGeneration) return;
        _supplies=_supplies with {Potions=_supplies.Potions+1};
        potion.Before=before;
        potion.Deadline=_clock.GetUtcNow()+CareConfirmWait;
        potion.Publication=Math.Max(survey,game.LastWorldVersion);
        potion.Trace=potion.Trace with {Sent=true};
    }
}
