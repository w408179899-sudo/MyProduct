using System.Diagnostics;
using Wow.Core.Common;
using Wow.Core.Hunting;
using Wow.Core.Paths;

namespace Wow.Infrastructure.Vmm;

internal sealed partial class WowSkillSnapshotProvider
{
    internal sealed class LootInputTrace
    {
        internal string? BlockReason { get; private set; }
        internal string? Device;
        internal long? SentAt;
        internal OperationResult? Reply;
        internal Exception? Interruption;

        internal bool Block(string reason)
        {
            BlockReason = reason;
            return false;
        }
    }

    private void LogLootInput(HuntLoot expected, HuntLootAction action, PublishedWowSnapshot<HuntLoot>? observed,
        LootInputTrace trace, bool entered)
    {
        var loot = observed?.Value ?? expected;
        var stamp = observed?.Stamp;
        var result = trace.Interruption is not null ? "interrupted" : trace.BlockReason is not null ? "blocked" :
            trace.Reply?.Success == true ? "acknowledged" : "unacknowledged";
        var fields = new Dictionary<string, object?>
        {
            ["processId"] = loot.Session.ProcessId, ["mapId"] = loot.Session.Map,
            ["target"] = loot.Id, ["selectedId"] = loot.Selected, ["softInteract"] = loot.SoftInteract,
            ["action"] = action.ToString(), ["key"] = action == HuntLootAction.StepAway ? "W" : HuntWorld.InteractionKey,
            ["stage"] = !entered ? "device" : trace.SentAt.HasValue ? "keyboard" : "preflight",
            ["result"] = result, ["reason"] = trace.BlockReason ?? trace.Interruption?.GetType().Name,
            ["snapshotSource"] = stamp is null ? "expected" : "preflight",
            ["sessionGeneration"] = stamp?.Generation, ["snapshotVersion"] = stamp?.Version,
            ["submittedVersion"] = trace.SentAt.HasValue ? stamp?.Version : null,
            ["distance"] = loot.Corpse is { } corpse ? PathRecordingBuffer.Distance(loot.Position.Point, corpse.Position) : null,
            ["lootable"] = loot.Corpse?.Lootable, ["skinnable"] = loot.Corpse?.Skinnable,
            ["busy"] = loot.Busy, ["windowOpen"] = loot.WindowOpen, ["ownWindow"] = loot.OwnWindow,
            ["itemId"] = loot.Limit?.EntryId, ["carried"] = loot.Limit?.Carried, ["maximum"] = loot.Limit?.Maximum,
            ["inputDevice"] = trace.Device, ["error"] = trace.Interruption?.Message ?? trace.Reply?.Error,
            ["elapsedMs"] = trace.SentAt is { } start ? Stopwatch.GetElapsedTime(start).TotalMilliseconds : null
        };
        if (result == "acknowledged") logger.Info("hunt.loot.input", fields);
        else logger.Warn("hunt.loot.input", fields);
    }

    // Cache only the last diagnostic signature. Every published value still reaches the caller.
    private sealed record LootFeedbackLog(WowSnapshotStamp Submitted, bool? Lootable, bool? Skinnable,
        bool? WindowOpen, bool? OwnWindow, bool? Busy, bool? Skinning);
    private LootFeedbackLog? _lastLootFeedbackLog;

    private void LogLootFeedback(WowSnapshotStamp submitted, PublishedWowSnapshot<HuntLoot>? publication)
    {
        var loot = publication?.Value;
        var current = new LootFeedbackLog(submitted, loot?.Corpse?.Lootable, loot?.Corpse?.Skinnable,
            loot?.WindowOpen, loot?.OwnWindow, loot?.Busy, loot?.Skinning);
        if (Interlocked.Exchange(ref _lastLootFeedbackLog, current) == current) return;
        logger.Info("hunt.loot.feedback", new Dictionary<string, object?>
        {
            ["target"] = submitted.Partition, ["sessionGeneration"] = submitted.Generation,
            ["submittedVersion"] = submitted.Version, ["snapshotVersion"] = publication?.Stamp.Version,
            ["processId"] = loot?.Session.ProcessId, ["mapId"] = loot?.Session.Map,
            ["result"] = loot is null ? "no_matching_publication" : "observed",
            ["corpsePresent"] = loot is null ? null : loot.Corpse is not null,
            ["lootable"] = current.Lootable, ["skinnable"] = current.Skinnable,
            ["windowOpen"] = current.WindowOpen, ["ownWindow"] = current.OwnWindow,
            ["busy"] = current.Busy, ["skinning"] = current.Skinning
        });
    }
}
