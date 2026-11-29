using Roadhog.Core.Api;
using Roadhog.Application.JumpAssist;
using Roadhog.Application.Channels;
using Roadhog.Application.SemiAuto;
using Roadhog.Application.StationaryCombat;
using Roadhog.Application.Team;
using Roadhog.Core.Accounts;
using Roadhog.Core.Input;
using Roadhog.Core.Paths;
using Roadhog.Application.Trading;

namespace Roadhog.Application.Workers;

public sealed partial class DefaultAccountWorkerLoop : IAccountWorkerLoop
{
    private const int StartupScrollCount = 10;
    private const int StartupScrollDelta = -1;
    private static readonly TimeSpan StartupScrollInterval = TimeSpan.FromMilliseconds(100);

    private readonly IKeyboardInput _keyboard;
    private readonly SemiAutoCombatController _semiAuto;
    private readonly StationaryCombatController _stationaryCombat;
    private readonly TeamSupportController? _teamSupport;
    private readonly TeamOutputController? _teamOutput;
    private readonly FixedChannelController? _fixedChannel;
    private readonly CleanupWorkflowRunner? _cleanupWorkflow;
    private readonly Func<AccountConfig, ISharedAccountConfiguration?>? _sharedConfigurationFactory;
    private readonly Func<AccountConfig, GameSessions.IGameExitSession>? _gameExitSessionFactory;
    private readonly Core.Profiles.IAdvancedSkillProfileStore? _advancedSkillProfiles;
    private readonly ISharedPathStore? _pathStore;

    public DefaultAccountWorkerLoop(
        IKeyboardInput keyboard,
        SemiAutoCombatController semiAuto,
        StationaryCombatController stationaryCombat,
        TeamSupportController? teamSupport = null,
        TeamOutputController? teamOutput = null,
        FixedChannelController? fixedChannel = null,
        CleanupWorkflowRunner? cleanupWorkflow = null,
        Func<AccountConfig, ISharedAccountConfiguration?>? sharedConfigurationFactory = null,
        Func<AccountConfig, GameSessions.IGameExitSession>? gameExitSessionFactory = null,
        Core.Profiles.IAdvancedSkillProfileStore? advancedSkillProfiles = null,
        ISharedPathStore? pathStore = null)
    {
        _keyboard = keyboard;
        _semiAuto = semiAuto;
        _stationaryCombat = stationaryCombat;
        _teamSupport = teamSupport;
        _teamOutput = teamOutput;
        _fixedChannel = fixedChannel;
        _cleanupWorkflow = cleanupWorkflow;
        _sharedConfigurationFactory = sharedConfigurationFactory;
        _gameExitSessionFactory = gameExitSessionFactory;
        _advancedSkillProfiles = advancedSkillProfiles;
        _pathStore = pathStore;
    }

    public async Task RunAsync(AccountWorkerContext context)
    {
        await using var exitSession = _gameExitSessionFactory?.Invoke(context.Config);
        try { await RunCoreAsync(context, exitSession).ConfigureAwait(false); }
        finally
        {
            if (context.StopToken.IsCancellationRequested && context.GameSessionRequests.Current is not null && _gameExitSessionFactory is not null)
            {
                // A cancelled read executor is retired. This new adapter can only cancel an existing countdown.
                using var cancelDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try
                {
                    await using var cancelSession = _gameExitSessionFactory(context.Config);
                    await GameSessions.GameExitController.CancelAsync(cancelSession, cancelDeadline.Token);
                }
                catch (Exception error)
                {
                    context.Logger.Warn("game_exit.stop_cancel_failed", new Dictionary<string, object?>
                        { ["account"] = context.Config.AccountName, ["error"] = error.Message });
                }
            }
        }
    }

    private async Task RunCoreAsync(AccountWorkerContext context, GameSessions.IGameExitSession? exitSession)
    {
        // Offline requests must reach the manager without waiting for a nonexistent player.
        if (context.GameSessionRequests.Current is { } initialExit && exitSession is not null)
        {
            var initialScene = await exitSession.ReadAsync(context.StopToken);
            context.StopToken.ThrowIfCancellationRequested();
            if (!initialScene.ProcessPresent) context.GameSessionRequests.Complete(initialExit);
        }
        if (context.GameSessionRequests.Completed is not null)
        {
            while (true)
            {
                context.RuntimeStates.MarkHeartbeat(context.Config.AccountName);
                await Task.Delay(250, context.StopToken);
            }
        }
        // Capture the session boundary before input setup or readiness waits can cross a due time.
        // Recovery uses the same context, so it retains the original boundary and pending task.
        _cleanupWorkflow?.InitializeGrocerySchedule(context);
        await AdvancedSkillProfileLoader.ApplyAsync(context.Config, _advancedSkillProfiles, context.Logger, context.StopToken).ConfigureAwait(false);
        context.Logger.Info("worker.loop.enter", new Dictionary<string, object?>
        {
            ["account"] = context.Config.AccountName,
            ["mode"] = context.Config.MainMode.ToString(),
            ["combatFlowVersion"] = nameof(CombatFlowVersion.CoordinatedV2),
            ["hardwareKey"] = context.Config.HardwareKey,
            ["vmmDevice"] = context.Config.VmmDeviceName
        });
        var startupF1 = await _keyboard.PressKeyAsync("F1", TimeSpan.FromMilliseconds(35), context.StopToken).ConfigureAwait(false);
        if (!startupF1.Success) throw new InvalidOperationException("启动时按 F1 失败：" + startupF1.Error);
        context.Logger.Info("worker.startup.f1", new Dictionary<string, object?>
        {
            ["account"] = context.Config.AccountName,
            ["key"] = "F1"
        });
        if (_keyboard is IInputStateReset inputReset)
        {
            var reset = await inputReset.ReleaseAllAsync(context.StopToken).ConfigureAwait(false);
            if (!reset.Success) throw new InvalidOperationException("运行前释放输入失败：" + reset.Error);
        }
        await ScrollStartupMouseAsync(context).ConfigureAwait(false);
        await ReleaseStartupMovementAsync(context).ConfigureAwait(false);
        await new StartupWindowCloser(_keyboard).RunAsync(context).ConfigureAwait(false);
        await context.PrepareSkillBindingsAsync().ConfigureAwait(false);

        var scriptSettings = context.Config.ScriptSettings ?? new ScriptSettings
        {
            ProfileName = context.Config.ProfileName,
            MainMode = context.Config.MainMode,
            CombatMode = context.Config.CombatMode
        };
        var semiAutoPlan = SemiAutoSkillPlan.FromSharedSettings(scriptSettings.Skills, context.SkillBindings, context.ReportMissingSkillBinding);
        var attackPlan = QuickbarSkillPlan.FromSettings(scriptSettings.QuickbarSkills, context.SkillBindings!, context.ReportMissingSkillBinding);
        var semiAutoState = new SemiAutoCombatState { QuickbarPlan = attackPlan };
        var stationaryCombatState = new StationaryCombatState();
        context.WorkflowOwnsCleanup = _cleanupWorkflow != null;
        var sharedConfiguration = _sharedConfigurationFactory?.Invoke(context.Config);
        CombatJumpAssistSession? jumpAssist = null;
        if (scriptSettings.Combat.JumpAssistEnabled)
        {
            var teamFollower =
                IsTeamSupportEnabled(scriptSettings) ||
                IsTeamOutputEnabled(scriptSettings);
            jumpAssist = new CombatJumpAssistSession(context, _keyboard, teamFollower);
            stationaryCombatState.JumpAssist = jumpAssist;
        }
        context.Logger.Info("semi_auto.plan.loaded", new Dictionary<string, object?>
        {
            ["account"] = context.Config.AccountName,
            ["mode"] = SkillTreeReleaseMode.QuickbarAvailability.ToString(),
            ["topLevelSkillCount"] = attackPlan.Roots.Count,
            ["chainRootCount"] = attackPlan.Roots.Count(root => root.Children.Count > 0),
            ["skillReadIdCount"] = attackPlan.SkillReadIds.Concat(semiAutoPlan.SharedSkillReadIds).Distinct().Count(),
            ["requiresFullSkillRead"] = semiAutoPlan.RequiresFullSharedSkillRead,
            ["hasExecutableSkills"] = attackPlan.HasCombatActions,
            ["spiritmasterAutoLogic"] = semiAutoPlan.UsesSpiritmasterAutoLogic,
            ["topLevelSkills"] = string.Join(" > ", attackPlan.Roots.Select(root => root.Name + "@" + root.Key)),
            ["chainRoots"] = string.Join(" > ", attackPlan.Roots.Where(root => root.Children.Count > 0).Select(root => root.Name + "@" + root.Key))
        });

        var workflow = new WorkerWorkflow(this, context, exitSession, scriptSettings,
            semiAutoPlan, semiAutoState, stationaryCombatState, jumpAssist, sharedConfiguration);
        try
        {
            while (!context.StopToken.IsCancellationRequested)
            {
                using var returnFailureTick = stationaryCombatState.ReturnNavigationFailure.TrackTick();
                using var readBudget = SnapshotReadBudget.Enter(TimeSpan.FromSeconds(2));
                var delay = await workflow.RunTickAsync().ConfigureAwait(false);
                await Task.Delay(delay, context.StopToken).ConfigureAwait(false);
            }
        }
        finally
        {
            semiAutoState.ResetCombatSkillActions();
            semiAutoState.ResetAttackKeyPressThrottle();
            try
            {
                try { _stationaryCombat.StopWorkerBackgroundWork(context, stationaryCombatState); }
                finally
                {
                    if (jumpAssist is not null)
                        await jumpAssist.DisposeAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                await ReleaseActiveInputAsync(context, stationaryCombatState).ConfigureAwait(false);
            }
        }
    }

    private static bool IsTeamSupportEnabled(ScriptSettings scriptSettings)
    {
        return scriptSettings.Team.Role == TeamRole.Support &&
               (scriptSettings.Team.Support?.Enabled ?? false);
    }

    private static bool IsTeamOutputEnabled(ScriptSettings scriptSettings)
    {
        return scriptSettings.Team.Role == TeamRole.Output &&
               (scriptSettings.Team.Output?.Enabled ?? false);
    }

    private async Task ScrollStartupMouseAsync(AccountWorkerContext context)
    {
        var sent = 0;
        for (var attempt = 1; attempt <= StartupScrollCount; attempt++)
        {
            var result = await _keyboard
                .ScrollMouseAsync(StartupScrollDelta, context.StopToken)
                .ConfigureAwait(false);
            if (result.Success)
            {
                sent++;
            }
            else
            {
                context.Logger.Warn("worker.startup.scroll_failed", new Dictionary<string, object?>
                {
                    ["account"] = context.Config.AccountName,
                    ["delta"] = StartupScrollDelta,
                    ["attempt"] = attempt,
                    ["targetCount"] = StartupScrollCount,
                    ["error"] = result.Error
                });
            }

            if (attempt < StartupScrollCount)
            {
                await Task.Delay(StartupScrollInterval, context.StopToken).ConfigureAwait(false);
            }
        }

        context.Logger.Info("worker.startup.scroll_complete", new Dictionary<string, object?>
        {
            ["account"] = context.Config.AccountName,
            ["delta"] = StartupScrollDelta,
            ["count"] = StartupScrollCount,
            ["sent"] = sent,
            ["intervalMs"] = (long)StartupScrollInterval.TotalMilliseconds
        });
    }

    private async Task ReleaseStartupMovementAsync(AccountWorkerContext context)
    {
        var result = await _keyboard.KeyUpAsync("W", context.StopToken).ConfigureAwait(false);
        if (result.Success)
        {
            context.Logger.Info("worker.startup.key_up", new Dictionary<string, object?>
            {
                ["account"] = context.Config.AccountName,
                ["key"] = "W"
            });
            return;
        }

        context.Logger.Warn("worker.startup.key_up_failed", new Dictionary<string, object?>
        {
            ["account"] = context.Config.AccountName,
            ["key"] = "W",
            ["error"] = result.Error
        });
    }

    private async Task ReleaseActiveInputAsync(
        AccountWorkerContext context,
        StationaryCombatState state)
    {
        await state.ForwardInputSync.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (state.IsMovingForward)
            {
                var result = await _keyboard.KeyUpAsync("W", CancellationToken.None).ConfigureAwait(false);
                state.IsMovingForward = false;
                LogInputRelease(context, "W", "key_up", result);
            }
        }
        finally { state.ForwardInputSync.Release(); }

        if (state.IsRightMouseDown)
        {
            var result = await _keyboard.MouseUpAsync(RoadhogMouseButton.Right, CancellationToken.None).ConfigureAwait(false);
            state.IsRightMouseDown = false;
            LogInputRelease(context, "Right", "mouse_up", result);
        }
    }

    private static void LogInputRelease(
        AccountWorkerContext context,
        string input,
        string action,
        Core.Common.OperationResult result)
    {
        var fields = new Dictionary<string, object?>
        {
            ["account"] = context.Config.AccountName,
            ["input"] = input,
            ["action"] = action
        };

        if (result.Success)
        {
            context.Logger.Info("worker.input.release", fields);
            return;
        }

        fields["error"] = result.Error;
        context.Logger.Warn("worker.input.release_failed", fields);
    }
}
