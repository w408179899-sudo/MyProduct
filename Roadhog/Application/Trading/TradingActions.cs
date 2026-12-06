using Roadhog.Application.Input;
using Roadhog.Core.Api;
using Roadhog.Core.Common;
using Roadhog.Core.Input;
using Roadhog.Core.Model;

namespace Roadhog.Application.Trading;

/// <summary>Input only after official UI identity, cursor and player-state validation.</summary>
public sealed class TradingActions(IKeyboardInput input, IRoadhogSnapshotReader snapshots, CancellationToken token,
    Func<int, CancellationToken, Task>? delay = null)
{
    public sealed class ConfirmationTimeoutException() : TimeoutException("游戏未确认操作，已停止；不会重复提交交易。");
    // Only pre-input guards may use this exception. Input/settlement failures must
    // remain distinguishable because a sale may already have reached the game.
    public sealed class ClickNotSentException(string message) : InvalidOperationException(message);
    private string? character;
    public Task Pause(int ms, CancellationToken? cancellation = null) => delay?.Invoke(ms, cancellation ?? token) ?? Task.Delay(ms, cancellation ?? token);
    public async Task Alive()
    {
        token.ThrowIfCancellationRequested();
        var p = (await snapshots.ReadPlayerAsync().WaitAsync(token)).Value;
        character ??= p.CharacterName;
        Require(!p.IsDead && p.CharacterName == character, "角色死亡或身份改变，停止交易。");
    }
    public async Task Key(string key)
    {
        await Alive(); Check(await input.PressKeyAsync(key, TimeSpan.FromMilliseconds(60), token));
    }
    public async Task<T> Wait<T>(Func<Task<T>> read, Func<T, bool> condition, int timeoutMs = 8000)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeoutMs);
        using var readCancellation = SnapshotReadBudget.EnterCancellation(deadline.Token);
        try
        {
            while (true)
            {
                var value = await read().WaitAsync(deadline.Token);
                await Alive().WaitAsync(deadline.Token);
                if (condition(value)) return value;
                await Pause(100, deadline.Token);
            }
        }
        catch (SnapshotReadBudgetExceededException) { throw; }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw new ConfirmationTimeoutException(); }
        finally { deadline.Cancel(); }
    }
    public async Task Click<T>(Func<Task<T>> read, Func<T, GameUiPoint?> locate, Func<T, bool> guard,
        RoadhogMouseButton button = RoadhogMouseButton.Left, bool shift = false, Action? beforeMouseDown = null)
    {
        await Alive();
        var state = await read(); var point = locate(state);
        if (point == null || !guard(state)) throw new ClickNotSentException("交易对象或控件不可操作。");
        await new FeedbackMouseMover(input, snapshots, delay).MoveAsync(point!, token);
        await Alive();
        state = await read();
        var cursor = (await snapshots.ReadUiCursorAsync().WaitAsync(token)).Value.Position;
        if (!(guard(state) && locate(state) == point && Math.Abs(cursor.X - point!.X) <= 1 && Math.Abs(cursor.Y - point.Y) <= 1))
            throw new ClickNotSentException("点击前交易对象或光标改变。");
        try
        {
            if (shift)
            {
                Check(await input.KeyDownAsync("ShiftKey", token));
                // Separate HID reports so the game observes the modifier before the click.
                await Pause(100);
                await Alive();
                state = await read();
                cursor = (await snapshots.ReadUiCursorAsync().WaitAsync(token)).Value.Position;
                Require(guard(state) && locate(state) == point && Math.Abs(cursor.X - point!.X) <= 1 && Math.Abs(cursor.Y - point.Y) <= 1,
                    "组合点击前交易对象或光标改变。");
            }
            beforeMouseDown?.Invoke();
            Check(await input.MouseDownAsync(button, token)); await Pause(35);
        }
        finally
        {
            try
            {
                await input.MouseUpAsync(button, CancellationToken.None);
                if (shift) await Pause(100);
            }
            finally { if (shift) await input.KeyUpAsync("ShiftKey", CancellationToken.None); }
        }
    }
    public async Task Number<T>(Func<Task<T>> read, Func<T, GameUiPoint?> locate, Func<T, bool> guard, ulong value)
    {
        await Click(read, locate, guard);
        try { Check(await input.KeyDownAsync("ControlKey", token)); await Key("A"); }
        finally { await input.KeyUpAsync("ControlKey", CancellationToken.None); }
        foreach (var digit in value.ToString(System.Globalization.CultureInfo.InvariantCulture))
        {
            Require(guard(await read()), "输入时交易对象改变。");
            await Key("D" + digit);
        }
    }
    public async Task Move(GameUiPoint point)
    {
        await Alive();
        await new FeedbackMouseMover(input, snapshots, delay).MoveAsync(point, token);
    }
    public async Task AdvertisementText(Func<Task<PersonalShopSnapshot>> read, Func<PersonalShopSnapshot, GameUiPoint?> locate,
        Func<PersonalShopSnapshot, bool> guard, string text)
    {
        Require(text.All(c => char.IsAsciiDigit(c) || c is ' ' or '%'), "摊位文字包含不支持的字符。");
        await Click(read, locate, guard, RoadhogMouseButton.Left);
        await Pause(100);
        var state = await read();
        Require(guard(state), "清除摊位文字时界面改变。");
        // This edit box does not reliably support Ctrl+A. Clear only the observed
        // text, with a confirmed decrease after each Backspace and one focus click.
        while (state.AdvertisementText.Length > 0)
        {
            var length = state.AdvertisementText.Length;
            await Key("Back");
            state = await Wait(read, s => guard(s) && s.AdvertisementText.Length < length);
            await Pause(60);
        }
        foreach (var character in text)
        {
            Require(guard(await read()), "输入摊位文字时界面改变。");
            if (character == '%')
            {
                try
                {
                    Check(await input.KeyDownAsync("ShiftKey", token));
                    await Pause(100);
                    Require(guard(await read()), "输入百分号时摊位界面改变。");
                    await Key("D5");
                    await Pause(100);
                }
                finally { await input.KeyUpAsync("ShiftKey", CancellationToken.None); }
            }
            else await Key(character == ' ' ? "Space" : "D" + character);
            await Pause(100);
        }
    }
    public async Task Scroll(GameUiPoint point, int delta)
    {
        await Move(point); await Alive(); Check(await input.ScrollMouseAsync(delta, token));
    }
    public async Task Reset()
    {
        // Release even on user Stop, but a failed device must not trap a finally block.
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var releaseToken = deadline.Token;
        if (input is IInputStateReset reset) Check(await reset.ReleaseAllAsync(releaseToken).WaitAsync(releaseToken));
        else
        {
            foreach (var key in new[] { "W", "A", "S", "D", "ShiftKey", "ControlKey" }) await input.KeyUpAsync(key, releaseToken).WaitAsync(releaseToken);
            await input.MouseUpAsync(RoadhogMouseButton.Left, releaseToken).WaitAsync(releaseToken);
            await input.MouseUpAsync(RoadhogMouseButton.Right, releaseToken).WaitAsync(releaseToken);
        }
    }
    public async Task BringBagToFront(Func<Task<bool>> guard)
    {
        async Task<InventoryInteractionSnapshot> Bag()
        {
            Require(await guard(), "打开背包前交易页面变化。");
            var state = (await snapshots.ReadInventoryInteractionAsync().WaitAsync(token)).Value;
            Require(!state.OtherModalOpen && state.DiscardDialog == null && !state.ShopIsOpen && !state.IsSelling,
                "存在其他背包操作或弹窗，不能切换背包。");
            return state;
        }
        // An open inventory can sit behind the auction. Reopening raises it above
        // the auction; observe both transitions before using its new item geometry.
        if ((await Bag()).IsOpen)
        {
            await Key("I");
            await Wait(Bag, s => !s.IsOpen);
        }
        Require(!(await Bag()).IsOpen, "重新打开前背包状态变化。");
        await Key("I");
        await Wait(Bag, s => s.IsOpen);
    }
    public async Task RightClickBag(InventoryItemSnapshot item, Func<Task<bool>> guard, bool viaResetPoint = true,
        bool refreshScrollHover = false, Action? beforeMouseDown = null, bool confirmNewHover = false)
    {
        var beforeHover = confirmNewHover ? (await snapshots.ReadInventoryInteractionAsync().WaitAsync(token)).Version : 0;
        async Task<InventoryInteractionSnapshot> Bag() => (await snapshots.ReadInventoryInteractionAsync(beforeHover).WaitAsync(token)).Value;
        Require((await Bag()).IsOpen, "登记前背包未打开，请先准备背包窗口。");
        Require(await guard(), "登记前交易页面变化。");
        GameUiPoint? Locate(InventoryInteractionSnapshot s) => s.Items.SingleOrDefault(i => i.InstanceId == item.InstanceId && i.TemplateId == item.TemplateId && i.Quantity == item.Count)?.Point;
        var point = Locate(await Bag()) ?? throw new InvalidOperationException("目标物品不在可见背包中。");
        var mover = new FeedbackMouseMover(input, snapshots, delay);
        if (viaResetPoint)
            await new InventoryItemMouseMover(input, snapshots, delay).MoveAsync(point, token,
                async () => { await Alive(); Require(await guard(), "移动到物品前交易页面变化。"); });
        else
            await mover.MoveAsync(point, token);
        if (refreshScrollHover && (await Bag()).HoveredInstanceId != item.InstanceId)
        {
            Require(await guard(), "刷新卷轴悬停前场景或背包状态变化。");
            var cursor = (await snapshots.ReadUiCursorAsync().WaitAsync(token)).Value;
            const int hoverExitDistance = 64;
            var exitX = point.X + (point.X + hoverExitDistance < cursor.Width ? hoverExitDistance : -hoverExitDistance);
            await mover.MoveAsync(new(exitX, point.Y), token);
            Require(await guard(), "移回卷轴前场景或背包状态变化。");
            var bag = await Bag();
            Require(bag.IsOpen && Locate(bag) == point, "刷新悬停时卷轴位置变化，尚未右键。");
            await mover.MoveAsync(point, token);
        }
        try { await Wait(Bag, s => s.HoveredInstanceId == item.InstanceId); }
        catch (ConfirmationTimeoutException) when (refreshScrollHover)
        { throw new ClickNotSentException("卷轴悬停未确认，尚未右键。"); }
        Require(await guard(), "登记前交易页面变化。");
        async Task<InventoryInteractionSnapshot> GuardedBag()
        {
            Require(await guard(), "右键前交易页面变化。");
            return await Bag();
        }
        await Click(GuardedBag, Locate, s => s.IsOpen && !s.OtherModalOpen && s.DiscardDialog == null &&
            !s.ShopIsOpen && !s.IsSelling && s.HoveredInstanceId == item.InstanceId, RoadhogMouseButton.Right, beforeMouseDown: beforeMouseDown);
    }
    public static void Require(bool condition, string error) { if (!condition) throw new InvalidOperationException(error); }
    public static void Check(OperationResult result) { if (!result.Success) throw new InvalidOperationException(result.Error); }
}
