using Wow.Core.Skills;
using static Wow.Core.Accounts.BehaviorSocket;

namespace Wow.Core.Accounts;

// A value copy for one engagement, including any later input recheck.
internal readonly record struct CombatPreferences(bool Enabled,
    int Distance = 50, int Direction = 50, int Center = 50, int Engage = 50, int Opener = 50,
    int Resource = 50, int Finisher = 50, int Sustain = 50, int Duration = 50, bool Targeting = true)
{
    // Only the dispatch-local copy carries this proposal. Never stored in account preferences.
    internal IReadOnlySet<uint>? SpentUtility { get; init; }
    internal RogueAdvice? Advice { get; init; }

    internal static CombatPreferences From(BehaviorProfile profile)
    {
        if (!BehaviorCatalog.All.Any(d => d.Group == BehaviorGroup.Combat && profile[d.Socket].HasValue))
            return default;
        int Value(BehaviorSocket socket) => profile[socket] ?? 50;
        return new(true, Value(CombatDistance), Value(CombatDirection), Value(CombatCenter), Value(CombatEngage),
            Value(CombatOpener), Value(CombatResource), profile[CombatFinisher] ?? 0,
            profile[CombatSustain] ?? 100, Value(CombatDuration),
            (profile[CombatDistance] ?? profile[CombatDirection] ?? profile[CombatCenter] ?? profile[CombatEngage]).HasValue);
    }

    // The character component survives worker restarts. The model evolves periodically.
    // The same target in the same profile always gets the same bounded adjustment.
    internal CombatPreferences ForEncounter(Guid player, Guid target)
    {
        if (!Enabled || player == Guid.Empty || target == Guid.Empty) return default;
        var character = new Random(Seed(player));
        var encounter = new Random(Seed(target, Seed(player)));
        int Mix(int value)
        {
            var bias = character.Next(-24, 25) + encounter.Next(-12, 13);
            return value is 0 or 100 ? value : Math.Clamp(value + bias, 0, 100);
        }
        return new(true, Mix(Distance), Mix(Direction), Mix(Center), Mix(Engage), Mix(Opener),
            Mix(Resource), Mix(Finisher), Mix(Sustain), Mix(Duration), Targeting);

        static int Seed(Guid id, int seed = 17)
        {
            Span<byte> bytes = stackalloc byte[16];
            id.TryWriteBytes(bytes);
            foreach (var part in bytes) seed = unchecked(seed * 31 + part);
            return seed;
        }
    }
}
