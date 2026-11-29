using Roadhog.Application.BagCleanup;
using Roadhog.Application.Channels;
using Roadhog.Application.Food;
using Roadhog.Application.GameSessions;
using Roadhog.Application.JumpAssist;
using Roadhog.Application.SemiAuto;
using Roadhog.Application.StationaryCombat;
using Roadhog.Application.Team;
using Roadhog.Application.Trading;
using Roadhog.Core.Accounts;
using Roadhog.Core.Api;

namespace Roadhog.Application.Workers;

public sealed partial class DefaultAccountWorkerLoop
{
    private enum WorkerFlow
    {
        GameExit, ScriptRestart, ChannelTransition, StartupResourceReturn, PlayerRecovery,
        ShopRestart, TownReturn, Cleanup, ChannelPeace, FoodMaintenance, StartupReturn,
        PetSummon, Team, NormalWork, ReadBudgetYield, FailedTick
    }

    private readonly record struct WorkerTick(WorkerFlow Flow, TimeSpan Delay);

    private sealed class WorkerWorkflow(
        DefaultAccountWorkerLoop owner,
        AccountWorkerContext context,
        IGameExitSession? exitSession,
        ScriptSettings settings,
        SemiAutoSkillPlan plan,
        SemiAutoCombatState semi,
        StationaryCombatState combat,
        CombatJumpAssistSession? jumpAssist,
        ISharedAccountConfiguration? sharedConfiguration)
    {
        private readonly FixedChannelState _channel = new();
        private readonly CleanupLoopProgress _cleanup = new();
        private readonly FoodMaintenanceController _food = new(owner._keyboard);
        private readonly TeamSupportState _teamSupport = new();
        private readonly TeamOutputState _teamOutput = new();
        private DateTimeOffset _nextSharedRefresh = DateTimeOffset.MinValue;
        private bool _restartInputReleased;
        private WorkerFlow? _lastFlow;

        public async Task<TimeSpan> RunTickAsync()
        {
            _cleanup.OperationActive = false;

            WorkerTick tick;
            try
            {
                context.RuntimeStates.MarkHeartbeat(context.Config.AccountName);
                tick = await SelectAndRunAsync().ConfigureAwait(false);
            }
            catch (SnapshotReadBudgetExceededException error) when (!context.StopToken.IsCancellationRequested)
            {
                await RecoverReadBudgetAsync(error).ConfigureAwait(false);
                tick = Next(WorkerFlow.ReadBudgetYield);
            }
            catch (Exception error) when (!context.StopToken.IsCancellationRequested)
            {
                await RecoverFailedTickAsync(error).ConfigureAwait(false);
                tick = Next(WorkerFlow.FailedTick);
            }

            if (_lastFlow != tick.Flow)
            {
                context.Logger.Info("worker.workflow.handoff", new Dictionary<string, object?>
                {
                    ["account"] = context.Config.AccountName,
                    ["from"] = _lastFlow?.ToString(),
                    ["to"] = tick.Flow.ToString()
                });
                _lastFlow = tick.Flow;
            }
            return tick.Delay;
        }

        private async Task<WorkerTick> SelectAndRunAsync()
        {
            // Session commands run before world reads. Exit may yield specifically to a submitted switch.
            if (await HoldForGameExitAsync().ConfigureAwait(false))
                return new(WorkerFlow.GameExit, TimeSpan.FromMilliseconds(250));

            if (context.GameSessionRequests.ScriptRestartRequestId is { } restartRequestId)
            {
                if (!_restartInputReleased)
                {
                    await owner.ReleaseActiveInputAsync(context, combat).ConfigureAwait(false);
                    _restartInputReleased = true;
                    context.Logger.Info("account.restart.requested", new Dictionary<string, object?>
                        { ["account"] = context.Config.AccountName, ["requestId"] = restartRequestId });
                }
                return Next(WorkerFlow.ScriptRestart);
            }

            // The schedule may still register a request during loading. Execution is below the transition hold.
            await owner.ObserveScheduledCleanupAsync(context, settings, _cleanup).ConfigureAwait(false);

            // A budget yield can leave the switch submitted while player/route data still belongs
            // to the old scene. Keep this tick with the transition even when readiness is confirmed.
            if (_channel.AwaitingConfirmation)
            {
                var transition = await TickFixedChannelAsync().ConfigureAwait(false);
                return new(WorkerFlow.ChannelTransition, transition ?? TimeSpan.Zero);
            }

            var scheduledCleanup = context.CleanupRequests.Current?.GroceryTrigger == GroceryShopTrigger.Scheduled;
            if (!scheduledCleanup && context.GameSessionRequests.Current is null &&
                !context.CleanupRequests.StandaloneShopRestartRequestId.HasValue &&
                await owner._stationaryCombat.TryPrepareStartupResourceReturnAsync(context, semi, combat)
                    .ConfigureAwait(false) is { } startupResourceDelay)
                return new(WorkerFlow.StartupResourceReturn, startupResourceDelay);

            if (context.CleanupRequests.Current is { Failure: not null } failedShop)
            {
                _cleanup.NextCheck = DateTimeOffset.UtcNow.AddSeconds(30);
                await owner.AbandonCleanupAsync(context, combat, failedShop, new InvalidOperationException(failedShop.Failure));
                _cleanup.CheckLifeAfterYield = true;
            }
            if (_cleanup.CheckLifeAfterYield && !scheduledCleanup)
            {
                var recoveryDelay = await owner._stationaryCombat.TickPlayerLifeGuardAsync(
                    context, plan, semi, combat, settings.MainMode == AccountMainMode.CustomCombat).ConfigureAwait(false);
                if (recoveryDelay.HasValue)
                    return new(WorkerFlow.PlayerRecovery, recoveryDelay.Value);
                _cleanup.CheckLifeAfterYield = false;
            }

            var foodCombatActive = FoodMaintenanceController.HasWork(combat);
            if (settings.MainMode == AccountMainMode.SemiAuto &&
                (settings.Maintenance.AutoDrinkEnabled || settings.Maintenance.AutoFoodEnabled))
                foodCombatActive |= (await context.Snapshots.ReadLockedTargetAsync().ConfigureAwait(false)).Value.IsMonsterAlive;
            _food.ObserveCombat(settings.Maintenance, foodCombatActive);

            // Verified sellout hands ownership back to the manager for Stop/Start.
            if (context.CleanupRequests.StandaloneShopRestartRequestId.HasValue)
                return Next(WorkerFlow.ShopRestart);

            await RefreshSharedSettingsAsync().ConfigureAwait(false);
            if (await owner._stationaryCombat.TryTickTownReturnAsync(context, plan, semi, combat)
                .ConfigureAwait(false) is { } townReturnDelay)
                return new(WorkerFlow.TownReturn, townReturnDelay);

            if (await TryTickCleanupAsync().ConfigureAwait(false) is { } cleanup)
                return cleanup;

            return await TickActiveWorkAsync(foodCombatActive).ConfigureAwait(false);
        }

        private async Task<bool> HoldForGameExitAsync()
        {
            if (context.GameSessionRequests.Completed is not null) return true;
            if (context.GameSessionRequests.Current is not { } request) return false;
            if (exitSession is null) throw new InvalidOperationException("未配置退出游戏适配器。");

            var tick = await request.Exit.TickAsync(exitSession, async () =>
            {
                if (request.AfterWorldSnapshotStall)
                {
                    owner._stationaryCombat.StopWorkerBackgroundWork(context, combat);
                    await owner.ReleaseActiveInputAsync(context, combat).ConfigureAwait(false);
                }
                else
                {
                    if (_channel.AwaitingConfirmation) return false;
                    if (!await owner._stationaryCombat.PrepareCleanupTickAsync(context, plan, semi, combat)) return false;
                }
                if (jumpAssist is not null) await jumpAssist.StopAsync("game_exit");
                return true;
            }, context.StopToken);
            context.RuntimeStates.MarkCleanupProgress(context.Config.AccountName, tick.Message);
            if (tick.Completed)
            {
                context.GameSessionRequests.Complete(request);
                context.Logger.Info("game_exit.completed", new Dictionary<string, object?>
                    { ["account"] = context.Config.AccountName, ["requestId"] = request.Id,
                        ["operation"] = request.Operation.ToString() });
            }
            return request.AfterWorldSnapshotStall || !tick.YieldToCombat || !_channel.AwaitingConfirmation;
        }

        private async Task RefreshSharedSettingsAsync()
        {
            if ((sharedConfiguration is null && owner._pathStore is null) || DateTimeOffset.UtcNow < _nextSharedRefresh)
                return;
            _nextSharedRefresh = DateTimeOffset.UtcNow.AddSeconds(2);
            try
            {
                if (sharedConfiguration is not null)
                    await SharedConfigurationRefresh.RefreshAsync(sharedConfiguration, settings,
                        includeCleanup: context.CleanupRequests.Current is null, context.StopToken).ConfigureAwait(false);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                context.Logger.Warn("shared_configuration.refresh_failed", new Dictionary<string, object?>
                    { ["account"] = context.Config.AccountName, ["error"] = error.Message });
                context.RuntimeStates.MarkWarning(context.Config.AccountName, "共享配置刷新失败：" + error.Message);
            }
            await owner.RefreshRevivePathMonsterKillPrioritiesAsync(context, settings).ConfigureAwait(false);
        }

        private async Task<WorkerTick?> TryTickCleanupAsync()
        {
            if (owner._cleanupWorkflow is null) return null;
            await QueueAutomaticCleanupAsync();
            if (context.CleanupRequests.Current is not { } request) return null;
            var result = await CleanupRequestRunner.RunAsync(context, combat, request, _cleanup,
                new CleanupRequestActions(owner, context, plan, semi, combat, jumpAssist));
            return result == CleanupRequestTickResult.RestartPending
                ? new(WorkerFlow.ShopRestart, TimeSpan.Zero)
                : Next(WorkerFlow.Cleanup);
        }

        private async Task QueueAutomaticCleanupAsync()
        {
            var now = DateTimeOffset.UtcNow;
            if (context.CleanupRequests.Current is not null || now < _cleanup.NextCheck ||
                now < context.CleanupRequests.AutomaticRetryAfter || combat.Fighting || combat.LootAfterKill.Active ||
                combat.TopLevelState != StationaryCombatTopLevelState.Normal) return;

            _cleanup.NextCheck = now.AddSeconds(2);
            if (await NpcArrowPurchaseSequence.NeededAsync(context, duringCleanup: false))
            {
                context.CleanupRequests.Request(settings, manual: false, arrowRestock: true);
                context.Logger.Info("arrow_restock.requested", new Dictionary<string, object?>
                    { ["account"] = context.Config.AccountName });
                return;
            }

            var maintenance = settings.Maintenance;
            var grocery = maintenance.CleanupWorkflow.Mode == CleanupMode.GroceryShop;
            if (!maintenance.BagCleanupEnabled || maintenance.BagCleanupThreshold <= 0 ||
                now < context.CleanupRequests.BackpackRetryAfter || (!grocery && !maintenance.CleanupWorkflow.NpcCleanup)) return;

            var bag = (await context.Snapshots.ReadInventoryAsync()).Value;
            var capacity = (await context.Snapshots.ReadInventoryCapacityAsync()).Value;
            if (BagCleanupController.CountFreeSlots(bag, capacity) >= maintenance.BagCleanupThreshold) return;
            if (grocery)
            {
                context.CleanupRequests.Request(settings, manual: false, resetsCooldown: false, allowNpcSell: false,
                    groceryTrigger: GroceryShopTrigger.Backpack);
                return;
            }

            var automatic = settings.Clone();
            var fullCleanupAllowed = now - _cleanup.LastCleanup >= BagCleanupController.FullCleanupCooldown;
            if (!fullCleanupAllowed &&
                (!automatic.Maintenance.CleanupWorkflow.NpcCleanup ||
                 BagCleanupItemMatcher.SelectDiscardItems(bag, automatic.Maintenance, includeGreenArmorFallback: true).Count == 0))
                automatic.Maintenance.CleanupWorkflow.NpcCleanup = false;
            if (automatic.Maintenance.CleanupWorkflow.NpcCleanup)
                context.CleanupRequests.Request(automatic, manual: false, resetsCooldown: fullCleanupAllowed, allowNpcSell: fullCleanupAllowed);
        }

        private async Task<TimeSpan?> TickFixedChannelAsync()
        {
            var delay = owner._fixedChannel is null
                ? null
                : await owner._fixedChannel.TickAsync(context, settings, _channel, combat,
                    () => owner._stationaryCombat.PrepareForChannelSwitchAttemptAsync(context, semi, combat))
                    .ConfigureAwait(false);
            await owner._stationaryCombat.SetChannelSwitchPendingAsync(context, combat, _channel.WaitingForPeace)
                .ConfigureAwait(false);
            if (delay.HasValue && jumpAssist is not null)
                await jumpAssist.StopAsync("fixed_channel_correction").ConfigureAwait(false);
            return delay;
        }

        private async Task<WorkerTick> TickActiveWorkAsync(bool foodCombatActive)
        {
            var mainMode = settings.MainMode;
            var isStationary = mainMode == AccountMainMode.CustomCombat && settings.CombatMode == AccountCombatMode.Stationary;
            var isPath = mainMode == AccountMainMode.CustomCombat && settings.CombatMode == AccountCombatMode.Path;
            if (await TickFixedChannelAsync().ConfigureAwait(false) is { } channelDelay)
                return new(WorkerFlow.ChannelTransition, channelDelay);

            if (await owner._stationaryCombat.TickPlayerLifeGuardAsync(context, plan, semi, combat, isStationary || isPath)
                .ConfigureAwait(false) is { } lifeDelay)
            {
                if (jumpAssist is not null) await jumpAssist.StopAsync("player_life_guard").ConfigureAwait(false);
                if (combat.DeathRecovery.RevivePathLeaderSiphonActive)
                    lifeDelay = await TickReviveSupportAsync(lifeDelay, mainMode, isStationary, isPath).ConfigureAwait(false);
                return new(WorkerFlow.PlayerRecovery, lifeDelay);
            }

            if (await owner._stationaryCombat.TryTickChannelSwitchWaitAsync(context, plan, semi, combat)
                .ConfigureAwait(false) is { } waitDelay)
            {
                if (jumpAssist is not null && !combat.Fighting)
                    await jumpAssist.StopAsync("fixed_channel_wait").ConfigureAwait(false);
                return new(WorkerFlow.ChannelPeace, waitDelay);
            }

            if (await _food.TickAsync(context, combat,
                () => owner._stationaryCombat.PrepareForChannelSwitchAttemptAsync(context, semi, combat, "food_maintenance"),
                () => foodCombatActive || context.CleanupRequests.Current is not null ||
                      _channel.WaitingForPeace || _channel.AwaitingConfirmation).ConfigureAwait(false))
                return Next(WorkerFlow.FoodMaintenance);

            if (isStationary && plan.UsesSpiritmasterAutoLogic &&
                await owner._stationaryCombat.TryPrepareStartupReturnAsync(context, plan, semi, combat)
                    .ConfigureAwait(false) is { } startupDelay)
                return new(WorkerFlow.StartupReturn, startupDelay);

            if (await owner._semiAuto.EnsureSpiritmasterPetAsync(context, plan, semi,
                beforeSummonKeyPress: () => owner.ReleaseActiveInputAsync(context, combat),
                handleSummonRetryDefense: () => owner._stationaryCombat.TryHandleCoordinatedSummonRetryDefenseAsync(
                    context, plan, semi, combat)).ConfigureAwait(false))
                return Next(WorkerFlow.PetSummon);

            var team = await TickTeamAsync().ConfigureAwait(false);
            if (team is { ShouldSkipNormalWork: true })
                return new(WorkerFlow.Team, team.Value.Delay);
            return new(WorkerFlow.NormalWork, await TickNormalWorkAsync(mainMode, isStationary, isPath).ConfigureAwait(false));
        }

        private async Task<TimeSpan> TickReviveSupportAsync(TimeSpan delay, AccountMainMode mainMode, bool isStationary, bool isPath)
        {
            var team = await TickTeamAsync().ConfigureAwait(false);
            if (team is { ShouldSkipNormalWork: true }) return team.Value.Delay;
            if (team is null && !combat.LootAfterKill.Active) return delay;
            if (await owner._semiAuto.EnsureSpiritmasterPetAsync(context, plan, semi,
                beforeSummonKeyPress: () => owner.ReleaseActiveInputAsync(context, combat)).ConfigureAwait(false))
                return context.Options.TickInterval;
            return await TickNormalWorkAsync(mainMode, isStationary, isPath)
                .ConfigureAwait(false);
        }

        private async Task<TeamWorkerTickResult?> TickTeamAsync()
        {
            if (combat.LootAfterKill.Active) return null;

            if (owner._teamSupport is not null && IsTeamSupportEnabled(settings))
            {
                var result = await owner._teamSupport.TickAsync(context, _teamSupport, combat, semi).ConfigureAwait(false);
                return new(result.ShouldSkipNormalWork, result.Delay);
            }
            if (owner._teamOutput is not null && IsTeamOutputEnabled(settings))
            {
                var result = await owner._teamOutput.TickAsync(context, _teamOutput, combat).ConfigureAwait(false);
                return new(result.ShouldSkipNormalWork, result.Delay);
            }
            return null;
        }

        private async Task<TimeSpan> TickNormalWorkAsync(AccountMainMode mainMode, bool isStationary, bool isPath)
        {
            if (mainMode == AccountMainMode.SemiAuto)
                return await owner._semiAuto.TickAsync(context, plan, semi).ConfigureAwait(false);
            if (isStationary)
                return await owner._stationaryCombat.TickAsync(context, plan, semi, combat).ConfigureAwait(false);
            if (isPath)
                return await owner._stationaryCombat.TickPathAsync(context, plan, semi, combat).ConfigureAwait(false);

            if (context.Options.PollPlayerSnapshot)
            {
                await context.Snapshots.ReadPlayerAsync().ConfigureAwait(false);
                context.RuntimeStates.ClearWarning(context.Config.AccountName);
            }
            return context.Options.TickInterval;
        }

        private readonly record struct TeamWorkerTickResult(bool ShouldSkipNormalWork, TimeSpan Delay);

        private WorkerTick Next(WorkerFlow flow) => new(flow, context.Options.TickInterval);

        private async Task RecoverReadBudgetAsync(SnapshotReadBudgetExceededException error)
        {
            _cleanup.CheckLifeAfterYield = true;
            // A transaction may already have been submitted: never replay the workflow.
            await owner.ReleaseActiveInputAsync(context, combat).ConfigureAwait(false);
            if (_cleanup.OperationActive && context.CleanupRequests.Current is { } interrupted)
            {
                context.Logger.Warn("cleanup_workflow.operation_timeout", new Dictionary<string, object?>
                    { ["account"] = context.Config.AccountName, ["channel"] = error.Channel });
                await AbandonInterruptedCleanupAsync(interrupted, error, markFullCleanupCooldown: true);
            }
            else if (error.Channel == "world_objects" && error.AwaitingFirstPublication &&
                     !_channel.AwaitingConfirmation && context.CleanupRequests.Current is null &&
                     !context.CleanupRequests.StandaloneShopRestartRequestId.HasValue)
            {
                context.StopToken.ThrowIfCancellationRequested();
                if (context.GameSessionRequests.RequestWorldSnapshotRestart() is { } requestId)
                {
                    context.RuntimeStates.MarkWarning(context.Config.AccountName, "周围对象数据尚未就绪，等待自动恢复。");
                    context.Logger.Warn("worker.world_snapshot.restart_requested", new Dictionary<string, object?>
                        { ["account"] = context.Config.AccountName, ["requestId"] = requestId });
                }
            }
            context.Logger.Info("worker.read_budget.yield", new Dictionary<string, object?>
                { ["account"] = context.Config.AccountName, ["waitMs"] = 2000 });
        }

        private async Task RecoverFailedTickAsync(Exception error)
        {
            _cleanup.CheckLifeAfterYield = true;
            if (context.CleanupRequests.Current is { } interrupted)
            {
                await AbandonInterruptedCleanupAsync(interrupted, error);
                return;
            }
            context.Logger.Error("worker.tick.failed_continuing", error,
                new Dictionary<string, object?> { ["account"] = context.Config.AccountName });
            context.RuntimeStates.MarkWarning(context.Config.AccountName, "本次操作失败，返回主流程：" + error.Message);
            await owner.ReleaseFailedBranchInputAsync(context, combat);
        }

        private Task AbandonInterruptedCleanupAsync(CleanupRequest request, Exception error, bool markFullCleanupCooldown = false)
        {
            _cleanup.NextCheck = DateTimeOffset.UtcNow.AddSeconds(30);
            if (markFullCleanupCooldown) _cleanup.LastCleanup = DateTimeOffset.UtcNow;
            if (request.GroceryTrigger == GroceryShopTrigger.Scheduled)
                _cleanup.NextScheduledAttempt = _cleanup.NextCheck;
            return owner.AbandonCleanupAsync(context, combat, request, error);
        }
    }
}
