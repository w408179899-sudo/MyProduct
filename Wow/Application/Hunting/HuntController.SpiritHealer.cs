using Wow.Core.Hunting;
using Wow.Core.Paths;

namespace Wow.Application.Hunting;

internal sealed partial class HuntController
{
    private static readonly TimeSpan SpiritHealerRetry = TimeSpan.FromSeconds(2);
    private bool? _recoveryEquipmentBroken;
    private DateTimeOffset _nextRecoveryEquipmentRead;
    private DateTimeOffset _nextSpiritHealerAction;
    private Guid _facedSpiritHealer;
    private HuntSpiritHealer? _interactedSpiritHealer;
    private SpiritHealerProgress _spiritHealerProgress;

    private void ResetSpiritHealer()
    {
        _recoveryEquipmentBroken = null;
        _nextRecoveryEquipmentRead = default;
        _nextSpiritHealerAction = default;
        _facedSpiritHealer = default;
        _interactedSpiritHealer = null;
        _spiritHealerProgress = SpiritHealerProgress.None;
    }

    private async Task ReadRecoveryEquipmentAsync(HuntWorld frame, CancellationToken token)
    {
        if (_recoveryEquipmentBroken.HasValue || _clock.GetUtcNow() < _nextRecoveryEquipmentRead ||
            game is not ISpiritHealerRecoverySession recovery) return;
        _nextRecoveryEquipmentRead = _clock.GetUtcNow() + SpiritHealerRetry;
        _recoveryEquipmentBroken = await recovery.TryReadBrokenEquipmentForRecoveryAsync(frame, token).ConfigureAwait(false);
        if (_recoveryEquipmentBroken == true)
            logger.Info("hunt.spirit_healer.required");
    }

    private async Task<bool> TickSpiritHealerAsync(HuntWorld frame, CancellationToken token)
    {
        if (game is not ISpiritHealerRecoverySession recovery) return false;
        await ReadRecoveryEquipmentAsync(frame, token).ConfigureAwait(false);
        if (_recoveryEquipmentBroken == false) return false;
        if (_recoveryEquipmentBroken is null) return true;

        SetRecoveryPhase(HuntState.SpiritHealer);
        if (_spiritHealerProgress == SpiritHealerProgress.ResurrectionRequested) return true;
        if (_interactedSpiritHealer is { } interacted && interacted.InReach(frame) &&
            await AdvanceSpiritHealerAsync(recovery, frame, interacted, token).ConfigureAwait(false)) return true;
        if (_spiritHealerProgress != SpiritHealerProgress.None) return true;

        if (_clock.GetUtcNow() < _nextSpiritHealerAction) return true;
        _nextSpiritHealerAction = _clock.GetUtcNow() + SpiritHealerRetry;
        if (await recovery.TryReadSpiritHealerAsync(frame, token).ConfigureAwait(false) is not { } healer ||
            healer.Session != frame.Session)
        {
            logger.Info("hunt.spirit_healer.unavailable");
            return true;
        }

        if (!healer.InReach(frame))
        {
            _facedSpiritHealer = default;
            await ReachSpiritHealerAsync(frame, healer, token).ConfigureAwait(false);
            return true;
        }

        if (_interactedSpiritHealer?.Id != healer.Id &&
            await AdvanceSpiritHealerAsync(recovery, frame, healer, token).ConfigureAwait(false)) return true;
        if (!healer.IsInteractionTarget)
        {
            if (_facedSpiritHealer != healer.Id &&
                await game.FaceAsync(frame, healer.Position, (world, _) => Task.FromResult(healer.InReach(world)), token)
                    .ConfigureAwait(false) == HuntMove.Arrived)
            {
                _facedSpiritHealer = healer.Id;
                _nextSpiritHealerAction = default;
            }
            return true;
        }
        if (await recovery.TryInteractWithSpiritHealerAsync(frame, healer, token).ConfigureAwait(false))
        {
            _interactedSpiritHealer = healer;
            logger.Info("hunt.spirit_healer.interacted", new Dictionary<string, object?> { ["entryId"] = healer.EntryId });
        }
        return true;
    }

    private async Task<bool> AdvanceSpiritHealerAsync(ISpiritHealerRecoverySession recovery, HuntWorld frame,
        HuntSpiritHealer healer, CancellationToken token)
    {
        var progress = await recovery.TryAdvanceSpiritHealerAsync(frame, healer, _spiritHealerProgress, token)
            .ConfigureAwait(false);
        if (progress == SpiritHealerProgress.None) return false;
        _interactedSpiritHealer = healer;
        _spiritHealerProgress = progress;
        logger.Info(progress switch
        {
            SpiritHealerProgress.OptionSelected => "hunt.spirit_healer.option_selected",
            SpiritHealerProgress.WarningAccepted => "hunt.spirit_healer.warning_accepted",
            _ => "hunt.spirit_healer.revive_requested"
        });
        return true;
    }

    private async Task ReachSpiritHealerAsync(HuntWorld frame, HuntSpiritHealer healer, CancellationToken token)
    {
        var route = navigation?.PlanNear(frame.Position, healer.Position, HuntSpiritHealer.InteractReach, token);
        if (route is null || route.MapId != frame.Position.MapId || route.Waypoints.Count == 0) return;
        var current = await game.ReadWorldAsync(token).ConfigureAwait(false);
        if (current.Session != frame.Session || current.Life != HuntLife.Ghost ||
            PathRecordingBuffer.Distance(route.Start, current.Position.Point) > 1.5) return;
        var walk = route.ToWalkRequest(settings.NavigationReach) with { SmoothGround = null };
        var result = await MoveAsync(current, walk,
            (world, _) => Task.FromResult(world.Session == frame.Session && world.Life == HuntLife.Ghost), token).ConfigureAwait(false);
        if (result == HuntMove.Arrived) _nextSpiritHealerAction = default;
    }
}
