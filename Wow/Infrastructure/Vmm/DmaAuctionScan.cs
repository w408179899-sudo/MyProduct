using System.Diagnostics;
using System.Drawing;
using Wow.Application.Input;
using Wow.Core.Accounts;
using Wow.Core.Input;
using Wow.Core.Diagnostics;
using Wow.Core.Paths;
using Wow.Core.Hunting;
using Wow.Core.Skills;
using Wow.Infrastructure.Input;

namespace Wow.Infrastructure.Vmm;

internal sealed partial class DmaGameSnapshotReader
{
    internal Wow.Core.Hardware.HardwareProfile ScanKeyHardware(AccountProfile account) =>
        hardware.Load().SingleOrDefault(profile => profile.Id == account.HardwareProfileId)
        ?? throw new InvalidOperationException("请先为账号绑定键鼠设备。");
}

internal sealed partial class DmaMerchantSale
{
    internal async Task<AuctionMailboxBinding> BindMailboxAsync(AccountProfile account, CancellationToken token)
    {
        var hardware = await reader.GetAvailableHardwareAsync(account, token).ConfigureAwait(false);
        return await guard.UseDmaLeaseAsync(hardware, Path.GetDirectoryName(executable)!, async ct =>
        {
            using var vmm = new WowReadOnlyVmm(hardware.DmaReadEndpoint);
            using var snapshots = WowSkillSnapshotProvider.CreateForScan(vmm, logger);
            return await DmaAuctionScan.ReadMailboxBindingAsync(snapshots, account.CharacterName, ct).ConfigureAwait(false);
        }, token).ConfigureAwait(false);
    }

    internal Task<string> ListScanBagsAsync(AccountProfile account, AuctionScanSettings rule, IProgress<string> progress,
        CancellationToken token) => WithAuctionAsync(account, progress,
            (scan, ct) => scan.ListBagsAsync(rule, account.CharacterName, ct), token);

    internal Task<string> CollectMailAsync(AccountProfile account, AuctionMailboxBinding mailbox, IProgress<string> progress,
        CancellationToken token) => WithAuctionAsync(account, progress,
            (scan, ct) => scan.CollectMailAsync(mailbox, account.CharacterName, ct), token);

    internal Task<string> ScanAsync(AccountProfile account, AuctionScanSettings rule, AuctionScanProgress progress,
        CancellationToken token)
    {
        if (!rule.OneKeyPurchase)
            return WithAuctionAsync(account, progress,
                (scan, ct) => scan.RunAsync(rule, ct, account.CharacterName, progress.Update), token);

        var hardware = reader.ScanKeyHardware(account);
        var address = hardware.KmBox;
        return guard.UseKmBoxExclusiveAsync<string>(address, async ct =>
        {
            using var input = new KmBoxNetKeyboardInput(new KmBoxNetKeyboardInputOptions
            {
                IpAddress = address.IpAddress, Port = address.Port, Mac = address.Mac
            }) { RepeatChord = true };
            using var polling = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var monitor = Task.Run(() => MonitorPluginAsync(hardware, progress, polling.Token));
            try { return await RepeatPurchaseKeyAsync(input, rule.PurchaseKey, progress, ct, rule.PurchaseIntervalMs).ConfigureAwait(false); }
            finally
            {
                polling.Cancel();
                using var release = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try { await input.ReleaseAllAsync(release.Token).ConfigureAwait(false); }
                finally { await monitor.ConfigureAwait(false); }
            }
        }, token);
    }

    private async Task MonitorPluginAsync(Wow.Core.Hardware.HardwareProfile hardware, AuctionScanProgress progress,
        CancellationToken token)
    {
        try
        {
            await guard.UseDmaLeaseAsync<bool>(hardware, Path.GetDirectoryName(executable)!, async ct =>
            {
                using var vmm = new WowReadOnlyVmm(hardware.DmaReadEndpoint);
                using var snapshots = WowSkillSnapshotProvider.CreateForScan(vmm, logger);
                await PollPluginAsync(snapshots.ReadPluginReportAsync, progress, ct).ConfigureAwait(false);
                return true;
            }, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            progress.ReportPlugin("成交统计未连接，连按继续 · " + error.Message);
        }
    }

    internal static async Task PollPluginAsync(Func<CancellationToken, Task<PluginReport>> read,
        AuctionScanProgress progress, CancellationToken token)
    {
        PluginReport? last = null;
        try
        {
            while (true)
            {
                last = await read(token).ConfigureAwait(false);
                progress.ReportPlugin(last.Stats?.Summary() ?? (last.Installed
                    ? "请打开拍卖行并在杂货采购中选择商品" : "未发现成交统计，请更新 LeatherWatch 插件并重载界面"));
                await Task.Delay(1000, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }

        // Keys have stopped. Allow one final publication for the same item, bounded independently of input cleanup.
        if (last?.Stats is not { } item) return;
        using var finish = new CancellationTokenSource(TimeSpan.FromMilliseconds(850));
        try
        {
            while (true)
            {
                var final = await read(finish.Token).ConfigureAwait(false);
                if (final.Session != last.Session || final.Stats is not { } stats || stats.ItemId != item.ItemId ||
                    stats.Requests < item.Requests || stats.Orders < item.Orders) return;
                progress.ReportPlugin(stats.Summary());
                if ((long)stats.Orders + stats.Skipped + stats.Failed + stats.Unknown >= stats.Requests) return;
                await Task.Delay(250, finish.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (finish.IsCancellationRequested) { }
    }

    // Scope Windows timer precision to active repeats. Otherwise two short delays
    // often round to two 15.6 ms scheduler ticks.
    private sealed class RepeatTimer : IDisposable
    {
        [System.Runtime.InteropServices.DllImport("winmm.dll")]
        private static extern uint timeBeginPeriod(uint period);
        [System.Runtime.InteropServices.DllImport("winmm.dll")]
        private static extern uint timeEndPeriod(uint period);

        private readonly bool active = timeBeginPeriod(1) == 0;
        public void Dispose()
        {
            if (active) timeEndPeriod(1);
        }
    }

    internal static int PurchasePeriodMs(Random random, int target = AuctionScanSettings.DefaultPeriodMs)
    {
        target = Math.Clamp(target, AuctionScanSettings.MinPeriodMs, AuctionScanSettings.MaxPeriodMs);
        while (true)
        {
            var ms = (int)Math.Round(NaturalMotion.SampleNormal(random, target, 3));
            if (Math.Abs(ms - target) <= Math.Min(7, target / 3)) return ms;
        }
    }

    internal static async Task<string> RepeatPurchaseKeyAsync(IKeyboardInput input, string key,
        AuctionScanProgress progress, CancellationToken token, int initialIntervalMs = AuctionScanSettings.DefaultPeriodMs)
    {
        if (string.IsNullOrWhiteSpace(key) || !KmBoxNetKeyboardInput.SupportsKey(key))
            throw new InvalidOperationException("请重新选择插件购买热键。");

        using var precision = new RepeatTimer();
        progress.Report($"正在连按 {key}，点击停止结束");
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var live = progress.LiveIntervalMs;
            var period = PurchasePeriodMs(Random.Shared, live > 0 ? live : initialIntervalMs);
            var hold = TimeSpan.FromMilliseconds(Math.Round(period * 0.5));
            var start = Stopwatch.GetTimestamp();
            var result = await input.PressKeyAsync(key, hold, token).ConfigureAwait(false);
            if (!result.Success) throw new InvalidOperationException(result.Error ?? "购买热键发送失败");
            progress.KeySent();
            var remaining = period - Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            await Task.Delay(Math.Max(1, (int)Math.Round(remaining)), token).ConfigureAwait(false);
        }
    }

    internal Task<AuctionMaterial[]> MaterialsAsync(AccountProfile account, AuctionScanSettings rule, IProgress<string> progress,
        CancellationToken token) => WithAuctionAsync(account, progress,
            (scan, ct) => scan.MaterialsAsync(rule, ct, account.CharacterName), token);

    private async Task<T> WithAuctionAsync<T>(AccountProfile account, IProgress<string> progress,
        Func<DmaAuctionScan, CancellationToken, Task<T>> run,
        CancellationToken token)
    {
        var hardware = await reader.GetAvailableHardwareAsync(account, token).ConfigureAwait(false);
        return await guard.UseDmaLeaseAsync(hardware, Path.GetDirectoryName(executable)!, cancellation =>
            guard.UseKmBoxExclusiveAsync(hardware.KmBox, RunAsync, cancellation), token).ConfigureAwait(false);

        async Task<T> RunAsync(CancellationToken exclusive)
        {
            using var vmm = new WowReadOnlyVmm(hardware.DmaReadEndpoint);
            using var snapshots = WowSkillSnapshotProvider.CreateForScan(vmm, logger);
            using var scope = snapshots.BeginAutomation();
            var address = hardware.KmBox;
            using var input = new KmBoxNetKeyboardInput(new KmBoxNetKeyboardInputOptions
            {
                IpAddress = address.IpAddress, Port = address.Port, Mac = address.Mac
            });
            try
            {
                async Task<HuntWorld> Approach(CleanupNpcBinding npc, HuntWorld start, CancellationToken ct)
                {
                    using var navigation = new DmaHuntNavigation(readClientDirectory, radarMaps, account.Automation.Obstacle,
                        navigationCache, logger, npcFile: npcFile) { SmoothNavigation = account.Automation.SmoothNavigation };
                    var game = new DmaHuntSession(snapshots, input, input, cameraCalibration: account.Automation.CameraCalibration,
                        useMiddleMouse: account.Automation.UseMiddleMouse, logger: logger, pointMouseMovement: account.PointMouseMovement);
                    var arrived = await ApproachNpcAsync(npc, game, navigation, start, ct,
                        taxiThreshold: null, logger, auctioneerDestination: true).ConfigureAwait(false);
                    await FaceAuctioneerAsync(npc, arrived, game, ct).ConfigureAwait(false);
                    return arrived;
                }
                async Task Collect(AuctionMailboxBinding mailbox, HuntWorld start, CancellationToken ct)
                {
                    using var navigation = new DmaHuntNavigation(readClientDirectory, radarMaps, account.Automation.Obstacle,
                        navigationCache, logger, npcFile: npcFile) { SmoothNavigation = account.Automation.SmoothNavigation };
                    var game = new DmaHuntSession(snapshots, input, input, cameraCalibration: account.Automation.CameraCalibration,
                        useMiddleMouse: account.Automation.UseMiddleMouse, logger: logger, pointMouseMovement: account.PointMouseMovement);
                    var previousMotion = input.Motion;
                    try
                    {
                        input.Motion = account.Automation.MouseMotion;
                        await game.DrainScanMailboxAsync(start, mailbox, navigation, progress, ct).ConfigureAwait(false);
                    }
                    finally { input.Motion = previousMotion; }
                }
                return await run(new(snapshots, input, input, progress, logger, Approach, Collect), exclusive).ConfigureAwait(false);
            }
            finally
            {
                using var release = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await input.ReleaseAllAsync(release.Token).ConfigureAwait(false);
            }
        }
    }
}

internal sealed class DmaAuctionScan(WowSkillSnapshotProvider snapshots, IKeyboardInput input, IInputStateReset reset, IProgress<string> progress,
    IAppLogger? logger = null, Func<CleanupNpcBinding, HuntWorld, CancellationToken, Task<HuntWorld>>? approach = null,
    Func<AuctionMailboxBinding, HuntWorld, CancellationToken, Task>? collect = null)
{
    private readonly DmaAuctionListing auction = new(snapshots, input, logger);

    internal static async Task<AuctionMailboxBinding> ReadMailboxBindingAsync(WowSkillSnapshotProvider provider,
        string? character, CancellationToken token)
    {
        var survey = await provider.ReadMailboxSurveyAsync(token);
        var session = survey.Session;
        if (!string.IsNullOrWhiteSpace(character) &&
            (await provider.ReadCharacterNameInSessionAsync(session, token))?.Name != character.Trim())
            throw new InvalidOperationException("当前角色与账号设置不一致，未绑定邮箱。");
        var position = await provider.ReadPositionInSessionAsync(session, token) ?? throw Changed();
        var box = survey.Objects.MinBy(item => PathRecordingBuffer.Distance(position.Point, item.Position));
        if (box is null || PathRecordingBuffer.Distance(position.Point, box.Position) > MailboxObject.Reach)
            throw new InvalidOperationException("请站到邮箱 4 码内，再点击绑定附近邮箱。");
        return new(session.Map, box.EntryId, box.Position);
    }

    private async Task<AuctionWindowUi> OpenAsync(CleanupNpcBinding? bound, string? character, CancellationToken token,
        Wow.Core.Skills.SkillGameSession? expected = null)
    {
        var window = expected is null ? await snapshots.ReadScanWindowAsync(token)
            : await snapshots.ReadAuctionWindowAsync(expected.Value, token) ?? throw Changed();
        var session = window.Session;
        if (expected is not null && session != expected) throw Changed();
        if (!string.IsNullOrWhiteSpace(character) &&
            (await snapshots.ReadCharacterNameInSessionAsync(session, token))?.Name != character.Trim())
            throw new InvalidOperationException("当前角色与账号设置不一致，已停止。");
        if (window.Blocked) throw Changed();
        if (!window.Window.IsEmpty) return window;
        var game = new DmaHuntSession(snapshots, input, reset);
        var world = await game.ReadWorldAsync(token);
        if (world.Session != session) throw Changed();
        if (bound is not null)
        {
            if (!bound.IsValid || !bound.CanAuction || bound.Position is not { } target || approach is null)
                throw new InvalidOperationException("请重新绑定拍卖师。");
            if (world.Position.MapId != bound.MapId) throw new InvalidOperationException("绑定的拍卖师不在当前地图。");
            if (world.Life != HuntLife.Alive || world.OnTaxi != false) throw Changed();
            progress.Report($"前往并面向拍卖师「{bound.Name}」");
            world = await approach(bound, world, token);
            if (world.Session != session || !RouteArrival.Auctioneer.Contains(world.Position.Point, target)) throw Changed();
        }
        else
        {
            var survey = await snapshots.ReadCampNpcsAsync(token);
            if (survey.Session != session) throw Changed();
            var npc = survey.Npcs.Where(n => n.Services.HasFlag(CampNpcServices.Auction) && n.MapId == session.Map)
                .MinBy(n => PathRecordingBuffer.Distance(world.Position.Point, n.Position));
            if (npc is null || PathRecordingBuffer.Distance(world.Position.Point, npc.Position) > CleanupNpcBinding.AuctionApproachReach)
                throw new InvalidOperationException("请绑定拍卖师或站到拍卖师旁边。");
            bound = new(npc.EntryId, npc.Name, npc.MapId) { Position = npc.Position, CanAuction = true };
        }
        progress.Report("打开拍卖行");
        return await auction.OpenAsync(world, bound, token);
    }

    internal async Task<AuctionMaterial[]> MaterialsAsync(AuctionScanSettings rule, CancellationToken token, string? character = null)
    {
        var window = await OpenAsync(rule.AuctionNpc, character, token);
        return await SearchAsync(window, rule.Normalize(), true, token);
    }

    internal async Task<string> ListBagsAsync(AuctionScanSettings rule, string? character, CancellationToken token)
    {
        rule = rule.Normalize();
        if (rule.Item.Length == 0) return "请先选择要上架的扫拍卖物品。";
        var window = await OpenAsync(rule.AuctionNpc, character, token);
        return (await ListSelectedAsync(window, rule, token)).Message;
    }

    private Task<(bool Complete, string Message)> ListSelectedAsync(AuctionWindowUi window,
        AuctionScanSettings rule, CancellationToken token) =>
        auction.ListAtThirdPriceAsync(window, rule, progress,
            (hit, ct) => MovePointerAsync(window.Session, hit, ct), token);

    private static readonly TimeSpan ServiceInterval = TimeSpan.FromHours(1);
    internal TimeProvider Clock { get; init; } = TimeProvider.System;
    private enum Pause { None, Hourly, Full, LowBalance }

    private sealed class ScanCycle(bool hourlyService, int itemId, TimeProvider clock, Action<AuctionScanStats>? update)
    {
        internal SkillGameSession? Session;
        internal int ItemId = itemId;
        internal AuctionScanStats Stats = new();
        internal Pause Reason;
        internal long Started = clock.GetTimestamp();
        internal bool Due => hourlyService && clock.GetElapsedTime(Started) >= ServiceInterval;
        internal void Publish(AuctionScanStats value)
        {
            Stats = value;
            update?.Invoke(value);
        }
    }

    internal async Task<string> RunAsync(AuctionScanSettings rule, CancellationToken token, string? character = null,
        Action<AuctionScanStats>? update = null)
    {
        rule = rule.Normalize();
        var automatic = rule.AuctionNpc is not null && rule.Mailbox is not null && collect is not null && approach is not null;
        if (automatic && (rule.Mailbox!.MapId != rule.AuctionNpc!.MapId || rule.Mailbox.EntryId == 0))
            return "请将邮箱和拍卖师绑定在同一张地图。";
        var cycle = new ScanCycle(automatic && rule.HourlyService, rule.ItemId, Clock, update);
        var round = 1;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            cycle.Reason = Pause.None;
            var result = await PurchaseAsync(rule, token, character, cycle);
            if (cycle.Reason == Pause.None || cycle.Session is not { } session) return result;
            if (!automatic && cycle.Reason != Pause.LowBalance) return result;
            if (rule.Mailbox is not { } mailbox || collect is null) return result + "未绑定邮箱，无法收件。";
            if (automatic && cycle.Stats.Pending > 0)
                return result + "，仍有待核实订单，已停止自动循环，请核对。";

            var reason = cycle.Reason switch
            {
                Pause.LowBalance => $"余额低于 {AuctionMaterial.Money(rule.ReserveCopper)}",
                Pause.Full => "本轮买满",
                _ => "已扫满一小时"
            };
            var target = rule with { ItemId = cycle.ItemId };
            progress.Report($"第 {round} 轮 · {reason}，准备收件");
            logger?.Info("auction.scan.service", new Dictionary<string, object?>
                { ["item"] = rule.Item, ["round"] = round, ["reason"] = reason, ["purchased"] = cycle.Stats.Purchased });
            var mail = await CollectMailAsync(mailbox, character, token, session);
            if (!automatic) return result + mail;
            token.ThrowIfCancellationRequested();
            progress.Report($"邮件已收完，返回拍卖行上架「{target.Item}」");
            var window = await OpenAsync(target.AuctionNpc, character, token, session);
            var listing = await ListSelectedAsync(window, target, token);
            if (!listing.Complete) return listing.Message;
            progress.Report(listing.Message);
            if (!await auction.TryCloseAsync(window, token, (hit, ct) => MoveAsync(window, hit, ct))) return "上架后未能确认拍卖窗口关闭，已停止循环。";
            if (cycle.Stats.Purchased >= rule.Quantity)
            {
                round++;
                cycle.Publish(new());
            }
            token.ThrowIfCancellationRequested();
            var wallet = await snapshots.ReadAuctionWalletAsync(session, token) ?? throw Changed();
            if (rule.BelowReserve(wallet.Copper))
            {
                progress.Report($"整备后余额仍低于 {AuctionMaterial.Money(rule.ReserveCopper)}，暂停购买，一小时后再次检查余额和收件");
                await Task.Delay(ServiceInterval, Clock, token);
            }
            cycle.Started = Clock.GetTimestamp();
            progress.Report($"第 {round} 轮 · 继续扫「{rule.Item}」，已买 {cycle.Stats.Purchased}/{rule.Quantity}");
        }
    }

    internal async Task<string> CollectMailAsync(AuctionMailboxBinding mailbox, string? character,
        CancellationToken token, SkillGameSession? expected = null)
    {
        var initial = expected is null ? await snapshots.ReadScanWindowAsync(token) : null;
        var session = expected ?? initial!.Session;
        if (mailbox.MapId != session.Map) return "绑定的邮箱不在当前地图。";
        if (collect is null) throw new InvalidOperationException("收件功能不可用。");
        if (!string.IsNullOrWhiteSpace(character) &&
            (await snapshots.ReadCharacterNameInSessionAsync(session, token))?.Name != character.Trim()) throw Changed();
        progress.Report("准备前往绑定邮箱收件");
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var view = initial ?? await snapshots.ReadAuctionWindowAsync(session, token) ?? throw Changed();
            initial = null;
            if (view.Blocked)
            {
                progress.Report("等待处理拍卖弹窗后继续收件");
                await Task.Delay(1000, token);
                continue;
            }
            if (view.Window.IsEmpty || await auction.TryCloseAsync(view, token)) break;
            progress.Report("等待拍卖窗口关闭后收件");
            await Task.Delay(1000, token);
        }
        var world = await snapshots.ReadWorldAsync(token);
        if (world.Session != session) throw Changed();
        await collect(mailbox, world, token);
        return "邮箱已清空，本轮结束。";
    }

    private async Task<string> PurchaseAsync(AuctionScanSettings rule, CancellationToken token, string? character,
        ScanCycle cycle)
    {
        if (rule.MaxCopper <= 0 || string.IsNullOrWhiteSpace(rule.Item)) throw new InvalidOperationException("请输入物品和最高单价。");
        var phase = "打开拍卖行";
        var restarts = 0;
        bool TimedOut(Exception error) => !token.IsCancellationRequested &&
            error is OperationCanceledException or TimeoutException or DmaAuctionListing.OpenConfirmationTimeout;
        async Task RestartDelay(Exception error)
        {
            token.ThrowIfCancellationRequested();
            restarts++;
            logger?.Warn("auction.scan.restart", new Dictionary<string, object?>
            {
                ["item"] = rule.Item, ["stage"] = phase, ["attempt"] = restarts, ["reason"] = error.Message
            });
            progress.Report($"{phase}超时，正在自动重启扫拍卖（第 {restarts} 次）");
            await Task.Delay(500, token);
        }

        string Full(string message)
        {
            cycle.Reason = Pause.Full;
            return message;
        }
        string LowBalance(SkillGameSession current)
        {
            cycle.Session = current;
            cycle.Reason = Pause.LowBalance;
            return $"背包余额低于 {AuctionMaterial.Money(rule.ReserveCopper)}，已停止扫拍卖。";
        }
        AuctionWindowUi window;
        while (true)
        {
            try
            {
                var initialCash = await snapshots.ReadScanWalletAsync(token);
                cycle.Session ??= initialCash.Session;
                if (initialCash.Session != cycle.Session) throw Changed();
                if (rule.BelowReserve(initialCash.Copper)) return LowBalance(initialCash.Session);
                window = await OpenAsync(rule.AuctionNpc, character, token, initialCash.Session);
                break;
            }
            catch (Exception error) when (TimedOut(error)) { await RestartDelay(error); }
        }
        var session = window.Session;
        Task Move(Rectangle hit, CancellationToken ct) => MoveAsync(window, hit, ct);
        Task Click(CancellationToken ct) => DmaMerchantSale.ClickAsync(input, InputMouseButton.Left, ct);
        async Task<CommodityQuote> Read(CancellationToken ct)
        {
            var ui = await snapshots.ReadCommodityAsync(session, ct);
            if (ui is null || !WowSkillSnapshotProvider.SameAuction(window, ui.View)) throw Changed();
            return ui.Quote;
        }

        var id = cycle.ItemId;
        bool Matches(CommodityQuote q) => q.Id == id && q.Name == rule.Item;
        bool Allowed(CommodityQuote q) => Matches(q) && rule.Allows(q.Name, q.Copper, q.Quantity);
        Wow.Core.Inventory.MerchantWallet? cash = null;
        var paid = cycle.Stats.Purchased;
        var pending = 0;
        long total = cycle.Stats.Spent;
        int refreshes = cycle.Stats.Refreshes, misses = cycle.Stats.Misses;
        void Publish(bool awaiting = false, long unverified = 0) =>
            cycle.Publish(new(paid, total, refreshes, misses, pending + (awaiting ? 1 : 0), unverified));
        bool Finished() => paid + (rule.RetryUncharged ? 0 : pending) >= rule.Quantity;
        string Summary() => $"{rule.Item} 已扣款 {paid}/{rule.Quantity} 件，共 {total} 铜" +
            (pending == 0 ? "" : $"，待核实 {pending} 件");
        var clock = Stopwatch.StartNew();
        void Log(string action, long copper) => logger?.Info(action, new Dictionary<string, object?>
        {
            ["itemId"] = id, ["item"] = rule.Item, ["quantity"] = 1, ["maxCopper"] = rule.MaxCopper,
            ["copper"] = copper, ["elapsedMs"] = clock.ElapsedMilliseconds
        });
        long? outstanding = null;
        var confirmationAge = new Stopwatch();
        var reopen = false;
        while (true)
        {
            try
            {
                token.ThrowIfCancellationRequested();
                if (reopen)
                {
                    if (outstanding.HasValue)
                    {
                        var remaining = TimeSpan.FromSeconds(rule.TimeoutSeconds) - confirmationAge.Elapsed;
                        if (remaining > TimeSpan.Zero) await Task.Delay(remaining, token);
                    }
                    phase = "关闭拍卖行";
                    if (!await auction.TryCloseAsync(window, token, Move))
                    {
                        var view = await snapshots.ReadAuctionWindowAsync(session, token);
                        if (view is null || view.Blocked) throw Changed();
                        throw new TimeoutException("未确认窗口关闭");
                    }
                    phase = "重开拍卖行";
                    window = await OpenAsync(rule.AuctionNpc, character, token, session);
                }
                phase = "定位商品";
                var initial = await Read(token);
                if (initial.Dialog || initial.Processing) throw Changed();
                var onTarget = !reopen && initial.Id != 0 && initial.Name == rule.Item &&
                    (rule.ItemId == 0 || initial.Id == rule.ItemId);
                var selected = onTarget ? initial.Id : await BrowseAsync(window, rule, token);
                if (id > 0 && selected != id) throw Changed();
                id = cycle.ItemId = selected;
                phase = "核对余额";
                var wallet = await snapshots.ReadAuctionWalletAsync(session, token) ?? throw Changed();
                if (outstanding is long quote && cash is not null)
                {
                    if (wallet.Copper == cash.Copper)
                    {
                        pending++;
                        Log(rule.RetryUncharged ? "auction.scan.retry_uncharged" : "auction.scan.reserve_pending", quote);
                    }
                    else
                    {
                        if (wallet.Copper > cash.Copper || cash.Copper - wallet.Copper > (ulong)quote)
                            return "重启后余额异常，成交未核实，请核对余额和邮件。";
                        var verified = await snapshots.ReadAuctionWalletAsync(session, token) ?? throw Changed();
                        if (verified.Copper != wallet.Copper) return "重启后两次余额不一致，成交未核实。";
                        var debit = (long)(cash.Copper - wallet.Copper);
                        paid++;
                        total += debit;
                        Log("auction.scan.debited", debit);
                    }
                    outstanding = null;
                    Publish();
                    if (rule.BelowReserve(wallet.Copper)) return LowBalance(session) + Summary();
                    if (Finished()) return Full(Summary());
                }
                else if (cash is not null && wallet.Copper != cash.Copper)
                    return "重启期间余额变化，请核对余额和邮件。" + Summary();
                cash = wallet;
                if (rule.BelowReserve(cash.Copper)) return LowBalance(session) + Summary();
                clock.Restart();
                return await ScanUntilTimeoutAsync();
            }
            catch (Exception error) when (TimedOut(error))
            {
                reopen = true;
                await RestartDelay(error);
            }
        }

        async Task<string> ScanUntilTimeoutAsync()
        {
            CommodityQuote? followUp = null;
            ulong previousResults = 0;
            bool CanChain(CommodityQuote q) => !q.Dialog && !q.Processing && Allowed(q) &&
                !q.Buy.IsEmpty && q.Results != 0 && q.Results != previousResults;
            var afterRejection = false;
            while (true)
            {
                phase = "核对余额";
                var current = await snapshots.ReadAuctionWalletAsync(session, token) ?? throw Changed();
                if (rule.BelowReserve(current.Copper)) return LowBalance(session) + Summary();
                if (current.Copper != cash.Copper) return "扫描期间余额变化，请核对余额和邮件。" + Summary();
                if (cycle.Due)
                {
                    cycle.Reason = Pause.Hourly;
                    return Summary();
                }
                phase = "刷新商品详情";
                var before = followUp ?? await Read(token);
                var direct = followUp.HasValue || afterRejection && CanChain(before);
                followUp = null;
                if (before.Id != 0 && (!Matches(before) || before.Dialog)) throw Changed();
                var baselineResults = previousResults;
                var aim = before.Buy;
                if (!direct)
                {
                    if (before.Refresh.IsEmpty || before.Results == 0)
                    {
                        if (clock.Elapsed > TimeSpan.FromSeconds(10)) throw new TimeoutException("商品详情未就绪");
                        await Task.Delay(60, token);
                        continue;
                    }
                    if (before.Quantity != 1) throw new InvalidOperationException("请将购买数量设为 1。");
                    await Move(before.Refresh, token);
                    if (await snapshots.ClickCommodityAsync(window, before.Refresh, q =>
                        {
                            // The automatic update can arrive while moving to Refresh.
                            if (afterRejection && CanChain(q)) return false;
                            baselineResults = q.Results;
                            aim = q.Buy;
                            return Matches(q) && q.Refresh == before.Refresh && q.Quantity == 1 && !q.Dialog;
                        }, Click, token) is null) continue;
                    refreshes++;
                    Publish();
                    if (Finished()) return Summary() + "，已重开并刷新，待核实订单不重发";
                }
                afterRejection = false;
                clock.Restart();
                var origin = direct ? "自动更新" : "刷新";
                if (!aim.IsEmpty) await Move(aim, token);
                bool Updated(CommodityQuote q) => Matches(q) && !q.Dialog && !q.Processing && q.Results != 0 &&
                    q.Results != baselineResults && q.Copper > 0;
                var clicked = false;
                var matchedAt = TimeSpan.Zero;
                long offer = 0;
                phase = "等待刷新报价";
                using (var wait = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    wait.CancelAfter(TimeSpan.FromSeconds(5));
                    while (true)
                    {
                        CommodityQuote? observed = null;
                        if (!aim.IsEmpty)
                        {
                            clicked = await snapshots.ClickCommodityAsync(window, aim, q =>
                            {
                                observed = q;
                                return Updated(q) && q.Buy == aim && Allowed(q) && cash.Copper >= (ulong)q.Copper;
                            }, async ct =>
                            {
                                matchedAt = clock.Elapsed;
                                await Click(ct);
                            }, wait.Token) is not null;
                        }
                        var fresh = observed ?? await Read(wait.Token);
                        if (fresh.Dialog || fresh.Id != 0 && !Matches(fresh)) throw Changed();
                        if (!Updated(fresh))
                        {
                            if (direct) break;
                            continue;
                        }
                        if (clicked) previousResults = fresh.Results;
                        progress.Report($"{rule.Item}  {fresh.Copper} 铜，已买 {paid}/{rule.Quantity}，待核实 {pending}");
                        offer = fresh.Copper;
                        if (clicked || !Allowed(fresh) || fresh.Buy.IsEmpty) break;
                        if (cash.Copper < (ulong)fresh.Copper) return "余额不足";
                        aim = fresh.Buy;
                        await Move(aim, wait.Token);
                    }
                }
                if (!clicked) continue;
                phase = "等待购买确认框";
                Log("auction.scan.buy", offer);
                progress.Report($"已点购买，{origin}后 {clock.ElapsedMilliseconds} ms");
                using var quoteTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                quoteTimeout.CancelAfter(TimeSpan.FromSeconds(8));
                var ct = quoteTimeout.Token;
                // This sample is only a pointer destination while awaiting the quote. A click must
                // still land inside the actual enabled BuyNowButton in the verified publication.
                if (window.Cursor.Bounds == new Rectangle(0, 0, 1280, 720) &&
                    window.Window == new Rectangle(34, 84, 750, 505) && aim == new Rectangle(312, 421, 184, 21))
                    // Inside both observed BuyNowButton and OkayButton. The actual control is checked on dispatch.
                    await Move(new Rectangle(358, 300, 40, 12), ct);
                CommodityQuote? previousDialog = null;
                void ObserveDialog(CommodityQuote q)
                {
                    if (!q.Dialog || previousDialog == q) return;
                    previousDialog = q;
                    progress.Report($"{origin}后 {clock.ElapsedMilliseconds} ms，报价={q.Copper} 确认={q.Confirm} 提示={q.Notice} 转圈={q.Processing} 文案={q.Message}");
                }
                var submitted = false;
                var pendingAtStart = pending;
                var paidAtStart = paid;
                CommodityQuote dialog = default;
                var stage = "点击确认";
                var balanceBefore = cash.Copper;
                ulong? observedCash = null;
                string Stop(string reason)
                {
                    var awaiting = paid == paidAtStart && pending == pendingAtStart;
                    var debit = observedCash is ulong balance && balance < cash.Copper
                        ? (long)Math.Min((ulong)long.MaxValue, cash.Copper - balance) : 0;
                    Publish(awaiting, awaiting ? debit : 0);
                    logger?.Warn("auction.scan.stopped", new Dictionary<string, object?>
                    {
                        ["itemId"] = id, ["item"] = rule.Item, ["reason"] = reason, ["stage"] = stage,
                        ["quotedCopper"] = dialog.Copper, ["balanceBefore"] = balanceBefore, ["balanceAfter"] = observedCash,
                        ["paid"] = paid, ["pending"] = pending + (awaiting ? 1 : 0), ["retryUncharged"] = rule.RetryUncharged
                    });
                    return awaiting ? $"{stage}：{reason}，成交未核实，请核对余额和邮件。" : $"{stage}：{reason}。{Summary()}";
                }
                try
                {
                    var dismissed = false;
                    while (true)
                    {
                        CursorSnapshot? dialogCursor = null;
                        var noticeAt = clock.ElapsedMilliseconds;
                        var sent = await snapshots.TryCommodityDialogAsync(window, ui =>
                        {
                            dialogCursor = ui.View.Cursor;
                            dialog = ui.Quote;
                            noticeAt = clock.ElapsedMilliseconds;
                            return dialog.Notice.IsEmpty ? Allowed(dialog) : Matches(dialog) && dialog.Confirm.IsEmpty;
                        }, cancellation =>
                        {
                            submitted = dialog.Notice.IsEmpty;
                            if (submitted) confirmationAge.Restart();
                            return Click(cancellation);
                        }, ct);
                        ObserveDialog(dialog);
                        if (sent is not null && submitted) break;
                        if (dialog.Id != 0 && !Matches(dialog)) return "弹窗商品不符合，未确认";
                        if (!dialog.Dialog) continue;
                        var notice = !dialog.Notice.IsEmpty;
                        if (notice || !dialog.Confirm.IsEmpty && !Allowed(dialog))
                        {
                            var hit = notice ? dialog.Notice : dialog.Cancel;
                            if (hit.IsEmpty) return "弹窗商品、数量或价格不符合，未确认";
                            if (sent is null)
                            {
                                await MoveAsync(window, hit, ct, observed: dialogCursor);
                                if (await snapshots.ClickCommodityAsync(window, hit, q => Matches(q) && q.Dialog &&
                                    (notice ? q.Notice == hit && q.Confirm.IsEmpty : q.Cancel == hit && !Allowed(q)),
                                    Click, ct) is null) continue;
                            }
                            if (notice && dialog.Rejected)
                            {
                                afterRejection = true;
                                misses++;
                                Publish();
                            }
                            if (notice) progress.Report($"发现提示到点击完成 {clock.ElapsedMilliseconds - noticeAt} ms");
                            while ((await Read(ct)).Dialog) await Task.Delay(10, ct);
                            progress.Report(notice ? "已关闭购买提示，重新检查报价" : "报价变化，已取消并继续刷新");
                            dismissed = true;
                            break;
                        }
                        if (!dialog.Confirm.IsEmpty) await Move(dialog.Confirm, ct);
                    }
                    if (dismissed) continue;
                    stage = "核对扣款";
                    Publish(awaiting: true);
                    var elapsed = clock.ElapsedMilliseconds;
                    var matchMs = (long)(clock.Elapsed - matchedAt).TotalMilliseconds;
                    progress.Report($"命中到确认 {matchMs} ms");
                    Log("auction.scan.submitted", dialog.Copper);
                    progress.Report($"已确认，{origin}后 {elapsed} ms，正在核对余额");
                    using var check = CancellationTokenSource.CreateLinkedTokenSource(token);
                    check.CancelAfter(TimeSpan.FromSeconds(rule.TimeoutSeconds + 5));
                    var processing = new Stopwatch();
                    var sinceConfirm = Stopwatch.StartNew();
                    var priorityUntil = elapsed + 500;
                    var reportedProcessing = false;
                    var closePrepared = false;
                    var limit = TimeSpan.FromSeconds(rule.TimeoutSeconds);
                    while (true)
                    {
                        AuctionQuoteUi? status = null;
                        long noticeAt = 0;
                        bool Failure(CommodityQuote q) => Matches(q) && q.Dialog && q.Rejected &&
                            !q.Notice.IsEmpty && q.Confirm.IsEmpty;
                        var clickedNotice = await snapshots.TryCommodityDialogAsync(window, ui =>
                        {
                            status = ui;
                            noticeAt = clock.ElapsedMilliseconds;
                            return Failure(ui.Quote);
                        }, Click, check.Token);
                        var reply = status?.Quote ?? default;
                        ObserveDialog(reply);
                        var rejected = Failure(reply);
                        if (rejected)
                        {
                            if (clickedNotice is null)
                            {
                                await MoveAsync(window, reply.Notice, check.Token, observed: status?.View.Cursor);
                                if (await snapshots.ClickCommodityAsync(window, reply.Notice,
                                    q => Failure(q) && q.Notice == reply.Notice, Click, check.Token) is null) continue;
                            }
                            progress.Report($"发现失败提示到点击完成 {clock.ElapsedMilliseconds - noticeAt} ms");
                            while ((await Read(check.Token)).Dialog) await Task.Delay(10, check.Token);
                        }
                        else if (reply.Dialog && clock.ElapsedMilliseconds < priorityUntil)
                        {
                            // Keep sampling the short-lived notice without a wallet read or polling delay.
                            if (Matches(reply) && reply.Processing) processing.Start();
                            else processing.Reset();
                            continue;
                        }
                        if (status is null) return Stop("角色会话或拍卖窗口已变化");
                        if (reply.Id != 0 && !Matches(reply)) return Stop("当前商品已变化");
                        var after = await snapshots.ReadAuctionWalletAsync(session, check.Token);
                        if (after is null) return Stop("无法读取同一角色的余额");
                        observedCash = after.Copper;

                        if (!reply.Processing) processing.Reset();
                        else if (!processing.IsRunning) processing.Start();
                        var remaining = limit - (reply.Processing ? processing.Elapsed : sinceConfirm.Elapsed);
                        var canRecover = Matches(reply) && (reply.Processing || !reply.Dialog);
                        if (!rejected && after.Copper == cash.Copper && canRecover && remaining <= TimeSpan.Zero)
                        {
                            stage = "超时复核";
                            check.CancelAfter(Timeout.InfiniteTimeSpan);
                            progress.Report("确认后未见扣款，重开拍卖行复核");
                            Log(reply.Processing ? "auction.scan.processing_timeout" : "auction.scan.receipt_timeout", dialog.Copper);
                            after = await snapshots.ReadAuctionWalletAsync(session, token);
                            if (after is null) return Stop("无法复核角色余额");
                            observedCash = after.Copper;
                            if (after.Copper == cash.Copper)
                            {
                                stage = "关闭拍卖行";
                                if (!await auction.TryCloseAsync(window, token, Move)) throw new TimeoutException("未确认窗口关闭");
                                stage = "重开拍卖行";
                                window = await OpenAsync(rule.AuctionNpc, character, token, session);
                                stage = "重新定位商品";
                                if (await BrowseAsync(window, rule, token) != id) return Stop("商品编号变化");
                                check.CancelAfter(TimeSpan.FromSeconds(5));
                                reply = await Read(check.Token);
                                while (reply.Id == 0 && !reply.Dialog)
                                {
                                    await Task.Delay(40, check.Token);
                                    reply = await Read(check.Token);
                                }
                                if (!Matches(reply) || reply.Dialog) return Stop("未回到原商品详情");
                                stage = "重开后核对扣款";
                                after = await snapshots.ReadAuctionWalletAsync(session, check.Token);
                                if (after is null) return Stop("无法读取同一角色的余额");
                                observedCash = after.Copper;
                                if (after.Copper == cash.Copper)
                                {
                                    pending++;
                                    Publish();
                                    Log(rule.RetryUncharged ? "auction.scan.retry_uncharged" : "auction.scan.reserve_pending", dialog.Copper);
                                    progress.Report(rule.RetryUncharged ? "重开后未扣款，继续补买" : "重开后未扣款，保留一个待核实名额");
                                    clock.Restart();
                                    break;
                                }
                            }
                            check.CancelAfter(TimeSpan.FromSeconds(5));
                        }
                        if (after.Copper != cash.Copper)
                        {
                            if (after.Copper > cash.Copper) return Stop("余额增加，无法判断实际扣款");
                            var difference = cash.Copper - after.Copper;
                            if (difference > (ulong)dialog.Copper) return Stop($"扣款 {difference} 铜超过确认价 {dialog.Copper} 铜");
                            stage = "复核实际扣款";
                            var verified = await snapshots.ReadAuctionWalletAsync(session, check.Token);
                            if (verified is null) return Stop("无法复核同一角色的余额");
                            observedCash = verified.Copper;
                            if (verified.Copper != after.Copper) return Stop($"两次余额不一致，首次为 {after.Copper} 铜");
                            var debit = (long)difference;
                            Log("auction.scan.debited", debit);
                            paid++;
                            total += debit;
                            cash = verified;
                            stage = "成交后等待商品详情";
                            Publish();
                            var receipt = $"{rule.Item} × 1 已扣款 {debit} 铜，{origin}至确认 {elapsed} ms，命中至确认 {matchMs} ms";
                            if (rule.BelowReserve(cash.Copper)) return LowBalance(session) + Summary();
                            if (rule.Quantity == 1 && pending == 0) return Full(receipt);
                            progress.Report(receipt);
                            Log("auction.scan.progress", total);
                            if (Finished()) return Full(Summary());
                            using var settle = CancellationTokenSource.CreateLinkedTokenSource(token);
                            settle.CancelAfter(TimeSpan.FromSeconds(10));
                            // The first post-confirmation publication may already contain the next quote.
                            var next = reply;
                            if (!CanChain(next))
                            {
                                do
                                {
                                    next = await Read(settle.Token);
                                    if (CanChain(next) || Matches(next) && !next.Dialog && next.Quantity == 1 && !next.Refresh.IsEmpty)
                                        break;
                                    await Task.Delay(40, settle.Token);
                                } while (true);
                            }
                            if (CanChain(next)) followUp = next;
                            clock.Restart();
                            break;
                        }

                        if (rejected)
                        {
                            misses++;
                            Publish();
                            Log("auction.scan.rejected", dialog.Copper);
                            afterRejection = true;
                            progress.Report("购买失败且未扣款，重新检查报价");
                            break;
                        }
                        if (!canRecover) closePrepared = false;
                        if (!closePrepared && canRecover && remaining > TimeSpan.Zero && remaining.TotalMilliseconds <= 500)
                        {
                            closePrepared = true;
                            var close = await snapshots.ReadAuctionCloseAsync(session, check.Token);
                            if (close is { HasDraft: false, Button.IsEmpty: false } &&
                                WowSkillSnapshotProvider.SameAuction(window, close.View))
                                await Move(close.Button, check.Token);
                            continue;
                        }
                        if (reply.Processing && !reportedProcessing)
                        {
                            progress.Report("拍卖行正在处理，等待扣款或明确的失败提示");
                            reportedProcessing = true;
                        }
                        var pollMs = sinceConfirm.ElapsedMilliseconds < 1500 ? 10 : 40;
                        await Task.Delay(remaining > TimeSpan.Zero ? Math.Clamp((int)remaining.TotalMilliseconds, 1, pollMs) : pollMs, check.Token);
                    }
                }
                catch (Exception error) when (submitted && TimedOut(error))
                {
                    phase = stage;
                    if (paid == paidAtStart && pending == pendingAtStart)
                    {
                        outstanding = dialog.Copper;
                        Publish(awaiting: true);
                    }
                    throw;
                }
                catch (Exception error) when (submitted)
                {
                    logger?.Error("auction.scan.unconfirmed", error);
                    return Stop(error is OperationCanceledException
                        ? token.IsCancellationRequested ? "收到停止请求" : "等待回执超时"
                        : error.Message);
                }
            }
        }
    }

    private async Task<int> BrowseAsync(AuctionWindowUi window, AuctionScanSettings rule, CancellationToken token) =>
        (await SearchAsync(window, rule, false, token)).Single().Id;

    private async Task<AuctionMaterial[]> SearchAsync(AuctionWindowUi window, AuctionScanSettings rule, bool collect,
        CancellationToken token)
    {
        Task Click(CancellationToken ct) => DmaMerchantSale.ClickAsync(input, InputMouseButton.Left, ct);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        var ct = timeout.Token;
        var mode = collect ? BrowseMode.Catalog : rule.ItemId > 0 ? BrowseMode.Ids : BrowseMode.Names;
        async Task<AuctionBrowseUi> Read(bool items = false)
        {
            var ui = await snapshots.ReadBrowseAsync(window.Session, ct, items ? mode : BrowseMode.Controls);
            return ui is not null && WowSkillSnapshotProvider.SameAuction(window, ui.View) ? ui : throw Changed();
        }
        async Task Select(Rectangle hit, Func<AuctionBrowseUi, bool> check, bool items = false, bool tab = false)
        {
            await MoveAsync(window, hit, ct, tab);
            if (await snapshots.ClickBrowseAsync(window, hit, check, Click, ct, items ? mode : BrowseMode.Controls) is null) throw Changed();
        }
        var controls = await Read();
        if (!controls.Back.IsEmpty)
        {
            await Select(controls.Back, ui => ui.Back == controls.Back, tab: true);
            while ((controls = await Read()).Categories.Length == 0) await Task.Delay(50, ct);
        }
        if (rule.Subcategory.Length == 0 && controls.Categories.Count(x => x.Selected) > 1)
        {
            var parent = controls.Categories.Single(x => x.Name == rule.Category);
            await Select(parent.Hit, ui => ui.Categories.Contains(parent));
            while ((await Read()).Categories.Count(x => x.Selected) > 1) await Task.Delay(50, ct);
        }
        foreach (var category in new[] { rule.Category, rule.Subcategory })
        {
            if (category.Length == 0) continue;
            var row = (await Read()).Categories.SingleOrDefault(x => x.Name == category)
                ?? throw new InvalidOperationException($"未找到分类 {category}");
            if (row.Selected) continue;
            progress.Report($"选择 {category}");
            await Select(row.Hit, ui => ui.Categories.Contains(row));
            while (!(await Read()).Categories.Any(x => x.Name == category && x.Selected)) await Task.Delay(30, ct);
        }
        progress.Report($"搜索 {(collect ? rule.Category + " " + rule.Subcategory : rule.Item)}");
        var previous = (await snapshots.ReadAuctionScrollAsync(window.Session, ct) ?? throw Changed()).Results;
        async Task Search()
        {
            var search = (await Read()).Search;
            if (search.IsEmpty) throw new InvalidOperationException("请先进入拍卖行购买页。");
            await Select(search, ui => ui.Search == search &&
                new[] { rule.Category, rule.Subcategory }.All(name => name.Length == 0 ||
                    ui.Categories.Any(row => row.Name == name && row.Selected)));
        }
        await Search();
        var attempts = 1;
        var waiting = Stopwatch.StartNew();
        var found = new Dictionary<int, AuctionMaterial>();
        var lastFirst = -1;
        var stationary = 0;
        var needTop = true;
        var stride = 8;
        ulong generation = 0;
        while (true)
        {
            var page = await Read(items: true);
            if ((page.Results == previous && previous != 0) || page.Items.Length == 0)
            {
                if (waiting.Elapsed >= TimeSpan.FromSeconds(4))
                {
                    if (attempts >= 3 || generation != 0)
                        throw new TimeoutException("没有新结果，请检查游戏搜索框与过滤条件。");
                    progress.Report($"重新搜索（{++attempts}/3）");
                    await Search();
                    waiting.Restart();
                }
                await Task.Delay(100, ct);
                continue;
            }
            waiting.Restart();
            if (generation != page.Results)
            {
                found.Clear();
                generation = page.Results;
                lastFirst = -1;
                needTop = true;
            }
            var rows = page.Items;
            if (needTop && page.First <= 1) needTop = false;
            var gap = !needTop && lastFirst > 0 && page.First > lastFirst &&
                !rows.Any(row => found.ContainsKey(row.Id));
            if (gap) stride = Math.Max(1, stride / 2);
            var rewind = needTop || gap;
            if (!collect && !rewind)
            {
                var match = rows.SingleOrDefault(x => mode == BrowseMode.Ids ? x.Id == rule.ItemId : x.Name == rule.Item);
                if (match is not null)
                {
                    await Select(match.Hit, ui => ui.Items.Contains(match), items: true);
                    return [Material(match)];
                }
            }
            if (!rewind)
                foreach (var row in rows) found[row.Id] = Material(row);
            progress.Report($"已读取 {found.Count} / {page.Total} 种材料");
            if (page.Total > 0 && found.Count == page.Total)
            {
                if (!collect) throw new InvalidOperationException($"当前分类没有在售的{rule.Item}。");
                return found.Values.OrderBy(x => x.Copper).ThenBy(x => x.Name).ToArray();
            }
            stationary = page.First == lastFirst ? stationary + 1 : 0;
            if (stationary >= 3)
                throw new InvalidOperationException($"列表未完整读取（{found.Count}/{page.Total}），请重新刷新。");
            lastFirst = page.First;
            var middle = rows[rows.Length / 2];
            await MoveAsync(window, middle.Hit, ct);
            if (await snapshots.ScrollAuctionAsync(page, middle.Hit, mode,
                async cancellation =>
                {
                    var steps = Math.Min(stride, Math.Max(1, (rows.Length - 3) / 2));
                    for (var i = 0; i < steps; i++)
                    {
                        if (i > 0) await Task.Delay(InputTiming.AuctionWheelGap(), cancellation);
                        var wheel = await input.ScrollMouseAsync(rewind ? 1 : -1, cancellation);
                        if (!wheel.Success) throw new InvalidOperationException(wheel.Error);
                    }
                }, ct) is null) throw Changed();
            await Task.Delay(InputTiming.AuctionScrollSettle(), ct);
        }

        static AuctionMaterial Material(ScanRow row) => new(row.Id, row.Name, row.Copper, row.Available);
    }

    internal async Task MoveAsync(AuctionWindowUi window, Rectangle hit, CancellationToken token, bool tab = false, CursorSnapshot? observed = null)
    {
        if (!(window.Window.Contains(hit) || tab && window.Window.IntersectsWith(hit))) throw Changed();
        await MovePointerAsync(window.Session, hit, token, observed);
    }

    // Bag slots can be outside the auction panel. Their bounds come from the verified inventory view.
    private async Task MovePointerAsync(SkillGameSession session, Rectangle hit, CancellationToken token,
        CursorSnapshot? observed = null)
    {
        if (hit.Width < 6 || hit.Height < 6) throw Changed();
        var target = Rectangle.Inflate(hit, -2, -2);
        async Task<CursorSnapshot> Pointer(CancellationToken ct) =>
            (await snapshots.ReadPointerInSessionAsync(session, ct))?.Cursor ?? throw Changed();
        var cursor = observed ?? await Pointer(token);
        if (target.Contains(cursor.Position)) return;
        if (!cursor.Bounds.Contains(hit) || !cursor.Bounds.Contains(cursor.Position)) throw Changed();
        // A single timed move avoids waiting for pointer feedback after every 70 pixels.
        // The endpoint can drift with mouse acceleration. Only the published cursor authorizes a click.
        if (input is ITimedMouseCurveInput timed)
        {
            var dx = hit.Left + hit.Width / 2 - cursor.Position.X;
            var dy = hit.Top + hit.Height / 2 - cursor.Position.Y;
            var duration = Math.Clamp((int)(Math.Sqrt(dx * dx + dy * dy) / 5.35), 20, 160);
            var move = await timed.MoveMouseCurveAsync(new(dx, dy), new(dx / 3, dy / 3),
                new(dx * 2 / 3, dy * 2 / 3), duration, token);
            if (!move.Success) throw new InvalidOperationException(move.Error);
            var timer = Stopwatch.StartNew();
            do
            {
                var point = await Pointer(token);
                if (target.Contains(point.Position)) return;
                await Task.Delay(8, token);
            } while (timer.ElapsedMilliseconds < 55);
        }
        await new FeedbackMouseMover(input, Pointer).MoveIntoAsync(target, TimeSpan.FromSeconds(3), token);
    }

    private static InvalidOperationException Changed() => new("拍卖窗口、商品或角色已变化，请返回购买列表后重试。");
}
