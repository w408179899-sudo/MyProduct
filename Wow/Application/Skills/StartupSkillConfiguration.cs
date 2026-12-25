using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Localization;
using Wow.Core.Skills;

namespace Wow.Application.Skills;

internal static class StartupSkillConfiguration
{
    internal static AccountAutomationSettings ForClass(AccountAutomationSettings account, byte classId, SkillCatalog? catalog)
    {
        account = account with { HunterEnabled = classId == 3 };
        var skills = account.Skills;
        if (classId != 4 || !skills.Enabled)
            return !skills.Rogue.Enabled ? account : account with
            {
                Skills = skills with { Rogue = skills.Rogue with { Enabled = false } }
            };

        ArgumentNullException.ThrowIfNull(catalog);
        var bound = RoguePlanner.BoundSkills(catalog);
        var configured = skills.Priority.Where(s => RoguePlanner.Identify(s) != RogueAction.Unknown).ToArray();
        // Preserve an explicit subset and its order, including after a rank upgrade.
        var priority = configured.Length == 0 ? bound : configured.Select(s =>
            bound.FirstOrDefault(b => b.SpellId == s.SpellId) ??
            bound.FirstOrDefault(b => RoguePlanner.Identify(b) == RoguePlanner.Identify(s)))
            .OfType<ConfiguredSkill>().DistinctBy(s => s.SpellId).ToArray();
        return account with
        {
            HunterEnabled = false,
            Skills = skills with
            {
                Rogue = skills.Rogue with { Enabled = true }, Priority = priority,
                Melee = []
            }
        };
    }

    private static readonly TimeSpan CatalogTimeout = TimeSpan.FromSeconds(3);

    internal static async Task<AccountAutomationSettings> ResolveAsync(AccountAutomationSettings automation,
        Func<CancellationToken, Task<SkillCatalog>> readCatalog, IAppLogger logger, CancellationToken token,
        Action<SkillCatalog>? onPublished = null)
    {
        token.ThrowIfCancellationRequested();
        if (!automation.HasSkillWork) return automation;

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(CatalogTimeout);
        SkillCatalog catalog;
        try { catalog = await readCatalog(deadline.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            logger.Warn("skill.startup.catalog_unavailable");
            return automation;
        }
        token.ThrowIfCancellationRequested();

        onPublished?.Invoke(catalog);
        var ranks = catalog.StartupRanks;
        var learned = catalog.Learned.Where(skill => !skill.Pet && !skill.Name.StartsWith("技能 #", StringComparison.Ordinal))
            .DistinctBy(skill => skill.SpellId).ToDictionary(skill => skill.SpellId);
        var boundByName = ranks.Candidates.ToLookup(skill => skill.Name, StringComparer.Ordinal);
        var resolved = new Dictionary<ConfiguredSkill, ConfiguredSkill>();
        var settings = automation.Skills;
        var rankOwners = settings.Priority.Concat(settings.OpeningEnabled ? settings.Opening : [])
            .Concat(automation.UsesHunterMelee ? settings.Melee : [])
            .Select(skill => skill.SpellId).Distinct().ToDictionary(id => id);
        return automation with
        {
            Skills = settings with
            {
                Opening = settings.OpeningEnabled ? ResolveList(settings.Opening) : settings.Opening,
                Priority = ResolveList(settings.Priority),
                Melee = automation.UsesHunterMelee ? ResolveList(settings.Melee) : settings.Melee
            }
        };

        ConfiguredSkill[] ResolveList(IReadOnlyList<ConfiguredSkill> skills) => skills.Select(Resolve).ToArray();

        ConfiguredSkill Resolve(ConfiguredSkill skill)
        {
            if (ranks.BoundSpells.Contains(skill.SpellId)) return skill;
            if (resolved.TryGetValue(skill, out var cached)) return cached;

            var name = learned.GetValueOrDefault(skill.SpellId)?.Name ?? skill.Name;
            var candidates = boundByName[name].Take(2).ToArray();
            var fields = new Dictionary<string, object?> { ["spellId"] = skill.SpellId, ["skillName"] = skill.Name };
            if (candidates is [var candidate] &&
                (!rankOwners.TryGetValue(candidate.SpellId, out var owner) || owner == skill.SpellId))
            {
                var replacement = skill with { SpellId = candidate.SpellId };
                rankOwners[candidate.SpellId] = skill.SpellId;
                fields["resolvedSpellId"] = replacement.SpellId;
                logger.Info("skill.startup.rank_resolved", fields);
                return resolved[skill] = replacement;
            }

            fields["reason"] = candidates.Length switch
            {
                0 => "no_bound_action",
                1 => "rank_already_configured",
                _ => "ambiguous_rank"
            };
            fields["message"] = UiText.Format("技能 {0}（#{1}）未匹配可用键位，保留原配置。", skill.Name, skill.SpellId);
            logger.Warn("skill.startup.binding_missing", fields);
            return resolved[skill] = skill;
        }
    }
}
