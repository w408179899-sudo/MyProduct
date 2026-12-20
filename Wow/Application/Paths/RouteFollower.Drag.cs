using System.Globalization;
using Wow.Core.Accounts;

namespace Wow.Application.Paths;

internal sealed record RouteDragOptions(int Prime = 3, int Tail = 0, bool Gradient = false, int MaxStep = 20,
    int StepDelayMs = 1, int RecoveryX = 10, int RecoveryY = 10,
    double YawPixelsPerDegree = 11, double PitchPixelsPerDegree = 13, bool InvertPitch = false,
    int MinCorrectionPixels = 20, int MaxPasses = 2, int SettleMs = 20, int DurationMs = 0,
    int HoldAfterMoveMs = 0, int AngleChangeSettleMs = 20, int AngleChangeTimeoutMs = 900,
    int AngleStableMs = 160, int AngleStableTimeoutMs = 1500, double MinAngleChange = .25,
    int AdjustPollWaitMs = 20, int PathPollMs = 50, double PathYawTolerance = 10,
    double MovingYawTolerance = 1.5, double TurnYawTolerance = 2.5, double PitchTolerance = 5,
    double RestartYawThreshold = 15, double DisableMovingAdjustmentDistance = 15,
    bool UseWorldPitch = true, double TargetPitch = 20, double MinTargetPitch = -65, double MaxTargetPitch = 85,
    bool UseWowCameraFeedback = false)
{
    internal bool PrecisionTurning { get; init; }
    internal double CorrectionCountsPerDegree { get; init; }

    public static RouteDragOptions ForCamera(CameraTurnCalibration calibration)
    {
        var normalized = calibration.Normalize();
        var options = FromEnvironment();
        return options with
        {
            PrecisionTurning = normalized.PrecisionTurning,
            YawPixelsPerDegree = (double?)normalized.YawPixelsPerDegree ??
                (normalized.PrecisionTurning ? 4.45 : options.YawPixelsPerDegree),
            CorrectionCountsPerDegree = (double?)normalized.YawPixelsPerDegree ?? 4.6,
            PathYawTolerance = normalized.PrecisionTurning ? 1 : options.PathYawTolerance,
            MovingYawTolerance = normalized.PrecisionTurning ? 1 : options.MovingYawTolerance,
            TurnYawTolerance = normalized.PrecisionTurning ? .5 : options.TurnYawTolerance,
            PitchPixelsPerDegree = (double?)normalized.PitchPixelsPerDegree ?? options.PitchPixelsPerDegree
        };
    }

    public static RouteDragOptions FromEnvironment() => new(
        Prime: ReadInt("AION_FACE_TARGET_DRAG_PRIME_PIXELS", 3, 0, 50, "WOWWOW_PATH_DRAG_PRIME_COUNTS"),
        Tail: ReadInt("AION_FACE_TARGET_DRAG_TAIL_PIXELS", 0, 0, 50, "WOWWOW_PATH_DRAG_TAIL_COUNTS"),
        Gradient: ReadValue("AION_FACE_TARGET_DRAG_CHUNK_MODE", "WOWWOW_PATH_DRAG_CHUNK_MODE")?.Trim().ToLowerInvariant()
            is "gradient" or "legacy",
        MaxStep: ReadInt("AION_FACE_TARGET_DRAG_STEP_PX", 20, 1, 500, "WOWWOW_PATH_DRAG_STEP_COUNTS", absolute: true),
        StepDelayMs: ReadInt("AION_FACE_TARGET_DRAG_STEP_DELAY_MS", 1, 0, 50, "WOWWOW_PATH_DRAG_STEP_DELAY_MS"),
        RecoveryX: ReadInt("WOWWOW_PATH_RECOVERY_X", 10, 0, short.MaxValue),
        RecoveryY: ReadInt("WOWWOW_PATH_RECOVERY_Y", 10, 0, short.MaxValue),
        YawPixelsPerDegree: ReadGain("WOWWOW_PATH_YAW_PIXELS_PER_DEGREE", "AION_FACE_TARGET_PIXELS_PER_DEG_ABS",
            "AION_FACE_TARGET_PIXELS_PER_DEG", 5.8),
        PitchPixelsPerDegree: ReadGain("WOWWOW_PATH_PITCH_PIXELS_PER_DEGREE", "AION_CAMERA_PITCH_PIXELS_PER_DEG_ABS",
            "AION_CAMERA_PITCH_PIXELS_PER_DEG", 8.4),
        InvertPitch: ReadBool("AION_CAMERA_PITCH_INVERT_MOUSE", false),
        MinCorrectionPixels: ReadInt("AION_FACE_TARGET_MIN_CORRECTION_PIXELS", 20, 0, 500),
        MaxPasses: ReadInt("AION_FACE_TARGET_TWO_PASS_MAX_PASSES", 2, 1, 4),
        SettleMs: ReadInt("AION_FACE_TARGET_SETTLE_MS", 20, 0, 500),
        DurationMs: ReadInt("AION_FACE_TARGET_DURATION_MS", 0, 0, 3000),
        HoldAfterMoveMs: ReadInt("AION_FACE_TARGET_MOUSE_HOLD_AFTER_MOVE_MS", 0, 0, 1000),
        AngleChangeSettleMs: ReadInt("AION_FACE_TARGET_ADAPTIVE_READ_SETTLE_MS", 20, 0, 200),
        AngleChangeTimeoutMs: ReadInt("AION_FACE_TARGET_ADAPTIVE_READ_TIMEOUT_MS", 900, 0, 2000),
        AngleStableMs: ReadInt("AION_FACE_TARGET_ADAPTIVE_STABLE_MS", 160, 0, 1000),
        AngleStableTimeoutMs: ReadInt("AION_FACE_TARGET_ADAPTIVE_STABLE_TIMEOUT_MS", 1500, 0, 5000),
        MinAngleChange: Math.Max(0, ReadDouble("AION_FACE_TARGET_ADAPTIVE_MIN_YAW_DELTA_DEG", .25)),
        AdjustPollWaitMs: ReadInt("AION_PATH_FOLLOW_ANGLE_ADJUST_POLL_WAIT_MS", 20, 0, 200),
        PathPollMs: ReadInt("AION_PATH_FOLLOW_TICK_MS", 50, 1, 2000),
        PathYawTolerance: Math.Max(.1, ReadDouble("AION_PATH_FOLLOW_YAW_TOLERANCE_DEG", 10)),
        MovingYawTolerance: Math.Max(.1, ReadDouble("AION_PATH_FOLLOW_MICRO_YAW_TOLERANCE_DEG", 1.5)),
        TurnYawTolerance: Math.Max(.1, ReadDouble("AION_FACE_TARGET_TOLERANCE_DEG", 2.5)),
        PitchTolerance: Math.Max(.5, ReadDouble("AION_PATH_FOLLOW_PITCH_TOLERANCE_DEG", 5)),
        RestartYawThreshold: Math.Max(.1, ReadDouble("AION_PATH_FOLLOW_RESTART_YAW_DEG", 15)),
        DisableMovingAdjustmentDistance: Math.Max(0, ReadDouble("AION_PATH_FOLLOW_DISABLE_MOVE_ADJUST_DISTANCE", 15)),
        UseWorldPitch: ReadBool("AION_CAMERA_USE_WORLD_TARGET_PITCH", true),
        TargetPitch: Math.Clamp(ReadDouble("AION_PATH_FOLLOW_PITCH_DEG", ReadDouble("AION_CAMERA_FIXED_PITCH_DEG", 20)), -65, 85),
        MinTargetPitch: Math.Clamp(ReadDouble("AION_CAMERA_TARGET_PITCH_MIN_DEG", -65), -89, 89),
        MaxTargetPitch: Math.Clamp(ReadDouble("AION_CAMERA_TARGET_PITCH_MAX_DEG", 85), -89, 89),
        UseWowCameraFeedback: true);

    private static string? ReadValue(string name, string? preferred = null) =>
        (preferred is null ? null : Environment.GetEnvironmentVariable(preferred)) ?? Environment.GetEnvironmentVariable(name);

    private static int ReadInt(string name, int fallback, int min, int max, string? preferred = null, bool absolute = false) =>
        int.TryParse(ReadValue(name, preferred), out var value)
            ? (int)Math.Clamp(absolute ? Math.Abs((long)value) : value, min, max)
            : fallback;

    private static double ReadDouble(string name, double fallback) =>
        double.TryParse(ReadValue(name), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value)
            ? value : fallback;

    private static double ReadGain(string wow, string absolute, string legacy, double fallback)
    {
        foreach (var key in new[] { wow, absolute, legacy })
        {
            var gain = Math.Abs(ReadDouble(key, 0));
            if (gain >= .0001) return gain;
        }
        return fallback;
    }

    private static bool ReadBool(string name, bool fallback) => ReadValue(name)?.Trim().ToLowerInvariant() switch
    {
        "true" or "1" or "yes" or "y" => true,
        null or "" => fallback,
        _ => false
    };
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
