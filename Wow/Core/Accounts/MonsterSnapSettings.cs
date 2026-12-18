namespace Wow.Core.Accounts;

internal sealed record MonsterSnapSettings
{
    public bool UseLeftClick { get; init; }
    public bool Hybrid { get; init; }
    public int MousePercent { get; init; } = 65;
    internal bool ChooseMouse(int roll) => ChooseMouse(roll, null);
    internal bool ChooseMouse(int roll, int? preference) => Hybrid ? roll < (preference ?? MousePercent) : UseLeftClick;
    internal const decimal DefaultHeight = 1.15m;
    public decimal Height { get; init; } = DefaultHeight;
    public int TolerancePixels { get; init; } = 3;
    public int MoveMs { get; init; } = 8;
    public int Corrections { get; init; } = 3;
    public int EdgePixels { get; init; } = 16;
    public int HorizontalFov { get; init; }

    internal MonsterSnapSettings Normalize() => this with
    {
        UseLeftClick = Hybrid || UseLeftClick,
        MousePercent = Math.Clamp(MousePercent, 0, 100),
        Height = Math.Clamp(Height, 0, 8),
        TolerancePixels = Math.Clamp(TolerancePixels, 1, 20),
        MoveMs = Math.Clamp(MoveMs, 4, 200),
        Corrections = Math.Clamp(Corrections, 0, 8),
        EdgePixels = Math.Clamp(EdgePixels, 0, 200),
        HorizontalFov = HorizontalFov == 0 ? 0 : Math.Clamp(HorizontalFov, 30, 140)
    };
}
