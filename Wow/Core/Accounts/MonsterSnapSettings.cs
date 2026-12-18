namespace Wow.Core.Accounts;

internal sealed record MonsterSnapSettings
{
    public bool UseLeftClick { get; init; }
    internal const decimal DefaultHeight = 1.15m;
    public decimal Height { get; init; } = DefaultHeight;
    public int TolerancePixels { get; init; } = 3;
    public int MoveMs { get; init; } = 8;
    public int Corrections { get; init; } = 3;
    public int EdgePixels { get; init; } = 16;
    public int HorizontalFov { get; init; }

    internal MonsterSnapSettings Normalize() => this with
    {
        Height = Math.Clamp(Height, 0, 8),
        TolerancePixels = Math.Clamp(TolerancePixels, 1, 20),
        MoveMs = Math.Clamp(MoveMs, 4, 200),
        Corrections = Math.Clamp(Corrections, 0, 8),
        EdgePixels = Math.Clamp(EdgePixels, 0, 200),
        HorizontalFov = HorizontalFov == 0 ? 0 : Math.Clamp(HorizontalFov, 30, 140)
    };
}
