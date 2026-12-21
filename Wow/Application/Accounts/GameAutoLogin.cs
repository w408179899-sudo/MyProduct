using System.Drawing;
using Wow.Core.Diagnostics;
using Wow.Core.Skills;

namespace Wow.Application.Accounts;

internal sealed class LoginCharacterReadCanceledException(CancellationToken token) : OperationCanceledException(token);
internal sealed class LoginCharacterTimeoutException() : InvalidOperationException("自动登录超时，未能核实在线角色身份。");

internal sealed class DesktopMatchTimeoutException(string? detail) : TimeoutException($"自动登录未能启动游戏。{detail}");
internal enum LoginStage { Waiting, Desktop, Launcher, CharacterSelection, InWorld, Blocked, Disconnected, GameClosed }
internal enum LoginAction { None, OpenBattleNet, LaunchGame, EnterCharacter, ScrollCharacterList, DismissDisconnect, Reconnect }

internal sealed record GameLoginSnapshot(LoginStage Stage, LoginAction Action = LoginAction.None,
    uint ProcessId = 0, ulong Identity = 0, Rectangle Bounds = default, string? CharacterName = null,
    string? Detail = null, int ScrollDirection = 0)
{
    internal Guid SessionGeneration { get; init; }
    internal ulong ProcessIdentity { get; init; }
    internal SkillGameSession? Actor { get; init; }
}

internal interface IGameLoginSession
{
    Task<GameLoginSnapshot> ReadAsync(string characterName, CancellationToken token);
    // False means the observation changed before an input could be submitted.
    Task<bool> TryPerformAsync(GameLoginSnapshot expected, string characterName, CancellationToken token);
}

internal sealed class GameAutoLogin(IGameLoginSession game, IAppLogger logger,
    Func<TimeSpan, CancellationToken, Task>? delay = null, TimeSpan? timeout = null)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(2);
    internal const string CharacterNameRequired = "请在账号设置中填写角色名，再启动游戏登录。";

    internal async Task<GameLoginSnapshot> RunAsync(string configuredCharacter, CancellationToken token)
    {
        var name = configuredCharacter.Trim();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout ?? Timeout);
        var submitted = new HashSet<(LoginAction Action, ulong Identity)>();
        var wait = delay ?? Task.Delay;
        GameLoginSnapshot? last = null;
        long? listAppeared = null;
        try
        {
            while (true)
            {
                deadline.Token.ThrowIfCancellationRequested();
                var current = await game.ReadAsync(name, deadline.Token).ConfigureAwait(false);
                var ready = current.Action != LoginAction.LaunchGame || current == last;
                if (current.Stage != last?.Stage || current.Detail != last.Detail || current.Action != last.Action)
                    logger.Info("login.stage", Fields(current));
                last = current;

                if (current.Stage == LoginStage.Blocked)
                    throw new InvalidOperationException(current.Detail ?? "当前界面需要手动处理。");
                if (current.Stage == LoginStage.InWorld)
                {
                    if (string.IsNullOrWhiteSpace(current.CharacterName))
                        throw new InvalidOperationException("无法确认当前在线角色名。");
                    if (name.Length != 0 && !Matches(current.CharacterName, name))
                        throw new InvalidOperationException($"当前在线角色是「{current.CharacterName}」，配置角色是「{name}」。");
                    logger.Info("login.confirmed", Fields(current));
                    return current;
                }

                if (name.Length == 0 && current.Stage != LoginStage.Waiting)
                    throw new InvalidOperationException(CharacterNameRequired);

                // After reconnect the list can report a scroll extent before its rows have populated.
                if (current.Action == LoginAction.ScrollCharacterList && submitted.Contains((LoginAction.Reconnect, 0UL)))
                {
                    listAppeared ??= Environment.TickCount64;
                    ready = Environment.TickCount64 - listAppeared >= 2000;
                }

                var key = (current.Action, current.Action == LoginAction.ScrollCharacterList ? current.Identity : 0UL);
                if (name.Length != 0 && ready && current.Action != LoginAction.None && !submitted.Contains(key) &&
                    await game.TryPerformAsync(current, name, deadline.Token).ConfigureAwait(false))
                {
                    submitted.Add(key);
                    logger.Info("login.action_sent", Fields(current));
                }
                await wait(TimeSpan.FromMilliseconds(250), deadline.Token).ConfigureAwait(false);
            }
        }
        catch (LoginCharacterReadCanceledException) when (!token.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new LoginCharacterTimeoutException();
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            if (last?.Stage is LoginStage.Desktop or LoginStage.Launcher) throw new DesktopMatchTimeoutException(last.Detail);
            throw new InvalidOperationException($"自动登录等待超时。{last?.Detail ?? "未能核实游戏界面。"}");
        }

        static Dictionary<string, object?> Fields(GameLoginSnapshot snapshot) => new()
        {
            ["stage"] = snapshot.Stage.ToString(), ["action"] = snapshot.Action.ToString(),
            ["processId"] = snapshot.ProcessId, ["characterName"] = snapshot.CharacterName, ["detail"] = snapshot.Detail,
            ["shortcut"] = snapshot.Action == LoginAction.OpenBattleNet ? "Ctrl+Alt+B" : null
        };
    }

    internal static bool Matches(string? observed, string configured) =>
        string.Equals(observed, configured, StringComparison.OrdinalIgnoreCase);
}
