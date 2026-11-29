using System.Diagnostics;
using System.Drawing;
using Hardware.KmBox;

namespace Wow.Infrastructure.Input;

public enum KmBoxDiagnosticAction { RelativeMove = 1, ScreenMove, OriginMove, Click, Wheel, Text }

public sealed record KmBoxDiagnosticStep
{
    public KmBoxDiagnosticAction Action { get; init; }
    public int? X { get; init; }
    public int? Y { get; init; }
    public int DurationMs { get; init; }
    public int SettleMs { get; init; }
    public int Repeat { get; init; } = 1;
    public int IntervalMs { get; init; }
    public int? WheelDelta { get; init; }
    public string? Text { get; init; }
    public bool PressEnter { get; init; }
    public MouseButton Button { get; init; }
    public KmBoxAbsoluteMoveOptions? Origin { get; init; }
}

public sealed record KmBoxDiagnosticPlan
{
    public bool HoldRightButton { get; init; }
    public int RightWarmupMs { get; init; } = 8;
    public IReadOnlyList<KmBoxDiagnosticStep> Steps { get; init; } = [];
}

public sealed record KmBoxDiagnosticSample(KmBoxDiagnosticAction Action, int Iteration,
    Point? Before, Point? After, TimeSpan Elapsed);

public static class KmBoxDiagnostics
{
    public static async Task RunAsync(IKmBoxDevice device, KmBoxDiagnosticPlan plan, Func<Point>? readCursor = null,
        Action<KmBoxDiagnosticSample>? report = null, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(plan);
        Validate(plan, readCursor is not null);
        token.ThrowIfCancellationRequested();
        if (!await device.ConnectAsync(token).ConfigureAwait(false))
            throw new IOException("KMBox 握手失败。");

        try
        {
            if (plan.HoldRightButton)
            {
                await device.MouseUpAsync(MouseButton.Right, token).ConfigureAwait(false);
                await DelayAsync(plan.RightWarmupMs, token).ConfigureAwait(false);
                await device.MouseDownAsync(MouseButton.Right, token).ConfigureAwait(false);
                await DelayAsync(plan.RightWarmupMs, token).ConfigureAwait(false);
            }
            foreach (var step in plan.Steps)
            for (var iteration = 1; iteration <= step.Repeat; iteration++)
            {
                token.ThrowIfCancellationRequested();
                var started = Stopwatch.GetTimestamp();
                var before = readCursor?.Invoke();
                await ExecuteAsync(device, step, before, token).ConfigureAwait(false);
                await DelayAsync(step.SettleMs, token).ConfigureAwait(false);
                report?.Invoke(new KmBoxDiagnosticSample(step.Action, iteration, before, readCursor?.Invoke(),
                    Stopwatch.GetElapsedTime(started)));
                if (iteration < step.Repeat) await DelayAsync(step.IntervalMs, token).ConfigureAwait(false);
            }
        }
        finally
        {
            using var releaseDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                await device.ReleaseAllAsync(releaseDeadline.Token).WaitAsync(releaseDeadline.Token).ConfigureAwait(false);
            }
            finally
            {
                using var disconnectDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await device.DisconnectAsync().WaitAsync(disconnectDeadline.Token).ConfigureAwait(false);
            }
        }
    }

    private static async Task ExecuteAsync(IKmBoxDevice device, KmBoxDiagnosticStep step, Point? cursor, CancellationToken token)
    {
        switch (step.Action)
        {
            case KmBoxDiagnosticAction.RelativeMove:
                await MoveAsync(device, step.X!.Value, step.Y!.Value, step.DurationMs, token).ConfigureAwait(false);
                break;
            case KmBoxDiagnosticAction.ScreenMove:
                var dx = (long)step.X!.Value - cursor!.Value.X;
                var dy = (long)step.Y!.Value - cursor.Value.Y;
                if (dx is < short.MinValue or > short.MaxValue || dy is < short.MinValue or > short.MaxValue)
                    throw new InvalidOperationException("目标与当前位置的设备位移超出范围。");
                await MoveAsync(device, (int)dx, (int)dy, step.DurationMs, token).ConfigureAwait(false);
                break;
            case KmBoxDiagnosticAction.OriginMove:
                await device.MoveMouseToAsync(step.X!.Value, step.Y!.Value,
                    step.Origin ?? new KmBoxAbsoluteMoveOptions { TargetMoveDurationMs = step.DurationMs }, token)
                    .ConfigureAwait(false);
                break;
            case KmBoxDiagnosticAction.Click:
                await device.MouseDownAsync(step.Button, token).ConfigureAwait(false);
                await DelayAsync(step.DurationMs, token).ConfigureAwait(false);
                await device.MouseUpAsync(step.Button, token).ConfigureAwait(false);
                break;
            case KmBoxDiagnosticAction.Wheel:
                await device.WheelAsync(step.WheelDelta!.Value, token).ConfigureAwait(false);
                break;
            case KmBoxDiagnosticAction.Text:
                await device.TypeTextAsync(step.Text!, token).ConfigureAwait(false);
                if (step.PressEnter) await device.PressKeyAsync(KmBoxKeyCodes.KEY_ENTER, ct: token).ConfigureAwait(false);
                break;
        }
    }

    private static Task MoveAsync(IKmBoxDevice device, int dx, int dy, int durationMs, CancellationToken token) =>
        durationMs > 0 ? device.MoveMouseSmoothAsync(dx, dy, durationMs, token) : device.MoveMouseAsync(dx, dy, token);

    private static Task DelayAsync(int milliseconds, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return milliseconds == 0 ? Task.CompletedTask : Task.Delay(milliseconds, token);
    }

    private static void Validate(KmBoxDiagnosticPlan plan, bool canReadCursor)
    {
        if (plan.RightWarmupMs is < 0 or > 1000 || plan.Steps is not { Count: > 0 and <= 250 })
            throw new InvalidDataException("KMBox 诊断计划为空，或步骤、预热时间超出范围。");
        foreach (var step in plan.Steps)
        {
            if (step is null || !Enum.IsDefined(step.Action) || step.Repeat is < 1 or > 10000 ||
                step.DurationMs is < 0 or > 60000 || step.SettleMs is < 0 or > 10000 ||
                step.IntervalMs is < 0 or > 60000 ||
                (plan.HoldRightButton && step.Action != KmBoxDiagnosticAction.RelativeMove))
                throw new InvalidDataException("KMBox 诊断步骤无效。");

            var valid = step.Action switch
            {
                KmBoxDiagnosticAction.RelativeMove => IsDelta(step.X) && IsDelta(step.Y),
                KmBoxDiagnosticAction.ScreenMove => canReadCursor && step.X.HasValue && step.Y.HasValue,
                KmBoxDiagnosticAction.OriginMove => step.X is >= 0 and <= short.MaxValue &&
                    step.Y is >= 0 and <= short.MaxValue && IsOriginValid(step.Origin),
                KmBoxDiagnosticAction.Click => Enum.IsDefined(step.Button) && step.DurationMs <= 5000,
                KmBoxDiagnosticAction.Wheel => step.WheelDelta is >= -120 and <= 120,
                KmBoxDiagnosticAction.Text => step.Text is { Length: > 0 and <= 4096 },
                _ => false
            };
            if (!valid) throw new InvalidDataException($"KMBox 诊断步骤 {step.Action} 的参数无效。");
        }
    }

    private static bool IsDelta(int? value) => value is >= short.MinValue and <= short.MaxValue;

    private static bool IsOriginValid(KmBoxAbsoluteMoveOptions? origin) => origin is null ||
        origin is { OriginX: >= 0 and <= short.MaxValue, OriginY: >= 0 and <= short.MaxValue,
            ResetDeltaX: >= short.MinValue and < 0, ResetDeltaY: >= short.MinValue and < 0,
            ResetCount: >= 1 and <= 20, StepDelayMs: >= 0 and <= 10000, TargetMoveDurationMs: >= 0 and <= 60000 };
}
