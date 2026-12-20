using Wow.Application.Accounts;
using Wow.Application.Hunting;
using Wow.Core.Hunting;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Localization;
using Wow.Desktop.Accounts;

namespace Wow.Tests;

internal static partial class HuntTests
{
    internal static async Task ActivityChangesAsync()
    {
        var clock = new Clock();
        var tracker = new WorkerActivityTracker(clock);
        var target = FreeMonster("测试目标", 15, 9);
        var game = FreeGame(target);
        var bot = new HuntController(Settings with { Mode = HuntMode.Free }, game, NoOpAppLogger.Instance,
            [], [], clock, new FakeHuntNavigation(), reportActivity: tracker.Report);
        await bot.TickAsync(default);
        Check(tracker.Current?.Name == "选择目标", "选怪期间应显示选择目标。");
        ConfirmTarget(game, target);
        clock.Advance(500);
        await bot.TickAsync(default);
        Check(tracker.Current?.Name == "战斗中", "选中目标并施法后应显示战斗。");
        game.World = game.World with { OnTaxi = true };
        await bot.TickAsync(default);
        Check(tracker.Current?.Name == "乘坐飞机", "飞行阶段应覆盖上一个动作。");
    }

    internal static void ActivityDisplay()
    {
        var clock = new Clock();
        var tracker = new WorkerActivityTracker(clock);
        tracker.Report("选择目标");
        var first = tracker.Current!;
        clock.Advance(65000);
        tracker.Report("选择目标");
        Check(ReferenceEquals(first, tracker.Current), "同一动作重复上报不重新计时。");
        var worker = new AccountWorkerView("后台运行中", Active: true, Activity: first);
        string Format() => AccountManagerForm.FormatActivity(worker, clock.GetUtcNow());
        var language = UiText.Language;
        try
        {
            UiText.Language = UiText.Chinese;
            Check(Format() == "选择目标 01:05", "显示当前动作及持续时间。");
            tracker.Report("战斗中");
            worker = worker with { Activity = tracker.Current };
            Check(Format() == "战斗中 00:00", "切换动作后从零计时。");
            Check(AccountManagerForm.FormatActivity(worker, first.Since) == "战斗中 00:00", "不能显示负时间。");
            clock.Advance(3600000);
            Check(Format() == "战斗中 01:00:00", "长动作应包含小时。");
            worker = worker with { Activity = null };
            Check(Format() == "后台运行中", "旧后台没有动作时显示原状态。");
            worker = new("未运行", Activity: first);
            Check(Format() == "未运行", "停止后不显示旧动作。");
            worker = new("30分钟内死亡2次，已停止", Activity: first);
            Check(Format() == worker.Status, "连续死亡停机后显示原因。");
            UiText.Language = UiText.English;
            Check(Format() == "Stopped (2 deaths/30m)", "连续死亡停机原因支持英文。");
            foreach (var state in Enum.GetValues<HuntState>())
            {
                var label = HuntController.ActivityName(state);
                Check(label != "后台运行中" && UiText.Get(label) != label, $"缺少动作或英文翻译 {state}");
            }
            worker = new("后台运行中", Active: true, Activity: first);
            Check(Format() == "Select Target 01:01:05", "动作支持切换语言。");
        }
        finally { UiText.Language = language; }
    }
}
