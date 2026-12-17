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
    SkillObservation<HuntCareSnapshot> ObserveCareFeedback(SkillGameSession session, CareRule? rule,
        CareRestSettings? rest, CancellationToken token) => ObserveCare(session, token);
    SkillObservation<HuntCareSnapshot> ObserveCareInput(SkillGameSession session, CareAction action, CancellationToken token) =>
        ObserveCare(session, token);
}

internal sealed partial class WowSkillReader
{
    private readonly CareRule[] _careRules = care?.Rules.Where(rule => rule.IsConfigured).ToArray() ?? [];
    private readonly CareAction[] _careActions = care?.Rules.Where(rule => rule.IsConfigured)
        .Select(rule => rule.Action).Distinct().ToArray() ?? [];

    public SkillObservation<HuntCareSnapshot> ObserveCare(SkillGameSession session, CancellationToken token) =>
        ObserveCareCore(session, token);

    public SkillObservation<HuntCareSnapshot> ObserveCareFeedback(SkillGameSession session, CareRule? rule,
        CareRestSettings? rest, CancellationToken token)
    {
        var hunt = HuntLayout(session);
        var now = ReadUInt32LittleEndian(_memory.Relative(_memory.Layout.GameClock, 4));
        var recovering = rest is not null || rule?.Action.Method == CareMethod.Food;
        var snapshot = _units.ReadCare(session, hunt, _petCombat!, rule is null ? [] : [rule], rest, now, token,
            out var selected, readSelectedLivingTarget: recovering);
        if (recovering && snapshot.Life == HuntLife.Alive && !snapshot.InCombat)
            Require(selected.HasValue, "恢复期间未核实当前战斗目标。");
        // No action-bar or cooldown scan for an already submitted action.
        return new(snapshot, false) { SelectedLivingTarget = selected };
    }

    public SkillObservation<HuntCareSnapshot> ObserveCareInput(SkillGameSession session, CareAction action, CancellationToken token) =>
        ObserveCareCore(session, token, action);

    private SkillObservation<HuntCareSnapshot> ObserveCareCore(SkillGameSession session, CancellationToken token, CareAction? input = null)
    {
        var hunt = HuntLayout(session);
        var layout = _memory.Layout;
        var now = ReadUInt32LittleEndian(_memory.Relative(layout.GameClock, 4));
        var rules = input is null ? _careRules : _careRules.Where(rule => rule.Action == input).ToArray();
        var requestedActions = input is null ? _careActions : [input];
        var snapshot = _units.ReadCare(session, hunt, _petCombat!, rules, input is null ? care?.Rest : null, now, token,
            out var selectedLivingTarget, readSelectedLivingTarget: input is null || rules.Any(rule => rule.Timing != CareTiming.Always));
        if (snapshot.Life != HuntLife.Alive) return new(snapshot, true);
        if (input is not null)
            snapshot = snapshot with
            {
                Player = snapshot.Player with { Mana = null, Auras = null },
                Pet = snapshot.Pet is { } pet ? pet with { Mana = null, Auras = null } : null
            };

        CareActionReadings? actions = null;
        string? issue = null;
        if (requestedActions.Length != 0)
        {
            try { actions = ReadCareActions(now, requestedActions, input is not null, token); }
            catch (Exception error) when (IsReadIssue(error)) { issue = error.Message; }
        }
        if (snapshot.ChannelSpell == CareRule.MendPetSpellId && snapshot.ChannelTiming is null && rules.Any(rule => rule.IsMendPet))
            issue ??= "治疗宠物引导起止时间尚未核实。";
        return new(snapshot, issue is null && WowSkillSnapshotProvider.HasCareVitals(snapshot) &&
            (actions is not null || _careActions.Length == 0))
        {
            RequiredCareActionCount = _careActions.Length,
            CareActions = actions,
            SelectedLivingTarget = selectedLivingTarget,
            Issue = issue
        };
    }

    private CareActionReadings ReadCareActions(uint now, CareAction[] requestedActions, bool inputOnly, CancellationToken token)
    {
        var cooldowns = ReadCooldowns(token);
        var page = ReadPage();
        var layout = _memory.Layout;
        var readSlots = !page.Special && requestedActions.Any(action => !action.UsesBagItem && action.Key.Length == 0);
        var actions = readSlots ? _memory.Relative(layout.ActionSlots, ActionBytes) : [];
        var requirements = readSlots && !inputOnly ? _memory.Relative(layout.ActionRequirements, SlotCount) : [];
        var resources = readSlots && !inputOnly ? _memory.Relative(layout.ActionResources, SlotCount) : [];
        var observedSlots = new List<int>();
        var bindings = ImmutableDictionary.CreateBuilder<CareAction, ImmutableArray<CareBindingReadings>>();
        foreach (var action in requestedActions)
        {
            token.ThrowIfCancellationRequested();
            if (page.Special) break;
            if (action.UsesBagItem) continue;
            if (action.Key.Length != 0)
            {
                bindings[action] = [new(1, 0, KmBoxNetKeyboardInput.SupportsKey(action.Key) ? action.Key : null, true)];
                continue;
            }
            try
            {
                bindings[action] = ReadCareBindings(action.ActionId);
            }
            catch (Exception error) when (IsReadIssue(error)) { }
        }
        Require(ReadPage() == page && (!readSlots || (inputOnly
                ? observedSlots.All(entry => _memory.Relative(layout.ActionSlots + (uint)(entry * 8), 8).AsSpan()
                    .SequenceEqual(actions.AsSpan(entry * 8, 8)))
                : _memory.Relative(layout.ActionSlots, ActionBytes).AsSpan().SequenceEqual(actions))),
            "维护动作栏读取期间发生变化。");
        return new(now, cooldowns, page.Special, requestedActions, bindings.ToImmutable());

        ImmutableArray<CareBindingReadings> ReadCareBindings(uint id)
        {
            var result = ImmutableArray.CreateBuilder<CareBindingReadings>();
            foreach (var slot in WowActionBindings.PlayerButtonSlots(page.Page))
            {
                var entry = slot - 1;
                if (DecodeAction(ReadUInt64LittleEndian(actions.AsSpan(entry * 8))) != (SkillBarActionKind.Spell, id)) continue;
                if (inputOnly) observedSlots.Add(entry);
                var requirement = inputOnly ? _memory.Relative(layout.ActionRequirements + (uint)entry, 1)[0] : requirements[entry];
                var resource = inputOnly ? _memory.Relative(layout.ActionResources + (uint)entry, 1)[0] : resources[entry];
                if (requirement == 0 || resource != 0)
                {
                    result.Add(new(requirement, resource, null, true));
                    continue;
                }
                try
                {
                    var (keys, complete) = _bindings.ObserveKeys(slot, page.Page, pet: false, token);
                    var key = keys.IsDefaultOrEmpty ? null : keys[0];
                    result.Add(new(requirement, resource, key, complete));
                    if (key is not null) break;
                }
                catch (Exception error) when (IsReadIssue(error))
                {
                    result.Add(new(requirement, resource, null, false));
                }
            }
            return result.ToImmutable();
        }
    }
}
