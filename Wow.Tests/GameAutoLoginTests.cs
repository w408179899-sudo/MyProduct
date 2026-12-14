using System.Drawing;
using Vmmsharp;
using Wow.Application.Accounts;
using Wow.Core.Diagnostics;
using Wow.Infrastructure.Vmm;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Wow.Tests;

internal static class GameAutoLoginTests
{
    internal static void DesktopBuildMismatchLogsBothModules()
    {
        var log = new InMemoryAppLogger();
        var desktop = new VmmProcess.ModuleEntry { vaBase = 1, cbImageSize = 0x2D6000 };
        var kernel = new VmmProcess.ModuleEntry { vaBase = 2, cbImageSize = 0x1045000 };
        const string guid = "12345678-1234-1234-1234-123456789abc";
        var detail = desktop;
        detail.VersionInfo = new() { fValid = true, sFileVersion = "10.0.19041.1234 (WinBuild.1)" };
        detail.DebugInfo = new() { fValid = true, sGuid = guid, dwAge = 2 };
        var other = kernel;
        other.VersionInfo = new() { fValid = true, sFileVersion = "10.0.19041.1235" };
        var queries = 0;
        VmmProcess.ModuleEntry[] Details() { queries++; return [other, detail]; }

        WowLoginWindows.VerifyDesktopBuild(log, desktop, kernel, () => true, () => true, Details, () => 19041);
        Require(queries == 0 && log.Entries.Count == 0);
        Reject(() => true, () => false, Details, () => 19041);
        var entry = log.Entries.Single();
        Require(entry.EventName == "windows.desktop.version_mismatch" && entry.Level == "warn" && queries == 1);
        Require(Equals(entry.Fields["failedCheck"], "ntoskrnl.exe.codeView") &&
            Equals(entry.Fields["windowsBuild"], "19041") &&
            Equals(entry.Fields["win32kbaseFileVersion"], "10.0.19041.1234") &&
            Equals(entry.Fields["win32kbaseCodeView"], guid + "/2") &&
            Equals(entry.Fields["ntoskrnlFileVersion"], "10.0.19041.1235") &&
            Equals(entry.Fields["ntoskrnlCodeView"], "unknown"));
        Reject(() => false, () => throw new Exception("不应继续校验"), () => [], () => 19041);
        Require(Equals(log.Entries.Last().Fields["failedCheck"], "win32kbase.sys.codeView"));
        kernel.cbImageSize++;
        Reject(() => throw new Exception(), () => throw new Exception(), () => throw new IOException(), () => throw new IOException());
        var failed = log.Entries.Last().Fields;
        Require(Equals(failed["failedCheck"], "ntoskrnl.exe.imageSize") &&
            Equals(failed["ntoskrnlImageSize"], "0x1045001") && Equals(failed["windowsBuild"], "unknown") &&
            Equals(failed["win32kbaseFileVersion"], "unknown"));
        desktop.cbImageSize++;
        Reject(() => throw new Exception(), () => throw new Exception(), Details, () => 19041);
        Require(Equals(log.Entries.Last().Fields["failedCheck"], "win32kbase.sys.imageSize"));

        void Reject(Func<bool> screenMatch, Func<bool> kernelMatch, Func<VmmProcess.ModuleEntry[]> details, Func<ulong> build)
        {
            try { WowLoginWindows.VerifyDesktopBuild(log, desktop, kernel, screenMatch, kernelMatch, details, build); }
            catch (InvalidOperationException e) when (e.Message == "目标 Windows 的桌面模块版本不受支持。") { return; }
            throw new Exception("版本不符时必须保留原拦截。");
        }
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
                    InForeground: true, PreviouslyScannedDown: progress.ScannedDown(generation)));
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
        Require(BattleNetLoginLayout.Read(image, [window with { Client = new(-1, -1, 1024, 680) }]) is null);
        image[0x88] ^= 1;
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
