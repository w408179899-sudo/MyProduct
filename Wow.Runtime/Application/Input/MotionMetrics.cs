using System.Diagnostics;
using System.Drawing;
using Wow.Core.Diagnostics;

namespace Wow.Application.Input;

// One writer per series. The pointer observer is joined before publishing the summary.
internal sealed class MotionMetrics
{
    private readonly long _start = Stopwatch.GetTimestamp();
    private readonly Series _send = new(), _read = new();
    private readonly List<double> _gaps = [];
    private long _lastSend;
    private long _pause;
    private double _pausedMs;
    private int _pauses;
    public int Sends => _send.Count;
    public Point? Origin, Last;
    public int Corrections, StaleReads, Rejected;
    public double? PlannedMs;
    public string? ReadFailure;
    public string Stage = "initial_read";
    public string Outcome = "arrived";
    public double ElapsedMs => Stopwatch.GetElapsedTime(_start).TotalMilliseconds;

    public void BeginBatch() => _lastSend = 0;

    public Measurement Read() => new(_read, Stopwatch.GetTimestamp());

    public Measurement Send(int dx, int dy)
    {
        var now = Stopwatch.GetTimestamp();
        if (_lastSend != 0) _gaps.Add(Stopwatch.GetElapsedTime(_lastSend, now).TotalMilliseconds);
        _lastSend = now;
        return new(_send, now, dx, dy);
    }

    public void Pause()
    {
        _pauses++;
        _pause = Stopwatch.GetTimestamp();
    }

    public void Resume()
    {
        if (_pause != 0) _pausedMs += Stopwatch.GetElapsedTime(_pause).TotalMilliseconds;
        _pause = 0;
    }

    public void Publish(IAppLogger? logger, string name, bool success, Dictionary<string, object?> fields)
    {
        if (logger is null) return;
        Resume();
        fields["outcome"] = Outcome;
        fields["stage"] = ReadFailure ?? Stage;
        fields["elapsedMs"] = Round(ElapsedMs);
        fields["sends"] = Sends;
        fields["rejected"] = Rejected;
        fields["sendAvgMs"] = _send.Average;
        fields["sendMaxMs"] = Round(_send.Max);
        fields["slowestDx"] = _send.X;
        fields["slowestDy"] = _send.Y;
        fields["reads"] = _read.Count;
        fields["readAvgMs"] = _read.Average;
        fields["readMaxMs"] = Round(_read.Max);
        if (_gaps.Count > 0)
        {
            _gaps.Sort();
            double Percentile(double fraction) => Round(_gaps[(int)Math.Ceiling(_gaps.Count * fraction) - 1]);
            fields["gapAvgMs"] = Round(_gaps.Average());
            fields["gapP95Ms"] = Percentile(.95);
            fields["gapP99Ms"] = Percentile(.99);
            fields["gapMaxMs"] = Round(_gaps[^1]);
        }
        fields["pauses"] = _pauses;
        fields["pausedMs"] = Round(_pausedMs);
        fields["staleReads"] = StaleReads;
        fields["corrections"] = Corrections;
        if (PlannedMs.HasValue) fields["plannedMs"] = Round(PlannedMs.Value);
        try
        {
            if (success && Rejected == 0) logger.Info(name, fields);
            else logger.Warn(name, fields);
        }
        catch (Exception ex) { Debug.WriteLine(ex.GetType().Name); }
    }

    private static double Round(double value) => Math.Round(value, 3);

    internal sealed class Series
    {
        public int Count, X, Y;
        public double Total, Max;
        public double Average => Count == 0 ? 0 : Round(Total / Count);
    }

    internal readonly struct Measurement(Series series, long start, int x = 0, int y = 0) : IDisposable
    {
        public void Dispose()
        {
            var ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            series.Count++;
            series.Total += ms;
            if (ms <= series.Max) return;
            series.Max = ms;
            series.X = x;
            series.Y = y;
        }
    }
}
