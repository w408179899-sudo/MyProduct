using System.Collections.Immutable;
using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Skills;
using Wow.Infrastructure.Input;
using static System.Buffers.Binary.BinaryPrimitives;
using static Wow.Infrastructure.Vmm.WowSkillMemory;

namespace Wow.Infrastructure.Vmm;

internal interface IWowHuntCareObservationSource
{
    SkillObservation<HuntCareSnapshot> ObserveCare(SkillGameSession session, CancellationToken token);
}

internal sealed partial class WowSkillReader
{
    private readonly CareRule[] _careRules = care?.Rules.Where(rule => rule.IsConfigured).ToArray() ?? [];
    private readonly CareAction[] _careActions = care?.Rules.Where(rule => rule.IsConfigured)
        .Select(rule => rule.Action).Distinct().ToArray() ?? [];

    public SkillObservation<HuntCareSnapshot> ObserveCare(SkillGameSession session, CancellationToken token)
    {
        var hunt = HuntLayout(session);
        var layout = _memory.Layout;
        var now = ReadUInt32LittleEndian(_memory.Relative(layout.GameClock, 4));
        var snapshot = _units.ReadCare(session, hunt, _petCombat!, _careRules, care?.Rest, now, token);
        if (snapshot.Life != HuntLife.Alive) return new(snapshot, true);

        var keys = ImmutableDictionary.CreateBuilder<CareAction, string?>();
        if (_careActions.Length != 0)
        {
            try { ReadCareKeys(now, keys, token); }
            catch (Exception error) when (IsReadIssue(error)) { keys.Clear(); }
        }
        var complete = WowSkillSnapshotProvider.HasCareVitals(snapshot) && keys.Count == _careActions.Length;
        return new(snapshot with { ReadyKeys = keys.ToImmutable() }, complete)
        {
            RequiredCareActionCount = _careActions.Length,
            Issue = complete ? null : "维护快照采集未完整确认血蓝、光环或动作栏按键。"
        };
    }

    private void ReadCareKeys(uint now, ImmutableDictionary<CareAction, string?>.Builder keys, CancellationToken token)
    {
        var cooldowns = ReadCooldowns(token);
        var page = ReadPage();
        var layout = _memory.Layout;
        var actions = _memory.Relative(layout.ActionSlots, ActionBytes);
        var requirements = _memory.Relative(layout.ActionRequirements, SlotCount);
        var resources = _memory.Relative(layout.ActionResources, SlotCount);
        var gcd = cooldowns.Any(row => row.GlobalCategory != 0 &&
            SkillCooldown.IsActive(now, row.GlobalStart, row.GlobalDuration));
        foreach (var action in _careActions)
        {
            token.ThrowIfCancellationRequested();
            var skill = action.Method == CareMethod.Skill;
            if (page.Special || skill && gcd || action.ActionId != 0 && IsCareOnCooldown(action, skill, now, cooldowns))
            {
                keys[action] = null;
                continue;
            }
            if (action.Key.Length != 0)
            {
                keys[action] = KmBoxNetKeyboardInput.SupportsKey(action.Key) ? action.Key : null;
                continue;
            }
            try
            {
                keys[action] = FindKey(action.ActionId, page.Page, actions, requirements, resources, token,
                    skill ? SkillBarActionKind.Spell : SkillBarActionKind.Item).Key;
            }
            catch (Exception error) when (IsReadIssue(error)) { }
        }
        Require(ReadPage() == page && _memory.Relative(layout.ActionSlots, ActionBytes).AsSpan().SequenceEqual(actions),
            "维护动作栏读取期间发生变化。");
    }

    private bool IsCareOnCooldown(CareAction action, bool skill, uint now, ImmutableArray<SkillCooldown> cooldowns) => skill
        ? cooldowns.Any(row => row.Blocks(now, action.ActionId, _cooldownCategories.GetValueOrDefault(action.ActionId)))
        : cooldowns.Any(row => row.ItemId == action.ActionId && (row.Held ||
            SkillCooldown.IsActive(now, row.Start, row.Duration) ||
            SkillCooldown.IsActive(now, row.CategoryStart, row.CategoryDuration)));
}
