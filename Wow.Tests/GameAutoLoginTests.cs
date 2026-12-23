using System.Drawing;
using Wow.Application.Accounts;
using Wow.Core.Diagnostics;
using Wow.Infrastructure.Vmm;

namespace Wow.Tests;

internal static class GameAutoLoginTests
{
    internal static async Task ReconnectAsync()
    {
        var bounds = new Rectangle(528, 360, 224, 39);
        var view = new CharacterSelectionView("login", Cursor: new(new(640, 379), new(0, 0, 1280, 720)),
            Button: new(LoginButtonKind.DisconnectOkay, 11, bounds));
        var frame = new WowLoginSnapshotProvider.LoginFrame(Guid.NewGuid(), new(10, 20, 30), Selection: view);
        var ok = frame.Decision("路");
        Require(ok.Stage == LoginStage.Disconnected && frame.MatchesPointer(ok, "路"));
        Require(!(frame with { Generation = Guid.NewGuid() }).MatchesPointer(ok, "路"));
        var blocked = frame with { Selection = view with { Button = null } };
        Require(blocked.Decision("路").Action == LoginAction.None && !blocked.MatchesPointer(ok, "路"));
        var next = frame with { Selection = view with { Button = new(LoginButtonKind.Reconnect, 12, bounds) } };
        Require(!next.MatchesPointer(ok, "路"));
        var reconnect = next.Decision("路");
        var loading = new GameLoginSnapshot(LoginStage.CharacterSelection, LoginAction.ScrollCharacterList);
        var game = new Session(ok, ok, reconnect, reconnect, loading, loading, new(LoginStage.CharacterSelection, LoginAction.EnterCharacter),
            new(LoginStage.InWorld, CharacterName: "路"));
        await Runner(game, new()).RunAsync("路", default);
        Require(game.Inputs.SequenceEqual([LoginAction.DismissDisconnect, LoginAction.Reconnect, LoginAction.EnterCharacter]));
    }

    internal static void ProcessLogin()
    {
        var frame = new WowLoginSnapshotProvider.LoginFrame(Guid.NewGuid(), new(10, 20, 30), Desktop: true);
        Require(frame.Decision("路") is { Action: LoginAction.OpenBattleNet, ProcessId: 10, ProcessIdentity: 20 });
        var launcher = frame with { Desktop = false, Launcher = true };
        Require(launcher.Decision("路") is { Action: LoginAction.LaunchGame, Bounds: { X: 63, Y: 567, Width: 176, Height: 36 } });
        Require((launcher with { Process = default }).Decision("路").Action == LoginAction.None);
        Require((launcher with { MultipleGames = true }).Decision("路").Stage == LoginStage.Blocked);
        Require((launcher with { Launcher = false }).Decision("路").Action == LoginAction.None);
    }

    internal static async Task LauncherInputAsync()
    {
        var moves = new List<(int, int)>();
        var input = new HuntTests.RecordingInput { OnMouseMove = (x, y) => moves.Add((x, y)) };
        input.OnKeyPress = key => Require(input.ControlDown && key == "Alt+B");
        await WowGameLoginSession.OpenLauncherAsync(input, default);
        Require(!input.ControlDown && input.Keys.SequenceEqual(["Alt+B"]));
        input.FailKeyPress = true;
        try
        {
            await WowGameLoginSession.OpenLauncherAsync(input, default);
            throw new Exception("必须报告快捷键失败");
        }
        catch (InvalidOperationException error) when (error.Message.Contains("Ctrl+Alt+B")) { }
        Require(!input.ControlDown);

        var frame = new WowLoginSnapshotProvider.LoginFrame(Guid.NewGuid(), new(10, 20, 30), Launcher: true);
        var button = frame.Decision("路").Bounds;
        var checks = 0;
        Task<bool> Launch(int allowed) => WowGameLoginSession.LaunchAsync(input, button,
            _ => Task.FromResult(++checks <= allowed), ct => ct.ThrowIfCancellationRequested(), default);
        Require(!await Launch(2) && input.LeftButtons.Count == 0);
        Require(moves.SequenceEqual([(-1280, -720), (151, 585)]));
        checks = 0;
        Require(await Launch(3) && input.LeftButtons.SequenceEqual(["down", "up"]));
        moves.Clear();
        checks = 0;
        Require(await WowGameLoginSession.LaunchAsync(input, button, _ => Task.FromResult(++checks <= 45),
            ct => ct.ThrowIfCancellationRequested(), default, offlineRest: true));
        Require(checks == 45 && moves.Count == 44 && moves.Take(24).All(m => m == (-80, 80)));
        Require(moves.Skip(24).Sum(m => m.Item1) == 151 && 719 + moves.Skip(24).Sum(m => m.Item2) == 572);
        Require(input.LeftButtons.SequenceEqual(["down", "up", "down", "up"]));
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
        Require(!selectionFrame.MatchesPointer(expected with { ProcessIdentity = 21 }, "Roadhog"));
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
