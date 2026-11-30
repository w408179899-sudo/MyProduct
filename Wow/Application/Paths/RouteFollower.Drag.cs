namespace Wow.Application.Paths;

internal sealed record RouteDragOptions(int Prime = 3, int Tail = 0, bool Gradient = false, int MaxStep = 20,
    int StepDelayMs = 1, int RecoveryX = 470, int RecoveryY = 300)
{
    public static RouteDragOptions FromEnvironment() => new(
        Prime: Read("WOWWOW_PATH_DRAG_PRIME_COUNTS", 3, 0, 50),
        Tail: Read("WOWWOW_PATH_DRAG_TAIL_COUNTS", 0, 0, 50),
        Gradient: Environment.GetEnvironmentVariable("WOWWOW_PATH_DRAG_CHUNK_MODE")?.Trim().ToLowerInvariant()
            is "gradient" or "legacy",
        MaxStep: Read("WOWWOW_PATH_DRAG_STEP_COUNTS", 20, 1, 500),
        StepDelayMs: Read("WOWWOW_PATH_DRAG_STEP_DELAY_MS", 1, 0, 50),
        RecoveryX: Read("WOWWOW_PATH_RECOVERY_X", 470, 0, short.MaxValue),
        RecoveryY: Read("WOWWOW_PATH_RECOVERY_Y", 300, 0, short.MaxValue));

    private static int Read(string name, int fallback, int min, int max) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), out var value) ? Math.Clamp(value, min, max) : fallback;
}

internal sealed partial class RouteFollower
{
    internal static int[] Chunks(int counts, RouteDragOptions? options = null)
    {
        if (counts == 0) return [];
        options ??= new();
        var sign = Math.Sign(counts);
        var magnitude = Math.Abs(counts);
        var prime = Math.Min(options.Prime, magnitude);
        var tail = Math.Min(options.Tail, magnitude - prime);
        var remaining = magnitude - prime - tail;
        var middle = options.Gradient ? GradientChunks(remaining, options.MaxStep) : TenStepChunks(remaining);
        var chunks = new int[prime + middle.Length + tail];
        Array.Fill(chunks, sign, 0, prime);
        for (var index = 0; index < middle.Length; index++)
            chunks[prime + index] = sign * middle[index];
        Array.Fill(chunks, sign, prime + middle.Length, tail);
        return chunks;
    }

    private static int[] TenStepChunks(int total)
    {
        if (total == 0) return [];
        var steps = Math.Min(10, total);
        var size = total / steps;
        var remainder = total % steps;
        var chunks = new int[steps];
        for (var index = 0; index < steps; index++)
            chunks[index] = size + (index < remainder ? 1 : 0);
        return chunks;
    }

    private static int[] GradientChunks(int total, int maxStep)
    {
        if (total == 0) return [];
        var length = 1;
        while (MaxGradientSum(length, maxStep) < total) length++;
        var chunks = new int[length];
        Array.Fill(chunks, 1);
        var remaining = total - length;
        var order = CenterOutIndices(length);
        while (remaining > 0)
        {
            var raised = false;
            foreach (var index in order)
            {
                if (!CanRaiseGradientChunk(chunks, index, maxStep)) continue;
                chunks[index]++;
                remaining--;
                raised = true;
                if (remaining == 0) break;
            }
            if (!raised) break;
        }
        return chunks;
    }

    private static int MaxGradientSum(int length, int maxStep)
    {
        var sum = 0;
        for (var index = 0; index < length; index++)
            sum += Math.Min(maxStep, Math.Min(index, length - 1 - index) + 1);
        return sum;
    }

    private static int[] CenterOutIndices(int length)
    {
        var order = new List<int>(length);
        var leftCenter = (length - 1) / 2;
        var rightCenter = length / 2;
        for (var offset = 0; order.Count < length; offset++)
        {
            var left = leftCenter - offset;
            var right = rightCenter + offset;
            if (left >= 0) order.Add(left);
            if (right != left && right < length) order.Add(right);
        }
        return order.ToArray();
    }

    private static bool CanRaiseGradientChunk(int[] chunks, int index, int maxStep)
    {
        if (chunks[index] >= maxStep) return false;
        if (chunks.Length > 1 && (index == 0 || index == chunks.Length - 1)) return false;
        var next = chunks[index] + 1;
        if (index > 0 && Math.Abs(next - chunks[index - 1]) > 1) return false;
        return index + 1 >= chunks.Length || Math.Abs(next - chunks[index + 1]) <= 1;
    }
}
