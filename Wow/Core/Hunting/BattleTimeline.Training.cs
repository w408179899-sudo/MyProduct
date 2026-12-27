namespace Wow.Core.Hunting;

// Numeric observations only. No addresses, object identifiers, names or key bindings.
internal sealed record CombatPower(byte Type,long Current,long Maximum);
internal sealed record CombatAura(uint SpellId,bool Harmful,uint? RemainingMs);
internal sealed record CombatEffects(uint Tick,CombatAura[]? Player,CombatAura[]? Target);
internal sealed record TrainingFrame(uint Tick,long? PlayerHealth,long? MaxPlayerHealth,long? TargetHealth,
    long? MaxTargetHealth,CombatPower? Power,int? ComboPoints,uint Casting,uint Channeling,
    bool GlobalCooldown,double? Distance,int? EffectsIndex)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public float? TargetAspect { get; init; }
}
internal sealed record LossForecast(double? BuilderPercent, double? FinisherPercent);
internal sealed record TrainingAction(int StepIndex,TrainingFrame Before,uint[] ReadySpells,uint? CooldownMs)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public LossForecast? RecentLoss { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? SkillGroup { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public double? RecentSkillLossPercent { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool DelayedCast { get; set; }
    // Null indicates older files where retries were not recorded.
    public uint? SubmittedSpellId { get; init; }
    public int? RetryCount { get; set; }
    public uint? LastRetryTick { get; set; }
    public int UnacknowledgedRetries { get; set; }
    public uint? AfterCooldownMs { get; set; }
    public TrainingFrame? After { get; set; }
    // A health difference may include white swings, dots, healing or another attacker.
    public long? TargetHealthLoss => After is {} a && Before.MaxTargetHealth is >0 &&
        Before.MaxTargetHealth==a.MaxTargetHealth ? Before.TargetHealth-a.TargetHealth : null;
    // Signed percentage points of maximum HP. Negative values indicate net healing.
    public double? TargetHealthLossPercent =>
        CombatTrainingValidation.PercentOfMaximum(TargetHealthLoss,Before.MaxTargetHealth);
    public long? PlayerHealthLoss => After is {} a && Before.MaxPlayerHealth is >0 &&
        Before.MaxPlayerHealth==a.MaxPlayerHealth ? Before.PlayerHealth-a.PlayerHealth : null;
    public long? NetPowerSpent => Before.Power is {} b && After?.Power is {} a &&
        a.Type==b.Type && a.Maximum==b.Maximum ? b.Current-a.Current : null;
    public long? SpellDamage => null;
    public double? SpellDamagePercent =>
        CombatTrainingValidation.PercentOfMaximum(SpellDamage,Before.MaxTargetHealth);
    public string DamageSource => "unknown";
}

internal sealed partial class BattleTimeline
{
    public int? ObservationVersion { get; set; }
    public long? InitialTargetHealth { get; set; }
    public byte? EnemyRank { get; set; }
    public bool? PetActive { get; set; }
    public bool? PetAttacking { get; set; }
    public List<CombatEffects> Effects { get; init; } = [];
    public List<TrainingAction> Observations { get; init; } = [];
}
