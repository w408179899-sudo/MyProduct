using Roadhog.Application.BagCleanup;
using Roadhog.Application.Travel;
using Roadhog.Application.Workers;
using Roadhog.Core.Input;
using Roadhog.Core.Model;
using Roadhog.Core.Paths;
using static Roadhog.Application.Trading.TradingActions;

namespace Roadhog.Application.Trading;

public sealed class GroceryTripInterruptedException(string reason) : Exception(reason);
public sealed class GroceryTripDepartureFailedException(string reason) : Exception(reason);
internal sealed class GroceryTripDepartureNotReadyException(string reason) : InvalidOperationException(reason);
internal sealed class GroceryReturnInputUnconfirmedException(Exception cause) :
    Exception("回程输入结果未确认，继续核对是否已出发。", cause);

public sealed class GroceryReturnSequence(IKeyboardInput input,
    Func<int, CancellationToken, Task>? delay = null, Func<DateTimeOffset>? clock = null)
{
    internal sealed record InterruptedCast(TownReturnTransition Transition, int Clicks, DateTimeOffset ClickedAt);

    internal sealed class CombatResume
    {
        public InterruptedCast? Pending { get; set; }
        public bool AwaitingReadyDeparture { get; set; }
    }

    public const int MaxScrollClicks = 3;
    public static readonly TimeSpan DepartureTimeout = TimeSpan.FromSeconds(20);
    public static readonly TimeSpan ArrivalTimeout = TimeSpan.FromMinutes(2);
    public static InventoryItemSnapshot? FindScroll(IEnumerable<InventoryItemSnapshot> bag, string name) =>
        bag.Where(i => !i.IsEquipped && i.Slot >= 0 && i.Count > 0 &&
            string.Equals(i.Name, name.Trim(), StringComparison.OrdinalIgnoreCase)).OrderBy(i => i.Slot).FirstOrDefault();

    public Task RunAsync(AccountWorkerContext context, SharedPathDocument destination, string itemName, Action<string> report,
        string tripName = "杂货回程", string retryEventName = "grocery_shop.return.retry", bool viaResetPoint = true,
        uint? merchantServerObjectId = null) =>
        RunAsync(context, destination, itemName, report, tripName, retryEventName, viaResetPoint, resume: null, merchantServerObjectId);

    internal async Task RunAsync(AccountWorkerContext context, SharedPathDocument destination, string itemName, Action<string> report,
        string tripName, string retryEventName, bool viaResetPoint, CombatResume? resume, uint? merchantServerObjectId = null,
        bool refreshScrollHover = false, bool retainCastProgress = false)
    {
        var token = context.StopToken;
        var actions = new TradingActions(input, context.Snapshots, token, delay);
        var safety = new BagCleanupSafetyChecker();
        DateTimeOffset Now() => clock?.Invoke() ?? DateTimeOffset.UtcNow;
        async Task<ChannelTransitionSnapshot> Scene() => (await context.Snapshots.ReadChannelTransitionAsync().WaitAsync(token)).Value;
        async Task<InventoryInteractionSnapshot> Bag() => (await context.Snapshots.ReadInventoryInteractionAsync().WaitAsync(token)).Value;
        var pending = resume?.Pending;
        var departure = pending?.Transition.Departure ?? await Scene();
        if (!departure.IsReady || !departure.Player!.IsAlive)
            throw new GroceryTripDepartureNotReadyException(tripName + "前角色尚未就绪。");
        Require(destination.MapId is > 0 && destination.PointCount > 0, tripName + "路径需要录制地图及入口坐标。");
        var transition = pending?.Transition ?? new TownReturnTransition();
        var lastCheckedScene = departure;
        var clicks = pending?.Clicks ?? 0;
        var clickedAt = pending?.ClickedAt ?? default;
        void RecordClick()
        {
            clickedAt = Now();
            if (clicks == 0)
            {
                departure = lastCheckedScene;
                transition.Start(departure, destination, clickedAt);
            }
            clicks++;
            if (retainCastProgress && resume is not null) resume.Pending = new(transition, clicks, clickedAt);
        }
        async Task<bool> BeforeClick()
        {
            var scene = await Scene();
            if (scene.IsReady && scene.Player!.IsDead) throw new CleanupDeathInterruptionException();
            // Only an already submitted cast can transition while preparing another click.
            var previousCastAdvanced = clicks > 0 && transition.Observe(scene) != TownReturnPhase.WaitingForDeparture;
            var sameScene = scene.IsReady && scene.Player!.IsAlive && scene.Channel!.MapId == departure.Channel!.MapId &&
                scene.Channel.Index == departure.Channel.Index &&
                scene.Player.CharacterName == departure.Player!.CharacterName && scene.Player.EntityId == departure.Player.EntityId;
            if (previousCastAdvanced || !sameScene)
            {
                context.Logger.Warn("grocery_shop.return.before_click_scene_changed", new Dictionary<string, object?>
                { ["account"] = context.Config.AccountName, ["phase"] = transition.Phase.ToString(), ["position"] = scene.Player?.Position,
                    ["departure"] = departure.Player?.Position, ["mapId"] = scene.Channel?.MapId, ["ready"] = scene.IsReady,
                    ["clicks"] = clicks });
                if (previousCastAdvanced) return false;
                throw new InvalidOperationException("使用卷轴前角色场景改变。");
            }
            await CheckAttack(scene);
            var ui = await Bag();
            var idle = !ui.ShopIsOpen && !ui.IsSelling && ui.DiscardDialog == null && !ui.OtherModalOpen;
            if (!idle) context.Logger.Warn("grocery_shop.return.before_click_ui_changed", new Dictionary<string, object?>
            { ["account"] = context.Config.AccountName, ["shopOpen"] = ui.ShopIsOpen, ["selling"] = ui.IsSelling,
                ["discardDialog"] = ui.DiscardDialog != null, ["otherModal"] = ui.OtherModalOpen });
            if (idle && clicks == 0) lastCheckedScene = scene;
            return idle;
        }
        uint? hp = pending is null ? departure.Player!.CurrentHp : null;
        Exception? failure = null;
        async Task CheckAttack(ChannelTransitionSnapshot scene)
        {
            var attacker = await safety.FindAttackingTargetNameAsync(context, merchantServerObjectId);
            if (!string.IsNullOrWhiteSpace(attacker) || scene.Player!.CurrentHp < hp)
            {
                await actions.Key("Escape");
                throw new GroceryTripInterruptedException(tripName + "被攻击打断，先战斗：" + attacker);
            }
            hp = scene.Player!.CurrentHp;
        }
        async Task ClickReturnItemAsync(InventoryItemSnapshot item)
        {
            var attempted = false;
            try
            {
                await actions.RightClickBag(item, BeforeClick, viaResetPoint, refreshScrollHover,
                    beforeMouseDown: retainCastProgress ? () => { RecordClick(); attempted = true; } : null,
                    confirmNewHover: retainCastProgress);
                if (!retainCastProgress) RecordClick();
            }
            catch (Exception ex) when (attempted && !token.IsCancellationRequested)
            {
                throw new GroceryReturnInputUnconfirmedException(ex);
            }
        }
        try
        {
            await actions.Reset();
            if (pending is null)
            {
                var nearbyIndex = NearbyPathEntry.Find(departure, destination);
                if (nearbyIndex >= 0)
                {
                    var ui = await Bag();
                    Require(!ui.ShopIsOpen && !ui.IsSelling && ui.DiscardDialog == null && !ui.OtherModalOpen,
                        "已在路径附近，但存在其他背包操作。");
                    await CheckAttack(departure);
                    report($"已在所选路径第 {nearbyIndex + 1} 点附近，无需使用回程卷轴");
                    context.Logger.Info("grocery_shop.return.already_near_path", new Dictionary<string, object?>
                        { ["account"] = context.Config.AccountName, ["path"] = destination.Name, ["position"] = departure.Player!.Position, ["pointNumber"] = nearbyIndex + 1 });
                    return;
                }
                var item = FindScroll((await context.Snapshots.ReadInventoryAsync().WaitAsync(token)).Value, itemName)
                    ?? throw new GroceryTripDepartureFailedException("背包没有配置的回程卷轴：" + itemName);
                Require(await BeforeClick(), "使用卷轴前存在其他背包操作。");
                if (!(await Bag()).IsOpen)
                {
                    await actions.Key("I");
                    await actions.Wait(Bag, s => s.IsOpen && !s.OtherModalOpen);
                }
                report("准备右键回程卷轴：" + item.Name);
                await ClickReturnItemAsync(item);
                report("回程卷轴已右键，等待读条和落点确认");
            }
            var tripStartedAt = pending is null ? clickedAt : Now();
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var scene = await Scene();
                if (scene.IsReady)
                    Require(scene.Player!.CharacterName == departure.Player!.CharacterName,
                        "回程期间角色身份改变。");
                var phase = transition.Observe(scene);
                if (phase == TownReturnPhase.Dead || scene.IsReady && scene.Player!.IsDead) throw new CleanupDeathInterruptionException();
                if (phase == TownReturnPhase.Arrived && scene.IsReady)
                {
                    Require(TownReturnTransition.MatchesDestination(scene, destination), "回程落点已改变，不能继续。");
                    var bag = await Bag();
                    Require(!bag.OtherModalOpen && bag.DiscardDialog == null && !bag.ShopIsOpen && !bag.IsSelling, "回程后背包操作状态改变。");
                    if (bag.IsOpen) { await actions.Key("I"); await actions.Wait(Bag, s => !s.IsOpen); }
                    if (retainCastProgress && resume is not null) resume.Pending = null;
                    report("卷轴回程落点已确认");
                    return;
                }
                if (Now() - tripStartedAt >= ArrivalTimeout)
                    throw new CleanupExecutionFailedException($"{tripName}落点确认超过 {ArrivalTimeout.TotalSeconds:0} 秒：阶段={phase}，目标地图={destination.MapId}，当前地图={scene.Channel?.MapId}；放弃本次清包，返回主流程。", new TimeoutException());
                // Do not inspect attackers from the departure map once loading starts.
                if (!transition.SawLoading && scene.IsReady && scene.Channel!.MapId == departure.Channel!.MapId &&
                    (resume is null || phase == TownReturnPhase.WaitingForDeparture))
                {
                    await CheckAttack(scene);
                    if (phase == TownReturnPhase.WaitingForDeparture && Now() - clickedAt >= DepartureTimeout)
                    {
                        await actions.Key("Escape");
                        // A delayed transfer can race cancellation. Confirm a ready original
                        // scene before returning the worker to normal work.
                        await actions.Pause(500);
                        scene = await Scene(); phase = transition.Observe(scene);
                        if (phase == TownReturnPhase.Dead) throw new CleanupDeathInterruptionException();
                        if (phase == TownReturnPhase.WaitingForDeparture && scene.IsReady)
                        {
                            await CheckAttack(scene);
                            Require(scene.Channel!.Index == departure.Channel!.Index &&
                                scene.Player!.EntityId == departure.Player!.EntityId && scene.Player.CharacterName == departure.Player.CharacterName,
                                "重试回程前角色场景改变。");
                            if (clicks >= MaxScrollClicks)
                                throw new GroceryTripDepartureFailedException("回程卷轴已尝试 3 次仍未出发，结束本次任务，之后重新判断触发条件。");
                            if (!await BeforeClick())
                            {
                                if (transition.Phase != TownReturnPhase.WaitingForDeparture) continue;
                                throw new InvalidOperationException("重试卷轴前存在其他背包操作。");
                            }
                            var retryInventory = (await context.Snapshots.ReadInventoryAsync().WaitAsync(token)).Value;
                            if (transition.Observe(await Scene()) != TownReturnPhase.WaitingForDeparture) continue;
                            var item = FindScroll(retryInventory, itemName)
                                ?? throw new GroceryTripDepartureFailedException("重试时所选回程卷轴已不存在：" + itemName);
                            if (!(await Bag()).IsOpen)
                            {
                                await actions.Key("I");
                                await actions.Wait(Bag, s => s.IsOpen && !s.OtherModalOpen);
                            }
                            report($"回程尚未出发，重新右键卷轴（{clicks + 1}/{MaxScrollClicks}）");
                            // Recheck the transition immediately before the input, including delayed loading.
                            try { await ClickReturnItemAsync(item); }
                            catch (InvalidOperationException) when (transition.Phase is TownReturnPhase.Loading or TownReturnPhase.WaitingForDestination or TownReturnPhase.Arrived)
                            { continue; }
                            context.Logger.Info(retryEventName, new Dictionary<string, object?>
                                { ["account"] = context.Config.AccountName, ["clicks"] = clicks, ["instanceId"] = item.InstanceId });
                        }
                    }
                }
                report(transition.SawLoading ? tripName + "正在加载地图，等待落点确认" : tripName + "等待传送和正确落点");
                await actions.Pause(100);
            }
        }
        catch (GroceryTripInterruptedException ex) when (resume is not null && clicks > 0)
        {
            resume.Pending = new(transition, clicks, clickedAt);
            failure = ex;
            throw;
        }
        catch (Exception ex) { failure = ex; throw; }
        finally
        {
            // Closing a still-open bag makes the normal combat shortcut usable again.
            try
            {
                if (!token.IsCancellationRequested && failure is not (Roadhog.Core.Api.SnapshotReadBudgetExceededException or CleanupExecutionFailedException))
                {
                    var scene = await Scene();
                    if (failure is GroceryTripInterruptedException && resume?.Pending is { } interrupted)
                        interrupted.Transition.Observe(scene);
                    if (scene.IsReady && !scene.Player!.IsDead)
                    {
                        var bag = await Bag();
                        if (bag.IsOpen && !bag.OtherModalOpen && bag.DiscardDialog == null && !bag.ShopIsOpen && !bag.IsSelling)
                        { await actions.Key("I"); await actions.Wait(Bag, s => !s.IsOpen); }
                    }
                }
            }
            catch (Exception ex) when (failure != null)
            {
                context.Logger.Warn("grocery_shop.return.close_failed", new Dictionary<string, object?>
                    { ["account"] = context.Config.AccountName, ["originalError"] = failure.Message, ["error"] = ex.Message });
            }
            finally
            {
                try { await actions.Reset(); }
                catch (Exception ex) when (failure != null)
                {
                    context.Logger.Warn("grocery_shop.return.release_failed", new Dictionary<string, object?>
                        { ["account"] = context.Config.AccountName, ["originalError"] = failure.Message, ["error"] = ex.Message });
                }
            }
        }
    }
}
