using System.Collections.Immutable;
using Wow.Core.Hunting;
using Wow.Core.Skills;

namespace Wow.Infrastructure.Vmm;

internal sealed record StartupBindingSnapshot(int MainPage,
    ImmutableDictionary<uint, ImmutableArray<SkillBarEntry>> Confirmed,
    ImmutableHashSet<uint> Unresolved)
{
    internal static StartupBindingSnapshot Confirm(SkillCatalog catalog, ImmutableHashSet<(int Slot, bool PetBar)> unverified)
    {
        var slots = catalog.Slots.Where(slot => !slot.PetBar && slot.Kind == SkillBarActionKind.Spell)
            .ToDictionary(slot => slot.Slot);
        var ordered = WowActionBindings.PlayerButtonSlots(catalog.MainPage)
            .Where(slots.ContainsKey).Select(slot => slots[slot]).ToLookup(slot => slot.Id);
        var confirmed = ImmutableDictionary.CreateBuilder<uint, ImmutableArray<SkillBarEntry>>();
        var unresolved = ImmutableHashSet.CreateBuilder<uint>();
        foreach (var candidates in ordered)
        {
            var verified = candidates.Where(slot => !slot.Keys.IsDefaultOrEmpty || !unverified.Contains((slot.Slot, false)))
                .ToImmutableArray();
            if (verified.Length == candidates.Count() || verified.Any(slot => !slot.Keys.IsDefaultOrEmpty))
                confirmed.Add(candidates.Key, verified);
            else
                unresolved.Add(candidates.Key);
        }
        return new(catalog.MainPage, confirmed.ToImmutable(), unresolved.ToImmutable());
    }

    internal const uint CallPet = 883;
    internal const uint RevivePet = 982;

    internal string? StealthKey()
    {
        foreach (var id in Confirmed.Keys.Where(Wow.Core.Accounts.AccountAutomationSettings.IsStealth).OrderDescending())
            if (FirstKey(id) is { } key) return key;
        return null;
    }

    internal PetRecoveryKeys PetKeys => new(FirstKey(CallPet), FirstKey(RevivePet));

    private string? FirstKey(uint spell)
    {
        if (Confirmed.TryGetValue(spell, out var slots))
            foreach (var slot in slots)
                if (!slot.Keys.IsDefaultOrEmpty) return slot.Keys[0];
        return null;
    }

    internal StartupSkillRanks ResolveRankCandidates(ImmutableArray<LearnedSkill> learned)
    {
        var bound = Confirmed.Where(entry => entry.Value.Any(slot => !slot.Keys.IsDefaultOrEmpty))
            .Select(entry => entry.Key).ToImmutableHashSet();
        var playerSpells = learned.Where(skill => !skill.Pet && !skill.Name.StartsWith("技能 #", StringComparison.Ordinal))
            .DistinctBy(skill => skill.SpellId).ToArray();
        var unresolvedNames = playerSpells.Where(skill => Unresolved.Contains(skill.SpellId))
            .Select(skill => skill.Name).ToHashSet(StringComparer.Ordinal);
        var candidates = playerSpells.Where(skill => bound.Contains(skill.SpellId) && !unresolvedNames.Contains(skill.Name))
            .ToImmutableArray();
        return new(bound, candidates);
    }
}

internal sealed class WowCombatBindings
{
    private readonly Dictionary<uint, ImmutableArray<SkillBarEntry>> _confirmed = [];
    private uint[] _spells = [];
    private PublishedWowSnapshot<StartupBindingSnapshot>? _catalog;

    internal int? Page => _catalog?.Value.MainPage;
    internal bool NeedsCatalog => _spells.Any(id => !_confirmed.ContainsKey(id));

    internal SkillReadiness? PageBlock(int page, bool special) => special ? SkillReadiness.SpecialActionBar :
        Page is { } startupPage && page != startupPage ? SkillReadiness.ActionBarPageChanged : null;

    private bool _attackToggle;
    internal ImmutableArray<(int Offset, int Length)> AvailabilityRanges { get; private set; } = [];

    internal void Configure(uint[] spells, bool attackToggle = false)
    {
        _attackToggle = attackToggle;
        _spells = spells;
        if (_catalog is { } catalog) Accept(catalog);
    }

    internal void Accept(PublishedWowSnapshot<StartupBindingSnapshot> publication)
    {
        var catalog = publication.Value;
        if (Page is { } page && page != catalog.MainPage) return;
        _catalog = publication;
        foreach (var id in _spells)
        {
            if (!catalog.Unresolved.Contains(id))
                _confirmed.TryAdd(id, catalog.Confirmed.GetValueOrDefault(id, []));
        }

        // Rebuild only on catalog/configuration changes. Resolve also diagnoses unbound slots.
        AvailabilityRanges = RangesFor(_spells);
    }

    internal ImmutableArray<(int Offset, int Length)> RangesFor(IEnumerable<uint> spells)
    {
        var entries = spells.Where(id => !_attackToggle || id != MeleeStart.Spell)
            .SelectMany(id => _confirmed.GetValueOrDefault(id, []))
            .Select(slot => slot.Slot - 1).Distinct().Order();
        var ranges = ImmutableArray.CreateBuilder<(int Offset, int Length)>();
        foreach (var entry in entries)
        {
            if (ranges.Count > 0 && ranges[^1] is var last && last.Offset + last.Length == entry)
                ranges[^1] = (last.Offset, last.Length + 1);
            else
                ranges.Add((entry, 1));
        }
        return ranges.ToImmutable();
    }

    internal ImmutableArray<SkillBarEntry>? Slots(uint id) =>
        _confirmed.TryGetValue(id, out var confirmed) ? confirmed : null;

    internal static (string? Key, SkillReadiness Readiness, SkillActionState? Action) Resolve(
        ImmutableArray<SkillBarEntry>? candidates, byte[] requirements, byte[] resources)
    {
        if (candidates is not { } slots) return (null, SkillReadiness.ReadIncomplete, null);

        var readiness = SkillReadiness.ActionMissing;
        SkillActionState? action = null;
        foreach (var slot in slots)
        {
            var entry = slot.Slot - 1;
            var observed = new SkillActionState(slot.Slot, requirements[entry], resources[entry]);
            if (observed.Requirements == 0)
            {
                if (readiness == SkillReadiness.ActionMissing) (readiness, action) = (SkillReadiness.ActionRequirements, observed);
                continue;
            }
            if (observed.Resources != 0)
            {
                if (readiness is not (SkillReadiness.NoBinding or SkillReadiness.InsufficientResources))
                    (readiness, action) = (SkillReadiness.InsufficientResources, observed);
                continue;
            }
            if (!slot.Keys.IsDefaultOrEmpty) return (slot.Keys[0], SkillReadiness.Ready, observed);
            if (readiness != SkillReadiness.NoBinding) (readiness, action) = (SkillReadiness.NoBinding, observed);
        }
        return (null, readiness, action);
    }
}
