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
        var snapshot = _units.ReadCare(session, hunt, _petCombat!, _careRules, care?.Rest, now, token, out var selectedLivingTarget);
        if (snapshot.Life != HuntLife.Alive) return new(snapshot, true);

        CareActionReadings? actions = null;
        if (_careActions.Length != 0)
        {
            try { actions = ReadCareActions(now, token); }
            catch (Exception error) when (IsReadIssue(error)) { }
        }
        return new(snapshot, WowSkillSnapshotProvider.HasCareVitals(snapshot) && (actions is not null || _careActions.Length == 0))
        {
            RequiredCareActionCount = _careActions.Length,
            CareActions = actions,
            SelectedLivingTarget = selectedLivingTarget
        };
    }

    private CareActionReadings ReadCareActions(uint now, CancellationToken token)
    {
        var cooldowns = ReadCooldowns(token);
        var page = ReadPage();
        var layout = _memory.Layout;
        var readSlots = !page.Special && _careActions.Any(action => !action.UsesBagItem && action.Key.Length == 0);
        var actions = readSlots ? _memory.Relative(layout.ActionSlots, ActionBytes) : [];
        var requirements = readSlots ? _memory.Relative(layout.ActionRequirements, SlotCount) : [];
        var resources = readSlots ? _memory.Relative(layout.ActionResources, SlotCount) : [];
        var bindings = ImmutableDictionary.CreateBuilder<CareAction, ImmutableArray<CareBindingReadings>>();
        foreach (var action in _careActions)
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
                bindings[action] = ReadCareBindings(action.ActionId, SkillBarActionKind.Spell);
            }
            catch (Exception error) when (IsReadIssue(error)) { }
        }
        Require(ReadPage() == page && (!readSlots || _memory.Relative(layout.ActionSlots, ActionBytes).AsSpan().SequenceEqual(actions)),
            "维护动作栏读取期间发生变化。");
        return new(now, cooldowns, page.Special, _careActions, bindings.ToImmutable());

        ImmutableArray<CareBindingReadings> ReadCareBindings(uint id, SkillBarActionKind kind)
        {
            var result = ImmutableArray.CreateBuilder<CareBindingReadings>();
            foreach (var slot in WowActionBindings.PlayerButtonSlots(page.Page))
            {
                var entry = slot - 1;
                if (DecodeAction(ReadUInt64LittleEndian(actions.AsSpan(entry * 8))) != (kind, id)) continue;
                var requirement = requirements[entry];
                var resource = resources[entry];
                if (requirement == 0 || resource != 0)
                {
                    result.Add(new(requirement, resource, null, true));
                    continue;
                }
                try
                {
                    var (keys, complete) = _bindings.ObserveKeys(slot, page.Page, pet: false, token);
                    result.Add(new(requirement, resource, keys.IsDefaultOrEmpty ? null : keys[0], complete));
                    if (!keys.IsDefaultOrEmpty) break;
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
