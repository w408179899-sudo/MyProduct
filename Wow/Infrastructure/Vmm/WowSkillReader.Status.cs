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
        var player = units.ReadCare(session, hunt, _petCombat!, [], null, now, token, readStatusBuffs: true);
        var bindings = ImmutableDictionary.CreateBuilder<uint, StatusSkillAction>();
        if (player.Life == HuntLife.Alive && player.Player.Auras is not null && statusSkills is { Count: > 0 })
            ReadStatusBindings(statusSkills, player.InCombat, now, memory, bindings, token);
        return new(new(session, player.Life, player.InCombat, player.Casting, player.Player.Auras ?? [], bindings.ToImmutable()),
            player.Player.Auras is not null) { Issue = "未完整读到角色自身增益。" };
    }

    private void ReadStatusBindings(IReadOnlyList<StatusSkill> skills, bool inCombat, uint now, WowSkillMemory memory,
        ImmutableDictionary<uint, StatusSkillAction>.Builder bindings, CancellationToken token)
    {
        var page = ReadPage(memory);
        if (page.Special) return;
        var layout = memory.Layout;
        var input = _statusBindings ??= new(memory);
        var actions = memory.Relative(layout.ActionSlots, ActionBytes);
        var requirements = memory.Relative(layout.ActionRequirements, SlotCount);
        var resources = memory.Relative(layout.ActionResources, SlotCount);
        var cooldowns = ReadCooldowns(token, memory);
        var gcd = cooldowns.Any(row => row.GlobalCategory != 0 && SkillCooldown.IsActive(now, row.GlobalStart, row.GlobalDuration));
        var placed = WowActionBindings.PlayerButtonSlots(page.Page).Select(slot =>
            (Slot: slot, Action: DecodeAction(ReadUInt64LittleEndian(actions.AsSpan((slot - 1) * 8)))))
            .Where(row => row.Action is (SkillBarActionKind.Spell, > 0)).ToLookup(row => row.Action.Id, row => row.Slot);
        var keys = new Dictionary<uint, (int Slot, string Key)?>();
        IReadOnlyDictionary<uint, string>? names = null;
        foreach (var skill in skills)
        {
            token.ThrowIfCancellationRequested();
            var effective = skill.SpellId;
            var binding = KeyFor(effective);
            if (binding is null)
            {
                names ??= _book.ObserveNames(placed.Select(group => group.Key).Concat(skills.Select(row => row.SpellId)), token);
                var name = names.GetValueOrDefault(skill.SpellId) ?? skill.Name;
                var alternatives = placed.Select(group => group.Key).Where(id => names.GetValueOrDefault(id) == name && KeyFor(id) is not null);
                if (skill.MatchBound(alternatives, names) is not { } match) continue;
                Require(!placed.Any(group => !names.ContainsKey(group.Key) && KeyFor(group.Key) is not null),
                    "快捷栏中仍有未确认名称的绑定技能，暂不能匹配状态技能等级。");
                effective = match;
                binding = KeyFor(effective);
            }
            var (slot, key) = binding!.Value;
            var ready = skill.Allows(inCombat) && !gcd && requirements[slot - 1] != 0 && resources[slot - 1] == 0 &&
                !cooldowns.Any(row => row.Blocks(now, effective, _cooldownCategories.GetValueOrDefault(effective)));
            bindings.Add(skill.SpellId, new(effective, skill.AuraFor(effective), key, ready));
        }
        Require(ReadPage(memory) == page && memory.Relative(layout.ActionSlots, ActionBytes).AsSpan().SequenceEqual(actions),
            "状态技能的动作页或快捷栏在采集期间变化。");

        (int Slot, string Key)? KeyFor(uint id)
        {
            if (keys.TryGetValue(id, out var cached)) return cached;
            var complete = true;
            foreach (var slot in placed[id])
            {
                var (observed, verified) = input.ObserveKeys(slot, page.Page, pet: false, token);
                if (!observed.IsEmpty) return keys[id] = (slot, observed[0]);
                complete &= verified;
            }
            Require(complete, "状态技能快捷栏的实际绑定读取不完整。");
            return keys[id] = null;
        }
    }
}
