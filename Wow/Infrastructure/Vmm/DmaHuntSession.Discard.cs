using System.Drawing;
using Wow.Core.Accounts;
using Wow.Core.Input;
using Wow.Core.Inventory;
using Wow.Core.Skills;

namespace Wow.Infrastructure.Vmm;

internal sealed partial class DmaHuntSession
{
    internal BagFilterSettings DiscardRules { get; init; } = new();
    internal IReadOnlySet<Guid>? ApprovedQuestDiscards { get; init; }
    private readonly HashSet<Guid> _discardSubmitted = [];

    private async Task<BagItem?> FindDiscardAsync(SkillGameSession session, CancellationToken token)
    {
        var rules = snapshots.CurrentRules(DiscardRules);
        if (rules.Discard.Count == 0) return null;
        var current = await snapshots.ReadDiscardCandidatesAsync(session, token).ConfigureAwait(false);
        return current.FirstOrDefault(item =>
            !_discardSubmitted.Contains(item.Id) && item.Name is not null &&
            rules.MatchListedRule(item.Name) == BagRuleKind.Discard);
    }

    private async Task<bool> DiscardAsync(SkillGameSession session, BagFilterSettings filter, BagItem item,
        EquipmentUi ui, CancellationToken token, bool allowQuestLoss = false)
    {
        if (_discardSubmitted.Contains(item.Id) || ui.Blocked || ui.CharacterShown ||
            ui.Find(item) is not { } slot) return false;
        var screen = ui.Cursor.Bounds;
        var outside = new Rectangle(screen.Left + screen.Width / 3 - 6, screen.Top + screen.Height / 2 - 6, 12, 12);
        if (ui.Bags.Any(b => Rectangle.Inflate(b.Bounds, 40, 40).IntersectsWith(outside))) return false;
        await MoveToInventoryControlAsync(session, slot.Bounds, token).ConfigureAwait(false);
        WowSnapshotStamp? hover = null;
        for (var attempt = 0; ; attempt++)
        {
            var view = await snapshots.ReadDiscardUiAsync(session, hover, token).ConfigureAwait(false);
            if (view is null || view.Value.Blocked) return false;
            if (view.Value.IsHovering(item, slot.Bounds)) break;
            if (attempt >= 4) return false;
            hover = view.Stamp;
            await Task.Delay(65, token).ConfigureAwait(false);
        }

        WowSnapshotStamp boundary = default;
        var down = false;
        try
        {
            if (!await snapshots.TryDiscardStepAsync(session, filter, item, slot.Bounds, null, null, false,
                async (stamp, _, ct) =>
                {
                    boundary = stamp;
                    down = (await input.MouseDownAsync(InputMouseButton.Left, ct).ConfigureAwait(false)).Success;
                }, token).ConfigureAwait(false) || !down) return false;
            await Task.Delay(120, token).ConfigureAwait(false);
            await MoveToInventoryControlAsync(session, outside, token).ConfigureAwait(false);
        }
        finally
        {
            if (boundary != default)
            {
                using var release = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                if (!(await input.MouseUpAsync(InputMouseButton.Left, release.Token).ConfigureAwait(false)).Success)
                {
                    down = false;
                    await ReleaseAsync(release.Token).ConfigureAwait(false);
                }
            }
        }
        if (!down) return false;
        var clickedOutside = false;
        PublishedWowSnapshot<EquipmentUi>? state = null;
        for (var attempt = 0; attempt < 8; attempt++)
        {
            await Task.Delay(attempt == 0 ? 150 : 80, token).ConfigureAwait(false);
            state = await snapshots.ReadDiscardUiAsync(session, boundary, token).ConfigureAwait(false);
            if (state is null || !state.Stamp.IsAfter(boundary)) return false;
            if (state.Value.Discard != null) break;
            boundary = state.Stamp;
            if (!state.Value.HoldingItem || clickedOutside) continue;
            if (!await snapshots.TryDiscardStepAsync(session, filter, item, outside, null, state.Stamp, false,
                async (stamp, _, ct) =>
                {
                    boundary = stamp;
                    clickedOutside = true;
                    await ClickInventoryAsync(InputMouseButton.Left, ct).ConfigureAwait(false);
                }, token).ConfigureAwait(false)) return false;
        }
        if (state?.Value.Discard is not { } prompt || !prompt.Matches(item))
        {
            Log("hunt.discard.prompt_unverified");
            return false;
        }
        var target = prompt.Target(allowQuestLoss);
        await MoveToInventoryControlAsync(session, target, token).ConfigureAwait(false);
        WowSnapshotStamp sent = default;
        if (!await snapshots.TryDiscardStepAsync(session, filter, item, target, prompt, state.Stamp, allowQuestLoss,
            async (_, inventory, ct) =>
            {
                sent = inventory;
                _discardSubmitted.Add(item.Id);
                Log(target == prompt.Cancel ? "hunt.discard.quest_skipped" : "hunt.discard.sent");
                await ClickInventoryAsync(InputMouseButton.Left, ct).ConfigureAwait(false);
            }, token).ConfigureAwait(false)) return false;
        if (target == prompt.Cancel) return false;
        for (var attempt = 0; attempt < 12; attempt++)
        {
            await Task.Delay(100, token).ConfigureAwait(false);
            var next = await snapshots.ReadDiscardInventoryAsync(session, sent, token).ConfigureAwait(false);
            if (next is null || !next.Stamp.IsAfter(sent)) break;
            if (next.Value.Id == item.Id && next.Value.Item is null)
            {
                Log("hunt.discard.confirmed");
                return true;
            }
            sent = next.Stamp;
        }
        Log("hunt.discard.unconfirmed");
        return false;

        void Log(string name) => logger?.Info(name, new Dictionary<string, object?>
        {
            ["item"] = item.Name, ["itemId"] = item.Id, ["bag"] = item.Bag, ["slot"] = item.Slot, ["quantity"] = item.Quantity
        });
    }
}
