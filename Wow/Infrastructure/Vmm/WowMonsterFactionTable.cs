using static System.Buffers.Binary.BinaryPrimitives;
using static Wow.Infrastructure.Vmm.WowSkillMemory;
using FactionTemplate = Wow.Infrastructure.Vmm.WowMonsterFactionTemplates.FactionTemplate;

namespace Wow.Infrastructure.Vmm;

internal sealed class WowMonsterFactionTable
{
    private readonly WowMonsterReputation _reputation;
    private readonly Lazy<WowMonsterFactionTemplates> _templates;
    private readonly Dictionary<uint, bool> _eligible = [];

    internal WowMonsterFactionTable(ulong module, Func<ulong, int, byte[]> read, WowMonsterFactionTemplates? cache = null)
    {
        _reputation = new(module, read);
        _templates = new(() =>
        {
            var templates = cache ?? new(module, read);
            try { templates.Refresh(); }
            catch (Exception error) when (IsReadIssue(error))
            {
                throw new FactionTemplateUnavailableException(error.Message);
            }
            return templates;
        });
    }

    internal bool AllowsTarget(WowMonsterPlayerFaction player, uint templateId)
    {
        if (_eligible.TryGetValue(templateId, out var eligible)) return eligible;
        var target = Template(templateId);
        var forced = player.ForcedReaction(target.Faction);
        eligible = forced is { } reaction ? reaction < 4 : CanAttack(player, target);
        _eligible.Add(templateId, eligible);
        return eligible;
    }

    internal bool IsHostileToPlayer(WowMonsterPlayerFaction player, uint templateId)
    {
        var actor = Template(player.TemplateId);
        var target = Template(templateId);
        return (target.EnemyMask & actor.GroupMask) != 0 || Includes(5, target.EnemyList, actor.Faction);
    }

    internal void Confirm()
    {
        if (_templates.IsValueCreated) _templates.Value.Confirm();
        _reputation.Confirm();
    }

    private bool CanAttack(WowMonsterPlayerFaction player, FactionTemplate target)
    {
        if ((target.Flags & 0x1000) != 0 && (player.PlayerFlags & 0x100) != 0) return true;
        if (_reputation.IsAtWar(target.Faction) is { } atWar)
        {
            if ((player.UnitFlags2 & 4) == 0) return atWar;
            return (target.EnemyMask & Template(player.TemplateId).GroupMask) != 0;
        }

        var actor = Template(player.TemplateId);
        return !IsFriendly(target, actor) && !IsFriendly(actor, target);
    }

    private bool IsFriendly(FactionTemplate source, FactionTemplate target)
    {
        if ((source.EnemyMask & target.GroupMask) != 0 || Includes(5, source.EnemyList, target.Faction))
            return false;
        return (source.FriendMask & target.GroupMask) != 0 || Includes(6, source.FriendList, target.Faction);
    }

    private bool Includes(int column, uint index, uint faction) => _templates.Value.Includes(column, index, faction);

    private FactionTemplate Template(uint id) => _templates.Value.Template(id);
}

internal sealed record WowMonsterPlayerFaction(uint TemplateId, uint UnitFlags2, uint PlayerFlags, byte[] Overrides)
{
    internal int? ForcedReaction(uint faction)
    {
        if (faction == 0) return null;
        for (var offset = 0; offset < Overrides.Length; offset += 8)
        {
            if (ReadUInt32LittleEndian(Overrides.AsSpan(offset)) != faction) continue;
            var reaction = ReadInt32LittleEndian(Overrides.AsSpan(offset + 4));
            Require(reaction is >= 0 and <= 7, "角色强制阵营反应无效。");
            return reaction;
        }
        return null;
    }
}
