using Wow.Application.Accounts;
using Wow.Core.Diagnostics;
using Wow.Infrastructure.Vmm;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Wow.Tests;

internal static class GameAutoLoginTests
{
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
        image[0x88] ^= 1;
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
