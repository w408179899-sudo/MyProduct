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
        var skills = ExcludeDisabled(account.Skills);
        if (classId != 4 || !skills.Enabled)
        {
            if (skills.Rogue.Enabled) skills = skills with { Rogue = skills.Rogue with { Enabled = false } };
            if (classId == 3 && skills.Enabled && catalog != null && skills.SelectionMode != SkillSelectionMode.Manual)
                skills = HunterPlan(skills, catalog);
            return account with { Skills = skills };
        }

        ArgumentNullException.ThrowIfNull(catalog);
        skills = skills with
        {
            Opening = skills.Opening.Where(s => !AccountAutomationSettings.IsStealth(s.SpellId)).ToArray(),
            Status = skills.Status.Where(s => !AccountAutomationSettings.IsStealth(s.SpellId)).ToArray()
        };
        var bound = RoguePlanner.BoundSkills(catalog).Where(s => !skills.IsDisabled(s)).ToArray();
        var configured = skills.Priority.Select(skill =>
            bound.FirstOrDefault(b => b.SpellId == skill.SpellId) ??
            bound.FirstOrDefault(b => b.Name == skill.Name && b.Name != "技能" &&
                !b.Name.StartsWith("技能 #", StringComparison.Ordinal)) ??
            bound.FirstOrDefault(b => RoguePlanner.Identify(skill) is not RogueAction.Unknown &&
                RoguePlanner.Identify(b) == RoguePlanner.Identify(skill)))
            .OfType<ConfiguredSkill>().DistinctBy(s => s.SpellId).ToArray();
        var plan = skills with { Rogue = skills.Rogue with { Enabled = true }, Priority = configured, Melee = [] };
        if (skills.SelectionMode != SkillSelectionMode.Manual)
        {
            plan = Supplement(plan, bound, []);
            var throwing = catalog.BoundPlayerSkills().FirstOrDefault(s => s.SpellId == 2764);
            if (throwing != null && !Reserved(plan, throwing) &&
                (!plan.OpeningEnabled || plan.Opening.Count == 0))
                plan = plan with { OpeningEnabled = true, Opening = [throwing],
                    Discovered = plan.Discovered.Append(throwing.SpellId).ToHashSet() };
        }
        return account with { Skills = plan };
    }

    private static AccountSkillSettings HunterPlan(AccountSkillSettings skills, SkillCatalog catalog)
    {
        var bound = catalog.BoundPlayerSkills().ToArray();
        var ranged = bound.Where(s => s.SpellId == 3044 || s.Name is "奥术射击" or "Arcane Shot");
        var melee = bound.Where(s => s.SpellId is 2973 or 1495 ||
            s.Name is "猛禽一击" or "Raptor Strike" or "猫鼬撕咬" or "Mongoose Bite");
        return Supplement(skills, ranged, melee);
    }

    private static bool Reserved(AccountSkillSettings skills, ConfiguredSkill skill) =>
        skills.IsDisabled(skill) || skills.Status.Any(s => s.SpellId == skill.SpellId || s.Name == skill.Name) ||
        skills.OpeningEnabled && skills.Opening.Any(s => s.SpellId == skill.SpellId || s.Name == skill.Name);

    private static AccountSkillSettings Supplement(AccountSkillSettings skills,
        IEnumerable<ConfiguredSkill> ranged, IEnumerable<ConfiguredSkill> melee)
    {
        var discovered = new HashSet<uint>();
        IReadOnlyList<ConfiguredSkill> Merge(IReadOnlyList<ConfiguredSkill> configured, IEnumerable<ConfiguredSkill> bound)
        {
            var automatic = skills.SelectionMode == SkillSelectionMode.Automatic;
            var list = automatic ? new List<ConfiguredSkill>() : configured.ToList();
            foreach (var skill in bound)
            {
                if (Reserved(skills, skill) || list.Any(s => s.SpellId == skill.SpellId || s.Name == skill.Name)) continue;
                list.Add(skill);
                discovered.Add(skill.SpellId);
            }
            return list;
        }
        var priority = Merge(skills.Priority, ranged);
        var close = Merge(skills.Melee, melee);
        if (discovered.Count == 0 && skills.SelectionMode == SkillSelectionMode.Enhanced) return skills;
        return skills with { Priority = priority, Melee = close, Discovered = discovered };
    }

    private static AccountSkillSettings ExcludeDisabled(AccountSkillSettings skills)
    {
        if (skills.Disabled.Count == 0) return skills;
        return skills with
        {
            Priority = skills.Priority.Where(s => !skills.IsDisabled(s)).ToArray(),
            Opening = skills.Opening.Where(s => !skills.IsDisabled(s)).ToArray(),
            Melee = skills.Melee.Where(s => !skills.IsDisabled(s)).ToArray(),
            Status = skills.Status.Where(s => !skills.IsDisabled(new(s.SpellId, s.Name))).ToArray()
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
            Skills = ExcludeDisabled(settings with
            {
                Opening = settings.OpeningEnabled ? ResolveList(settings.Opening) : settings.Opening,
                Priority = ResolveList(settings.Priority),
                Melee = automation.UsesHunterMelee ? ResolveList(settings.Melee) : settings.Melee
            })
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
