using System.Collections.Immutable;
using Wow.Core.Hunting;
using Wow.Core.Skills;
using static System.Buffers.Binary.BinaryPrimitives;
using static Wow.Infrastructure.Vmm.WowSkillMemory;

namespace Wow.Infrastructure.Vmm;

internal interface IWowStatusObservationSource
{
    SkillObservation<StatusSkillFrame> ObserveStatus(SkillGameSession session, CancellationToken token);
}

internal sealed partial class WowSkillReader
{
    private WowSkillMemory? _statusMemory;
    private WowSkillUnits? _statusUnits;
    private WowActionBindings? _statusBindings;

    public SkillObservation<StatusSkillFrame> ObserveStatus(SkillGameSession session, CancellationToken token)
    {
        var hunt = HuntLayout(session);
        var memory = _statusMemory ??= new(session.Module, _memory.Layout, ReadUncached);
        var units = _statusUnits ??= new(memory);
        var now = ReadUInt32LittleEndian(memory.Relative(memory.Layout.GameClock, 4));
        var player = units.ReadCare(session, hunt, _petCombat!, [], null, now, token, out _, readStatusBuffs: true);
        var actions = player.Life == HuntLife.Alive && player.Player.Auras is not null && statusSkills is { Count: > 0 }
            ? ReadStatusActions(statusSkills, player.InCombat, now, memory, token) : null;
        return new(new(session, player.Life, player.InCombat, player.Casting, player.Player.Auras ?? [],
                ImmutableDictionary<uint, StatusSkillAction>.Empty), player.Player.Auras is not null)
        {
            StatusActions = actions,
            Issue = "未完整读到角色自身增益。"
        };
    }

    private StatusActionReadings? ReadStatusActions(IReadOnlyList<StatusSkill> skills, bool inCombat, uint now, WowSkillMemory memory,
        CancellationToken token)
    {
        var page = ReadPage(memory);
        if (page.Special) return null;
        var layout = memory.Layout;
        var input = _statusBindings ??= new(memory);
        var actions = memory.Relative(layout.ActionSlots, ActionBytes);
        var requirements = memory.Relative(layout.ActionRequirements, SlotCount);
        var resources = memory.Relative(layout.ActionResources, SlotCount);
        var cooldowns = ReadCooldowns(token, memory);
        var placed = WowActionBindings.PlayerButtonSlots(page.Page).Select(slot =>
            (Slot: slot, Action: DecodeAction(ReadUInt64LittleEndian(actions.AsSpan((slot - 1) * 8)))))
            .Where(row => row.Action is (SkillBarActionKind.Spell, > 0)).ToLookup(row => row.Action.Id, row => row.Slot);
        var keys = new Dictionary<uint, StatusBindingReadings?>();
        var missing = skills.Where(skill => KeyFor(skill.SpellId) is null).ToArray();
        var names = missing.Length == 0 ? ImmutableDictionary<uint, string>.Empty :
            _book.ObserveNames(placed.Select(group => group.Key).Concat(missing.Select(skill => skill.SpellId)), token);
        if (missing.Length != 0)
        {
            var namesToRead = missing.Select(skill => names.GetValueOrDefault(skill.SpellId) ?? skill.Name).ToHashSet();
            foreach (var group in placed)
                if (!names.TryGetValue(group.Key, out var name) || namesToRead.Contains(name)) KeyFor(group.Key);
        }
        Require(ReadPage(memory) == page && memory.Relative(layout.ActionSlots, ActionBytes).AsSpan().SequenceEqual(actions),
            "状态技能的动作页或快捷栏在采集期间变化。");
        return new(now, cooldowns, inCombat, skills, names, keys.Where(pair => pair.Value is not null)
            .ToImmutableDictionary(pair => pair.Key, pair => pair.Value!));

        StatusBindingReadings? KeyFor(uint id)
        {
            token.ThrowIfCancellationRequested();
            if (keys.TryGetValue(id, out var cached)) return cached;
            var complete = true;
            foreach (var slot in placed[id])
            {
                var (observed, verified) = input.ObserveKeys(slot, page.Page, pet: false, token);
                if (!observed.IsEmpty)
                    return keys[id] = new(observed[0], requirements[slot - 1], resources[slot - 1]);
                complete &= verified;
            }
            Require(complete, "状态技能快捷栏的实际绑定读取不完整。");
            return keys[id] = null;
        }
    }

}
