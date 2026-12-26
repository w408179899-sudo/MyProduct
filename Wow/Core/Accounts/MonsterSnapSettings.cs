namespace Wow.Core.Accounts;

internal sealed record MonsterSnapSettings
{
    public bool Melee { get; init; }
    // Keep the saved ranged preferences when switching combat types.
    internal MonsterSnapSettings ForCombat => Melee ? this with { UseLeftClick = false, Hybrid = false } : this;
    public bool UseLeftClick { get; init; }
    public bool Hybrid { get; init; }
    public int MousePercent { get; init; } = 65;
    internal bool ChooseMouse(int roll) => ChooseMouse(roll, null);
    internal bool ChooseMouse(int roll, int? preference) => Hybrid ? roll < (preference ?? MousePercent) : UseLeftClick;
    internal const decimal DefaultHeight = 1.15m;
    public decimal Height { get; init; } = DefaultHeight;
    // Click tolerance is measured independently on each axis.
    public const int MaxTolerancePixels = 20;
    // Older profiles may contain an ignored TolerancePixels override.
    [System.Text.Json.Serialization.JsonPropertyName("ClickTolerancePixels")]
    public int TolerancePixels { get; init; } = 5;
    public int MoveMs { get; init; } = 8;
    public const int MaxMovesLimit = 20;
    public int MaxMoves { get; init; } = 20;
    public int Corrections => MaxMoves - 1;
    public int EdgePixels => 16;
    public int HorizontalFov => 0;

    internal MonsterSnapSettings Normalize() => this with
    {
        UseLeftClick = Hybrid || UseLeftClick,
        MousePercent = Math.Clamp(MousePercent, 0, 100),
        TolerancePixels = Math.Clamp(TolerancePixels, 1, MaxTolerancePixels),
        MaxMoves = Math.Clamp(MaxMoves, 1, MaxMovesLimit),
        Height = Math.Clamp(Height, 0, 8),
        MoveMs = Math.Clamp(MoveMs, 4, 200)
    };
}
