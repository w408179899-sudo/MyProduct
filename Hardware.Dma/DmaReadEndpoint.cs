using System.Globalization;
using System.Diagnostics.CodeAnalysis;

namespace Hardware.Dma;

public sealed record DmaReadEndpoint
{
    private const string Prefix = "fpga://devindex=";

    private DmaReadEndpoint(int index) => Index = index;

    public int Index { get; }
    public override string ToString() => Prefix + Index.ToString(CultureInfo.InvariantCulture);

    public static DmaReadEndpoint Parse(string input) => TryParse(input, out var endpoint)
        ? endpoint : throw new ArgumentException("读取编号须为数字或 fpga://devindex=N。", nameof(input));

    public static bool TryParse(string? input, [NotNullWhen(true)] out DmaReadEndpoint? endpoint)
    {
        endpoint = null;
        var text = input.AsSpan().Trim();
        if (text.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
            text = text[Prefix.Length..];
        if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var index))
            return false;
        endpoint = new DmaReadEndpoint(index);
        return true;
    }
}
