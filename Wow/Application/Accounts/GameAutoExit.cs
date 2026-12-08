using System.Drawing;
using Wow.Core.Diagnostics;

namespace Wow.Application.Accounts;

internal enum GameExitStage { Waiting, World, Menu, Confirmation, Exiting, Exited, Blocked }
internal enum GameExitAction { None, OpenMenu, ExitGame, QuitNow }

internal sealed record GameExitSnapshot(GameExitStage Stage, GameExitAction Action = GameExitAction.None,
    uint ProcessId = 0, ulong Identity = 0, Rectangle Bounds = default, string? Detail = null, uint Window = 0)
{
    internal Guid SessionGeneration { get; init; }
}

internal interface IGameExitSession
{
    Task<GameExitSnapshot> ReadAsync(CancellationToken token);
    Task<bool> TryPerformAsync(GameExitSnapshot expected, CancellationToken token);
}

internal sealed class GameAutoExit(IGameExitSession game, IAppLogger logger,
    Func<TimeSpan, CancellationToken, Task>? delay = null)
{
    public async Task RunAsync(CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(4));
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
                if (canSubmit && await game.TryPerformAsync(current, deadline.Token).ConfigureAwait(false))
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
            throw new InvalidOperationException($"等待游戏进程退出超时。{last?.Detail}");
        }
    }

    private static Dictionary<string, object?> Fields(GameExitSnapshot snapshot) => new()
    {
        ["stage"] = snapshot.Stage.ToString(), ["action"] = snapshot.Action.ToString(),
        ["processId"] = snapshot.ProcessId, ["detail"] = snapshot.Detail
    };
}
