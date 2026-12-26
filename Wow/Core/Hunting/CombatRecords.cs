namespace Wow.Core.Hunting;

// BattleId is a new random identifier per encounter. Game object, character and account IDs are not stored.
internal sealed record CombatRecord(Guid BattleId, DateTimeOffset EndedAt, byte ClassId, int? PlayerLevel,
    uint EntryId, int? TargetLevel, long MaxHealth, long DurationMs, string Outcome, bool Contested, CombatStep[] Steps)
{
    // Optional local replay partition. Changes with the embedded baseline, account or character.
    internal string? HistoryKey { get; init; }
    internal string? ProfileKey { get; init; }
    internal string? ProfileVersion { get; init; }
    internal long ProfileRevision { get; init; }
    internal byte[]? EvolutionState { get; init; }
    internal byte[]? RogueCheckpoint { get; init; }
    internal byte[]? Timeline { get; init; }
}

internal sealed record CombatStep(int OffsetMs, uint Tick, long Health, long MaxHealth, int Energy, int Points,
    uint Builder, uint Finisher, uint Baseline, uint Suggested, uint SpellId, string Reason, string Feedback)
{
    // Stable model vocabulary. Builder and Finisher are assigned from the learned skill names.
    // Never send these model labels to the keyboard.
    internal const uint BuilderLabel = 1757, FinisherLabel = 6760;
    internal uint TrainingSpell => SpellId == 0 ? 0 : SpellId == Builder ? BuilderLabel :
        SpellId == Finisher ? FinisherLabel : SpellId;
    public uint[] Candidates { get; init; } = [];
    public bool? Acknowledged { get; init; }
    public long? PlayerHealth { get; init; }
    public int? MaxEnergy { get; init; }
    public bool? GlobalCooldown { get; init; }
    public bool? Busy { get; init; }
    public double? Distance { get; init; }
    public long? AfterHealth { get; init; }
    public int? AfterPoints { get; init; }
    public int? AfterEnergy { get; init; }
    public int? FeedbackMs { get; init; }
    public int ChaseMs { get; init; }
    public long? ChaseHealth { get; init; }
    public string? Exclusion { get; init; }
    public bool Intervened { get; init; }
    public string? Prediction { get; init; }
}

internal interface ICombatSink
{
    // Transfers ownership of the completed encounter, including its arrays. Never wait for disk on the hunt loop.
    void Enqueue(CombatRecord record);
}
