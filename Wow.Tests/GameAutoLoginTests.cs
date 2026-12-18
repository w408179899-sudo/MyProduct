using System.Drawing;
using Vmmsharp;
using Wow.Application.Accounts;
using Wow.Core.Diagnostics;
using Wow.Infrastructure.Vmm;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Wow.Tests;

internal static class GameAutoLoginTests
{
    internal static void DesktopSymbolsFollowCurrentModule()
    {
        var module = new VmmProcess.ModuleEntry { vaBase = 0x10000000, cbImageSize = 0x2D8000 };
        var desktop = Guid.Parse("72012522-5718-4899-4b73-ae5c3ad2407f");
        Require(WowLoginWindows.OfflineSymbols(desktop, 1, module.cbImageSize) == new SessionSymbolRvas(0x254C60, 0x252E30, 0x24FBE8));
        Require(WowLoginWindows.OfflineSymbols(desktop, 2, module.cbImageSize) is null);
        Require(WowLoginWindows.OfflineSymbols(Guid.Empty, 1, module.cbImageSize) is null);
        var symbols = new Dictionary<string, ulong>
        {
            ["gptiForeground"] = module.vaBase + 0x250000,
            ["gptCursorAsync"] = module.vaBase + 0x251000,
            ["gpqForeground"] = module.vaBase + 0x252000
        };
        SessionSymbolRvas? Resolve() => WowLoginWindows.TryResolveSymbols(module, name => symbols[name]);
        Require(Resolve() == new SessionSymbolRvas(0x250000, 0x251000, 0x252000));
        foreach (var invalid in new ulong[] { 0, module.vaBase - 8, module.vaBase + module.cbImageSize - 4,
                     symbols["gptiForeground"], module.vaBase + 3 })
        {
            symbols["gpqForeground"] = invalid;
            Require(Resolve() is null);
        }
    }

    internal static async Task MissingDesktopSymbolsRetriesAsync()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var scope = 0;
        var published = 0;
        using var channel = new WowDesktopSnapshotChannel<int, GameLoginSnapshot>(
            "login.ui", () => scope, (current, _, _) =>
            {
                if (current == 0)
                {
                    scope = 1;
                    WowLoginWindows.ReadCachedSymbols(Guid.Empty, 1, 0x2D8000);
                }
                return Task.FromResult(new GameLoginSnapshot(LoginStage.InWorld));
            }, NoOpAppLogger.Instance, _ => published++);
        Require((await channel.ReadAsync(limit.Token)).Stage == LoginStage.InWorld && published == 1);
        scope = 0;
        Require(!await channel.VerifyAsync(_ => true, limit.Token) && published == 1);
    }

    internal static async Task MissingDesktopProcessRetriesAsync()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var attempts = 0;
        using var channel = new WowDesktopSnapshotChannel<int, GameLoginSnapshot>(
            "login.ui", () => 1, (_, _, _) =>
            {
                if (++attempts == 1) WowLoginWindows.RequireProcess(null);
                return Task.FromResult(new GameLoginSnapshot(LoginStage.Launcher));
            }, NoOpAppLogger.Instance);
        Require((await channel.ReadAsync(limit.Token)).Stage == LoginStage.Launcher && attempts == 2);
        attempts = 0;
        Require(!await channel.VerifyAsync(_ => true, limit.Token));
    }

    internal static async Task MultipleDesktopWindowsAsync()
    {
        var generation = Guid.NewGuid();
        var first = new LoginWindow(41, 0x96000000, WowLoginWindows.DesktopBounds, "");
        var second = first with { Handle = 42, Title = "Program Manager" };
        var bar = first with { Handle = 43, Client = new(0, 680, 1280, 40) };
        GameLoginSnapshot Resolve(LoginWindow? active) => WowLoginSnapshotProvider.ResolveDesktop(
            generation, new(4012, 20, 30), [first, second], () => active).Decision("路");
        var selected = Resolve(second);
        Require(selected.Action == LoginAction.OpenBattleNet && selected.Identity == 42 && selected.DesktopCandidates == 2);
        Require(Resolve(first).Identity == 41 && Resolve(first).Action == LoginAction.OpenBattleNet);
        Require(Resolve(bar).Action == LoginAction.ShowDesktop);
        foreach (var other in new LoginWindow?[] { null, first with { Handle = 99 }, second with { Title = "" },
                     second with { Style = 0 }, second with { Client = new(0, 0, 100, 100) } })
            Require(Resolve(other) is { Action: LoginAction.None, Detail: not null });
        Require(WowLoginSnapshotProvider.ResolveDesktop(generation, new(4012, 20, 30), [first],
            () => throw new InvalidOperationException()).Decision("路").Identity == 41);
        var game = new Session(Resolve(bar), Resolve(null), selected, selected,
            new(LoginStage.Launcher, LoginAction.LaunchGame), new(LoginStage.Launcher, LoginAction.LaunchGame),
            new(LoginStage.InWorld, CharacterName: "路"));
        await Runner(game, new InMemoryAppLogger()).RunAsync("路", default);
        Require(game.Inputs.SequenceEqual([LoginAction.ShowDesktop, LoginAction.OpenBattleNet, LoginAction.LaunchGame]));

        var ambiguous = new Session(Resolve(null));
        try
        {
            await new GameAutoLogin(ambiguous, NoOpAppLogger.Instance,
                (_, token) => Task.Delay(Timeout.Infinite, token), TimeSpan.FromMilliseconds(200))
                .RunAsync("路", default);
            Require(false);
        }
        catch (DesktopMatchTimeoutException error)
        {
            Require(ambiguous.Inputs.Count == 0 && error.Message.Contains("2 个桌面候选"));
        }

        var current = second;
        using var channel = new WowDesktopSnapshotChannel<int, WowLoginSnapshotProvider.LoginFrame>(
            "login.ui", () => 1, (_, id, _) => Task.FromResult(WowLoginSnapshotProvider.ResolveDesktop(
                id, new(4012, 20, 30), [first, second], () => current)), NoOpAppLogger.Instance);
        var expected = (await channel.ReadAsync(default)).Decision("路");
        Require(await channel.VerifyAsync(frame => frame.Decision("路") == expected, default));
        current = first;
        Require(!await channel.VerifyAsync(frame => frame.Decision("路") == expected, default));
    }

    internal static void TaskbarRequiresVerifiedLayout()
    {
        var bar = new LoginWindow(42, 0x96000000, new(0, 680, 1280, 40), "");
        var frame = new WowLoginSnapshotProvider.LoginFrame(Guid.NewGuid(), new(10, 20, 30), ExplorerActive: bar);
        var action = frame.Decision("路");
        Require(action.Action == LoginAction.ShowDesktop && action.Identity == 42 && bar.Client.Contains(action.Bounds));
        Require((frame with { ExplorerActive = bar with { Client = new(0, 0, 1280, 40) } }).Decision("路").Action == LoginAction.None);
        Require((frame with { ExplorerActive = null }).Decision("路").Action == LoginAction.None);
        Require((frame with { Desktop = 43 }).Decision("路").Action == LoginAction.OpenBattleNet);
    }

    internal static void SelectionUsesGameCursor()
    {
        var bounds = new Rectangle(100, 50, 80, 20);
        var selectionFrame = new WowLoginSnapshotProvider.LoginFrame(Guid.NewGuid(), new(10, 20, 30),
            Selection: new("charselect", [new("Roadhog", 42, bounds)],
                Cursor: new(new(110, 55), new(0, 0, 1280, 720))));
        var expected = selectionFrame.Decision("Roadhog");
        Require(expected.Action == LoginAction.EnterCharacter && selectionFrame.MatchesPointer(expected, "Roadhog"));
        Require(!(selectionFrame with { Selection = selectionFrame.Selection! with { Cursor = null } })
            .MatchesPointer(expected, "Roadhog"));
        Require(!selectionFrame.MatchesPointer(expected with { SessionGeneration = Guid.NewGuid() }, "Roadhog"));
        Require(!selectionFrame.MatchesPointer(expected with { ForegroundProcessIdentity = 21 }, "Roadhog"));
        Require(!selectionFrame.MatchesPointer(expected, "Other"));
        Require(!(selectionFrame with { Selection = selectionFrame.Selection! with
            { Cursor = new(new(180, 55), new(0, 0, 1280, 720)) } }).MatchesPointer(expected, "Roadhog"));
    }

    internal static async Task CharacterListProgressRequiresPublishedWindowAsync()
    {
        var progress = new WowLoginSnapshotProvider.CharacterListProgress();
        var scope = 1;
        var position = 0.5;
        var rejectFirst = true;
        var failValidation = false;
        var captures = 0;
        var area = new Rectangle(10, 10, 100, 300);
        using var channel = new WowDesktopSnapshotChannel<int, WowLoginSnapshotProvider.LoginFrame>(
            "login.ui", ReadScope, (_, generation, _) =>
            {
                captures++;
                var observedPosition = position;
                if (rejectFirst)
                {
                    rejectFirst = false;
                    failValidation = true;
                    observedPosition = 1;
                }
                var selection = new CharacterSelectionView("charselect", ScrollArea: area, ScrollPosition: observedPosition);
                return Task.FromResult(new WowLoginSnapshotProvider.LoginFrame(generation, default, Selection: selection,
                    PreviouslyScannedDown: progress.ScannedDown(generation)));
            }, NoOpAppLogger.Instance, frame => progress.OnPublish(frame, "路"));
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        Require((await channel.ReadAsync(limit.Token)).Decision("路").ScrollDirection == -1 && captures == 2);
        position = 1;
        Require((await channel.ReadAsync(limit.Token)).Decision("路").ScrollDirection == 1);
        position = 0.5;
        Require((await channel.ReadAsync(limit.Token)).Decision("路").ScrollDirection == 1);
        scope = 2;
        Require((await channel.ReadAsync(limit.Token)).Decision("路").ScrollDirection == -1);

        int ReadScope()
        {
            if (!failValidation) return scope;
            failValidation = false;
            throw new IOException("会话复核短读。");
        }
    }

    internal static void ActiveBattleNetWindowIsIndependentOfUnreadableSiblings()
    {
        Require(WowLoginWindows.ReadSharedTable(1, 2, id => id == 1 ? throw new IOException("0/24") : id) == 2);
        Require(WowLoginWindows.ReadSharedTable(1, 2, id => id == 1 ? id : throw new Exception("不应额外读取")) == 1);
        const ulong entries = 0x2000000, mapping = 0x1930000, desktop = 4;
        const uint thread = 6372, handle = 0x20001;
        const ulong unreadable = 0x1A960, active = 0x29180;
        var shared = new byte[64];
        SetEntry(shared.AsSpan(0, 32), unreadable, 1);
        SetEntry(shared.AsSpan(32), active, 2);
        var header = new byte[0x78];
        WriteUInt64LittleEndian(header, handle);
        WriteUInt32LittleEndian(header.AsSpan(0x1C), 0x17CF0000);
        WriteInt32LittleEndian(header.AsSpan(0x68), -1);
        WriteInt32LittleEndian(header.AsSpan(0x6C), -1);
        WriteInt32LittleEndian(header.AsSpan(0x70), 1281);
        WriteInt32LittleEndian(header.AsSpan(0x74), 679);
        var title = new byte[16];
        WriteUInt16LittleEndian(title, 4);
        WriteUInt64LittleEndian(title.AsSpan(8), 0x30000);

        var table = new LoginWindowTable(entries, 2, mapping, desktop, thread);
        var windows = WowLoginWindows.ReadWindowEntries(table, ReadTable, ReadWindow, default, readTitles: true, expectedHandle: handle);
        Require(BattleNetLoginLayout.SelectWindow(windows)?.Handle == handle);
        byte[] WithoutTitle(ulong at, int length) => length == 4 ? throw new IOException("无关标题短读") : ReadWindow(at, length);
        var partial = WowLoginWindows.ReadWindowEntries(table, ReadTable, WithoutTitle, default, true, handle).Single();
        Require(partial.Title is null);
        Require(WowLoginWindows.ReadWindowEntries(table, ReadTable, WithoutTitle, default, true, handle, desktopOnly: true).Count == 0);
        var desktopHeader = header.ToArray();
        WriteUInt32LittleEndian(desktopHeader.AsSpan(0x1C), 0x96000000);
        desktopHeader.AsSpan(0x68, 8).Clear();
        WriteInt32LittleEndian(desktopHeader.AsSpan(0x70), 1280);
        WriteInt32LittleEndian(desktopHeader.AsSpan(0x74), 720);
        byte[] Desktop(ulong at, int length) => length == 0x78 ? desktopHeader : WithoutTitle(at, length);
        Require(WowLoginWindows.ReadWindowEntries(table, ReadTable, Desktop, default, true, handle, desktopOnly: true).Count == 0);
        WriteUInt16LittleEndian(title, 0);
        Require(WowLoginWindows.ReadWindowEntries(table, ReadTable, Desktop, default, true, handle, desktopOnly: true).Single().Handle == handle);
        WriteUInt16LittleEndian(title, 30);
        byte[] Shell(ulong at, int length) => length == 30 ? System.Text.Encoding.Unicode.GetBytes("Program Manager") : Desktop(at, length);
        Require(WowLoginWindows.ReadWindowEntries(table, ReadTable, Shell, default, true, handle, desktopOnly: true).Single().Handle == handle);
        byte[] Other(ulong at, int length) => length == 30 ? new byte[30] : Desktop(at, length);
        Require(WowLoginWindows.ReadWindowEntries(table, ReadTable, Other, default, true, handle, desktopOnly: true).Count == 0);
        WriteUInt16LittleEndian(title, 4);
        Require(WowLoginWindows.ReadWindowEntries(table, ReadTable, ReadWindow, default, true, expectedHandle: 0x30001).Count == 0);
        Require(WowLoginWindows.ReadWindowEntries(table with { ThreadId = thread + 1 }, ReadTable, ReadWindow, default, true,
            expectedHandle: handle).Count == 0);
        Require(WowLoginWindows.ReadWindowEntries(table with { DesktopId = desktop + 1 }, ReadTable, ReadWindow, default, true,
            expectedHandle: handle).Count == 0);

        try
        {
            WowLoginWindows.ReadWindowEntries(table, ReadTable, (_, _) => throw new IOException("前台窗口短读"),
                default, true, expectedHandle: handle);
        }
        catch (IOException error) when (error.Message == "前台窗口短读") { return; }
        throw new InvalidOperationException("前台窗口短读时必须等待重新采集。");

        void SetEntry(Span<byte> entry, ulong offset, ushort generation)
        {
            WriteUInt64LittleEndian(entry, offset);
            WriteUInt64LittleEndian(entry[8..], thread);
            WriteUInt64LittleEndian(entry[16..], desktop);
            entry[24] = 1;
            WriteUInt16LittleEndian(entry[26..], generation);
        }

        byte[] ReadTable(ulong address, int count) => shared.AsSpan((int)(address - entries), count).ToArray();
        byte[] ReadWindow(ulong address, int count) => (address - mapping, count) switch
        {
            (active, 0x78) => header,
            (active + 0xB8, 16) => title,
            (0x30000, 4) => System.Text.Encoding.Unicode.GetBytes("战网"),
            _ => throw new IOException("读取了其他窗口")
        };
    }

    internal static void OnlyTargetsTheKnownBattleNetWindow()
    {
        var window = new LoginWindow(0x2039C, 0x17CF0000, new(-1, -1, 1282, 680), "战网");
        Require(BattleNetLoginLayout.SelectWindow([window]) == window);
        Require(BattleNetLoginLayout.SelectWindow([window with { Title = "登录" }]) is null);
        Require(BattleNetLoginLayout.SelectWindow([window with { Style = 0x37CF0000 }]) is null);
        Require(BattleNetLoginLayout.SelectWindow([window, window with { Handle = 2 }]) is null);
        Require(BattleNetLoginLayout.Button(window) is { PlayButton.IsEmpty: false });

        var image = new byte[0x400];
        "MZ"u8.CopyTo(image);
        WriteInt32LittleEndian(image.AsSpan(0x3c), 0x80);
        "PE\0\0"u8.CopyTo(image.AsSpan(0x80));
        WriteUInt32LittleEndian(image.AsSpan(0x88), 0x6B108942);
        WriteUInt32LittleEndian(image.AsSpan(0xd0), 0xF8000);
        Require(BattleNetLoginLayout.MatchesImage(image));

        WriteUInt32LittleEndian(image.AsSpan(0x88), 0x6B18C005);
        var updated = BattleNetLoginLayout.Read(image, [window]);
        Require(updated is { Window: 0x2039C } &&
            updated.PlayButton == new System.Drawing.Rectangle(63, 567, 176, 36));
        Require(BattleNetLoginLayout.Read(image, [window with { Title = "登录" }]) is null);
        var exact = new LoginWindow(42, 0x17CF0000, new(-1, -1, 1282, 680), null);
        Require(BattleNetLoginLayout.Read(image, [exact])?.Window == 42);
        Require(BattleNetLoginLayout.Read(image, [exact with { Style = 0x17CF0001 }]) is null);
        Require(BattleNetLoginLayout.Read(image, [exact with { Client = new(0, 0, 1282, 680) }]) is null);
        Require(BattleNetLoginLayout.Read(image, [exact with { Title = "" }]) is null);
        Require(BattleNetLoginLayout.Read(image, [window with { Client = new(-1, -1, 1024, 680) }]) is null);
        image[0x88] ^= 1;
        Require(BattleNetLoginLayout.Read(image, [exact]) is null);
        Require(!BattleNetLoginLayout.MatchesImage(image));

        WriteUInt32LittleEndian(image.AsSpan(0x88), 0x6B18C005);
        WriteUInt32LittleEndian(image.AsSpan(0xd0), 0xF9000);
        Require(!BattleNetLoginLayout.MatchesImage(image));
    }

    internal static async Task StartsThroughLauncherAndConfirmsCharacterAsync()
    {
        var desktop = new GameLoginSnapshot(LoginStage.Desktop, LoginAction.OpenBattleNet);
        var launcher = new GameLoginSnapshot(LoginStage.Launcher, LoginAction.LaunchGame);
        var choose = new GameLoginSnapshot(LoginStage.CharacterSelection, LoginAction.EnterCharacter, CharacterName: "路");
        var game = new Session(desktop, desktop, launcher, launcher, choose, choose,
            new(LoginStage.InWorld, CharacterName: "路"));
        var log = new InMemoryAppLogger();
        await Runner(game, log).RunAsync(" 路 ", default);
        Require(game.Inputs.SequenceEqual([LoginAction.OpenBattleNet, LoginAction.LaunchGame, LoginAction.EnterCharacter]));
        Require(log.Entries.Count(entry => entry.EventName == "login.confirmed") == 1);
        Require(game.Targets.All(name => name == "路"));
    }

    internal static async Task ResumesExistingScreenAndRejectsWrongCharacterAsync()
    {
        var game = new Session(new(LoginStage.CharacterSelection, LoginAction.EnterCharacter, CharacterName: "路"),
            new(LoginStage.InWorld, CharacterName: "different"));
        try { await Runner(game, new()).RunAsync("路", default); }
        catch (InvalidOperationException error) when (error.Message.Contains("different", StringComparison.Ordinal))
        {
            Require(game.Inputs.SequenceEqual([LoginAction.EnterCharacter]));
            var online = new Session(new GameLoginSnapshot(LoginStage.InWorld, CharacterName: "Mccrea"));
            await Runner(online, new()).RunAsync("mccrea", default);
            Require(online.Inputs.Count == 0);
            return;
        }
        throw new InvalidOperationException("错误角色不得通过确认。");
    }

    internal static async Task RechecksChangedTargetAndRespectsCancellationAsync()
    {
        var choose = new GameLoginSnapshot(LoginStage.CharacterSelection, LoginAction.EnterCharacter, CharacterName: "路");
        var game = new Session(choose, choose, new(LoginStage.InWorld, CharacterName: "路")) { RejectFirst = true };
        await Runner(game, new()).RunAsync("路", default);
        Require(game.Inputs.SequenceEqual([LoginAction.EnterCharacter]));
        using var stop = new CancellationTokenSource();
        var waiting = new Session(new GameLoginSnapshot(LoginStage.Waiting));
        var runner = new GameAutoLogin(waiting, NoOpAppLogger.Instance, (_, _) =>
        {
            stop.Cancel();
            return Task.CompletedTask;
        });
        try { await runner.RunAsync("路", stop.Token); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            Require(waiting.Inputs.Count == 0);
            return;
        }
        throw new InvalidOperationException("停止后台应取消登录等待。");
    }

    internal static async Task LegacyAccountWithoutNameOnlyUsesOnlineCharacterAsync()
    {
        var online = new Session(new GameLoginSnapshot(LoginStage.InWorld, ProcessId: 12, CharacterName: "路"));
        await Runner(online, new()).RunAsync("", default).ConfigureAwait(false);
        Require(online.Targets.Count == 1 && online.Inputs.Count == 0);

        var desktop = new Session(new GameLoginSnapshot(LoginStage.Desktop, LoginAction.OpenBattleNet));
        try { await Runner(desktop, new()).RunAsync("", default).ConfigureAwait(false); }
        catch (InvalidOperationException error) when (error.Message.Contains("角色名", StringComparison.Ordinal))
        {
            Require(desktop.Targets.Count == 1 && desktop.Inputs.Count == 0);
            return;
        }
        throw new InvalidOperationException("未配置角色名时不得发出登录输入。");
    }

    private static GameAutoLogin Runner(Session game, InMemoryAppLogger log) => new(game, log, (_, _) => Task.CompletedTask);

    private static void Require(bool condition)
    {
        if (!condition) throw new InvalidOperationException("自动登录流程与预期不一致。");
    }

    private sealed class Session(params GameLoginSnapshot[] observations) : IGameLoginSession
    {
        private readonly Queue<GameLoginSnapshot> _queue = new(observations);
        internal readonly List<LoginAction> Inputs = [];
        internal readonly List<string> Targets = [];
        internal bool RejectFirst;

        public Task<GameLoginSnapshot> ReadAsync(string characterName, CancellationToken token)
        {
            Targets.Add(characterName);
            return Task.FromResult(_queue.Dequeue());
        }

        public Task<bool> TryPerformAsync(GameLoginSnapshot expected, string characterName, CancellationToken token)
        {
            if (RejectFirst)
            {
                RejectFirst = false;
                return Task.FromResult(false);
            }
            Inputs.Add(expected.Action);
            return Task.FromResult(true);
        }
    }
}
