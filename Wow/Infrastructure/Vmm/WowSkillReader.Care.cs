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
    SkillObservation<HuntCareSnapshot> ObserveCareForRules(SkillGameSession session, CareRule[] rules,
        CareRestSettings? rest, CancellationToken token) => ObserveCare(session, token);
    SkillObservation<HuntCareSnapshot> ObserveCareFeedback(SkillGameSession session, CareRule? rule,
        CareRestSettings? rest, CancellationToken token) => ObserveCare(session, token);
    SkillObservation<HuntCareSnapshot> ObserveCareInput(SkillGameSession session, CareAction action, CancellationToken token) =>
        ObserveCare(session, token);
}

internal interface IWowCareActionSource
{
    IReadOnlyList<CareRule> CareRules { get; }
    CareActionReadings ReadCareActions(uint now, CareAction[] requestedActions, bool inputOnly, CancellationToken token);
}

internal sealed partial class WowSkillReader : IWowCareActionSource
{
    private CareRule[] _careRules = care?.Rules.Where(rule => rule.IsConfigured).ToArray() ?? [];
    public IReadOnlyList<CareRule> CareRules => _careRules;

    public SkillObservation<HuntCareSnapshot> ObserveCare(SkillGameSession session, CancellationToken token) =>
        ObserveCareCore(session, token);

    public SkillObservation<HuntCareSnapshot> ObserveCareForRules(SkillGameSession session, CareRule[] rules,
        CareRestSettings? rest, CancellationToken token) => ObserveCareCore(session, token, requested: rules, rest: rest);

    public SkillObservation<HuntCareSnapshot> ObserveCareFeedback(SkillGameSession session, CareRule? rule,
        CareRestSettings? rest, CancellationToken token)
    {
        var hunt = HuntLayout(session);
        var now = rule is { UsesAura: true } or { IsMendPet: true }
            ? ReadUInt32LittleEndian(_memory.Relative(_memory.Layout.GameClock, 4)) : 0u;
        var recovering = rest is not null || rule?.Action.Method == CareMethod.Food;
        var snapshot = _units.ReadCare(session, hunt, PetCombat(), rule is null ? [] : [rule], rest, now, token,
            out var selected, readSelectedLivingTarget: recovering);
        if (recovering && snapshot.Life == HuntLife.Alive && !snapshot.InCombat)
            Require(selected.HasValue, "恢复期间未核实当前战斗目标。");
        // No action-bar or cooldown scan for an already submitted action.
        return new(snapshot, false) { SelectedLivingTarget = selected };
    }

    public SkillObservation<HuntCareSnapshot> ObserveCareInput(SkillGameSession session, CareAction action, CancellationToken token) =>
        ObserveCareCore(session, token, action);

    private SkillObservation<HuntCareSnapshot> ObserveCareCore(SkillGameSession session, CancellationToken token, CareAction? input = null,
        CareRule[]? requested = null, CareRestSettings? rest = null)
    {
        var hunt = HuntLayout(session);
        var layout = _memory.Layout;
        var rules = input is null ? requested ?? _careRules : _careRules.Where(rule => rule.Action == input).ToArray();
        var now = input is null && rules.Length == 0 ? 0u :
            ReadUInt32LittleEndian(_memory.Relative(layout.GameClock, 4));
        var snapshot = _units.ReadCare(session, hunt, PetCombat(), rules, requested is not null ? rest : input is null ? care?.Rest : null, now, token,
            out var selectedLivingTarget, readSelectedLivingTarget: input is null || rules.Any(rule => rule.Timing != CareTiming.Always),
            recipientOnly: input is not null && rules.Any(rule => rule.IsMendPet));
        if (snapshot.Life != HuntLife.Alive) return new(snapshot, true);

        CareAction[] requestedActions = input is null || snapshot.Casting ? [] : [input];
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
            (actions is not null || requestedActions.Length == 0))
        {
            RequiredCareActionCount = requestedActions.Length,
            CareActions = actions,
            SelectedLivingTarget = selectedLivingTarget,
            Issue = issue
        };
    }

    public CareActionReadings ReadCareActions(uint now, CareAction[] requestedActions, bool inputOnly, CancellationToken token)
    {
        var page = ReadPage();
        var cooldowns = ReadBarCooldowns(_memory, token, page.Special, requestedActions);
        var layout = _memory.Layout;
        var readSlots = !page.Special && requestedActions.Any(action => !action.UsesBagItem && action.Key.Length == 0);
        var actions = readSlots ? ReadStartupSlots(page.Page, (offset, size) => _memory.Relative(layout.ActionSlots + (uint)offset, size)) : [];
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
                bindings[action] = ReadCareBindings(action);
            }
            catch (Exception error) when (IsReadIssue(error)) { }
        }
        Require(ReadPage() == page && (!readSlots || (inputOnly
                ? observedSlots.All(entry => _memory.Relative(layout.ActionSlots + (uint)(entry * 8), 8).AsSpan()
                    .SequenceEqual(actions.AsSpan(entry * 8, 8)))
                : ReadStartupSlots(page.Page, (offset, size) => _memory.Relative(layout.ActionSlots + (uint)offset, size)).AsSpan().SequenceEqual(actions))),
            "维护动作栏读取期间发生变化。");
        return new(now, cooldowns, page.Special, requestedActions, bindings.ToImmutable());

        ImmutableArray<CareBindingReadings> ReadCareBindings(CareAction action)
        {
            var result = ImmutableArray.CreateBuilder<CareBindingReadings>();
            foreach (var slot in WowActionBindings.PlayerButtonSlots(page.Page))
            {
                var entry = slot - 1;
                if (DecodeAction(ReadUInt64LittleEndian(actions.AsSpan(entry * 8))) != (SkillBarActionKind.Spell, action.ActionId)) continue;
                if (inputOnly) observedSlots.Add(entry);
                var requirement = _memory.Relative(layout.ActionRequirements + (uint)entry, 1)[0];
                // Mend Pet distinguishes insufficient resources even when other requirements fail.
                byte? resource = requirement != 0 || action.IsMendPetSkill
                    ? _memory.Relative(layout.ActionResources + (uint)entry, 1)[0] : null;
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
