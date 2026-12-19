using System.Drawing;
using Wow.Core.Diagnostics;

namespace Wow.Application.Accounts;

internal enum GameExitStage { Waiting, World, Menu, Confirmation, Exiting, Exited, Blocked, RecheckLogin }
internal enum GameExitAction { None, OpenMenu, ExitGame, QuitNow, CloseWindow }

internal sealed record GameExitSnapshot(GameExitStage Stage, GameExitAction Action = GameExitAction.None,
    uint ProcessId = 0, ulong Identity = 0, Rectangle Bounds = default, string? Detail = null)
{
    internal Guid SessionGeneration { get; init; }
}

internal interface IGameExitSession
{
    Task<GameExitSnapshot> ReadAsync(CancellationToken token);
    Task<GameExitSnapshot> ReadCloseAsync(CancellationToken token) => throw new NotSupportedException();
    Task<bool> TryPerformAsync(GameExitSnapshot expected, CancellationToken token, Action? onExitDispatched = null);
}

internal sealed class GameAutoExit(IGameExitSession game, IAppLogger logger,
    Func<TimeSpan, CancellationToken, Task>? delay = null)
{
    private static readonly TimeSpan ExitBudget = TimeSpan.FromMinutes(4);

    public Task RunAsync(CancellationToken token) => RunNormalAsync(ExitBudget, token, null);

    public async Task RunRecoveryAsync(CancellationToken token, TimeSpan? normalBudget = null, TimeSpan? closeBudget = null,
        Action? onExitDispatched = null)
    {
        try { await RunNormalAsync(normalBudget ?? ExitBudget, token, onExitDispatched).ConfigureAwait(false); }
        catch (ExitTimeout)
        {
            token.ThrowIfCancellationRequested();
            await CloseWindowAsync(closeBudget ?? ExitBudget, token, onExitDispatched).ConfigureAwait(false);
        }
    }

    private async Task RunNormalAsync(TimeSpan budget, CancellationToken token, Action? onExitDispatched)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(budget);
        var wait = delay ?? Task.Delay;
        var menuKeys = 0;
        var exitSent = false;
        var immediateSent = false;
        GameExitSnapshot? last = null;
        try
        {
            while (true)
            {
                deadline.Token.ThrowIfCancellationRequested();
                var current = await game.ReadAsync(deadline.Token).ConfigureAwait(false);
                if (current.Stage != last?.Stage || current.Detail != last.Detail)
                    logger.Info("game_exit.stage", Fields(current));
                last = current;

                if (current.Stage == GameExitStage.Blocked)
                    throw new InvalidOperationException(current.Detail ?? "无法核实待退出的游戏会话。");
                if (current.Stage == GameExitStage.RecheckLogin) return;
                if (current.Stage == GameExitStage.Exited)
                {
                    logger.Info("game_exit.confirmed", Fields(current));
                    return;
                }

                var canSubmit = current.Action switch
                {
                    GameExitAction.OpenMenu => !exitSent && !immediateSent && menuKeys < 5,
                    GameExitAction.ExitGame => !exitSent && !immediateSent,
                    GameExitAction.QuitNow => !immediateSent,
                    _ => false
                };
                var notify = current.Action == GameExitAction.OpenMenu ? null : onExitDispatched;
                if (canSubmit && await game.TryPerformAsync(current, deadline.Token, notify).ConfigureAwait(false))
                {
                    if (current.Action == GameExitAction.OpenMenu) menuKeys++;
                    if (current.Action == GameExitAction.ExitGame) exitSent = true;
                    if (current.Action == GameExitAction.QuitNow) immediateSent = true;
                    logger.Info("game_exit.action_sent", Fields(current));
                }

                await wait(TimeSpan.FromMilliseconds(current.Action == GameExitAction.OpenMenu ? 600 : 350), deadline.Token)
                    .ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new ExitTimeout($"等待游戏进程退出超时。{last?.Detail}");
        }
    }

    private async Task CloseWindowAsync(TimeSpan budget, CancellationToken token, Action? onExitDispatched)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(budget);
        var wait = delay ?? Task.Delay;
        var submitted = false;
        try
        {
            while (true)
            {
                var current = await game.ReadCloseAsync(deadline.Token).ConfigureAwait(false);
                if (current.Stage == GameExitStage.Blocked)
                    throw new InvalidOperationException(current.Detail ?? "原游戏进程或角色已变化。");
                if (current.Stage == GameExitStage.RecheckLogin) return;
                if (current.Stage == GameExitStage.Exited)
                {
                    logger.Info("game_exit.confirmed", Fields(current));
                    return;
                }
                if (!submitted && current is { Action: GameExitAction.CloseWindow, ProcessId: not 0, Identity: not 0 } &&
                    await game.TryPerformAsync(current, deadline.Token, onExitDispatched).ConfigureAwait(false))
                {
                    submitted = true;
                    logger.Info("game_exit.action_sent", Fields(current));
                }
                await wait(TimeSpan.FromMilliseconds(500), deadline.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new ExitTimeout(submitted ? "发送 Alt+F4 后游戏进程仍未退出。" : "未能核实原魔兽进程，关闭请求等待超时。");
        }
    }

    private sealed class ExitTimeout(string message) : InvalidOperationException(message);

    private static Dictionary<string, object?> Fields(GameExitSnapshot snapshot) => new()
    {
        ["stage"] = snapshot.Stage.ToString(), ["action"] = snapshot.Action.ToString(),
        ["processId"] = snapshot.ProcessId, ["detail"] = snapshot.Detail
    };
}
