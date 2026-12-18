using System.Drawing;
using Wow.Infrastructure.Vmm;
using Wow.Application.Accounts;
using Wow.Core.Diagnostics;

namespace Wow.Tests;

internal static class GameAutoExitTests
{
    internal static void ExitUsesGameViewport()
    {
        var generation = Guid.NewGuid();
        var bounds = new Rectangle(1540, 800, 100, 40);
        var view = new GameExitView(ExitPanel.Menu, new(new(0, 0), new(0, 0, 1920, 1080)), 42, bounds);
        GameExitSnapshot Decide(GameExitView current) => WowExitSnapshotProvider.DecideView(current, 12, generation);
        var menu = Decide(view);
        if (menu != new GameExitSnapshot(GameExitStage.Menu, GameExitAction.ExitGame, 12, 42, bounds)
            { SessionGeneration = generation } ||
            Decide(view with { Panel = ExitPanel.World }).Action != GameExitAction.OpenMenu ||
            Decide(view with { Panel = ExitPanel.Confirmation }).Action != GameExitAction.QuitNow ||
            Decide(view with { Panel = ExitPanel.OtherPopup }).Action != GameExitAction.None ||
            Decide(view with { Frame = 0 }).Action != GameExitAction.None ||
            Decide(view with { Bounds = new(1900, 800, 100, 40) }).Action != GameExitAction.None)
            throw new InvalidOperationException("退出按钮必须来自当前游戏视口，且无需桌面窗口句柄。");
    }

    internal static async Task PrioritizesImmediateExitAndAwaitsProcessAsync()
    {
        var game = new ExitSession(
            new(GameExitStage.World, GameExitAction.OpenMenu),
            new(GameExitStage.Menu, GameExitAction.ExitGame),
            new(GameExitStage.Menu, GameExitAction.ExitGame),
            new(GameExitStage.Confirmation, GameExitAction.QuitNow),
            new(GameExitStage.Confirmation, GameExitAction.QuitNow),
            new(GameExitStage.Exiting),
            new(GameExitStage.Exited));
        var log = new InMemoryAppLogger();
        await new GameAutoExit(game, log, (_, _) => Task.CompletedTask).RunAsync(CancellationToken.None).ConfigureAwait(false);
        if (!game.Actions.SequenceEqual([GameExitAction.OpenMenu, GameExitAction.ExitGame, GameExitAction.QuitNow]) ||
            game.Reads != 7 || !log.Entries.Any(entry => entry.EventName == "game_exit.confirmed"))
            throw new InvalidOperationException("The exit buttons should be submitted once and completion must await process absence.");
    }

    internal static async Task StopsWaitingWhenCancelledAsync()
    {
        var game = new ExitSession(new GameExitSnapshot(GameExitStage.Confirmation, GameExitAction.QuitNow));
        using var cancellation = new CancellationTokenSource();
        try
        {
            await new GameAutoExit(game, NoOpAppLogger.Instance, (_, token) =>
            {
                cancellation.Cancel();
                return Task.FromCanceled(token);
            }).RunAsync(cancellation.Token).ConfigureAwait(false);
            throw new InvalidOperationException("The exit wait did not cancel.");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        if (!game.Actions.SequenceEqual([GameExitAction.QuitNow]))
            throw new InvalidOperationException("Cancellation must not replay a click.");
    }

    private sealed class ExitSession(params GameExitSnapshot[] states) : IGameExitSession
    {
        internal int Reads { get; private set; }
        internal List<GameExitAction> Actions { get; } = [];

        public Task<GameExitSnapshot> ReadAsync(CancellationToken token) => Task.FromResult(states[Reads++]);

        public Task<bool> TryPerformAsync(GameExitSnapshot expected, CancellationToken token, Action? onExitDispatched = null)
        {
            Actions.Add(expected.Action);
            onExitDispatched?.Invoke();
            return Task.FromResult(true);
        }
    }
}
