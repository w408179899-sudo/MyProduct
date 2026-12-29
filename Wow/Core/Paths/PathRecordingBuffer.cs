using System.Text.Json.Serialization;
using Wow.Core.Accounts;

namespace Wow.Core.Paths;

internal sealed record RadarPlayer(Guid Id, HuntRoutePoint Position, bool Enemy, byte? ClassId);

internal sealed record RadarUnits(DateTimeOffset CapturedAt, NearbyMonster[] Monsters, RadarPlayer[] Players);

internal sealed record RoutePosition(uint MapId, HuntRoutePoint Point, DateTimeOffset CapturedAt)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RadarActiveRoute? ActiveRoute { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RadarUnits? RadarUnits { get; init; }
}

internal enum RecordPointResult { Added, TooClose, DifferentMap }

internal sealed class PathRecordingBuffer
{
    private const int UndoLimit = 50;
    private readonly List<HuntRoutePoint> _points = [];
    private readonly List<(HuntRoutePoint[] Points, uint? MapId, int Selection)> _history = [];

    public IReadOnlyList<HuntRoutePoint> Points => _points;
    public uint? MapId { get; private set; }
    public int Skipped { get; private set; }
    public bool CanUndo => _history.Count > 0;

    public void Load(IEnumerable<HuntRoutePoint> points, uint? mapId)
    {
        ReplacePoints(points, mapId);
        Skipped = 0;
        _history.Clear();
    }

    public bool AcceptsMap(uint mapId) => MapId is null || MapId == mapId;

    public RecordPointResult Append(RoutePosition position, decimal spacing, int selection, out double distance)
    {
        distance = 0;
        if (!AcceptsMap(position.MapId)) return RecordPointResult.DifferentMap;
        if (_points.Count > 0)
        {
            distance = Distance(_points[^1], position.Point);
            if (distance < (double)Math.Clamp(spacing, 0.3m, 100m))
            {
                Skipped++;
                return RecordPointResult.TooClose;
            }
        }

        Remember(selection);
        if (_points.Count == 0) MapId = position.MapId;
        _points.Add(position.Point with { RecordedAt = position.CapturedAt });
        return RecordPointResult.Added;
    }

    public void Insert(int index, HuntRoutePoint point, int selection)
    {
        Remember(selection);
        _points.Insert(index, point);
    }

    public void Replace(int index, HuntRoutePoint point)
    {
        Remember(index);
        _points[index] = point;
    }

    public void Delete(int index)
    {
        Remember(index);
        _points.RemoveAt(index);
    }

    public void Clear(int selection)
    {
        Remember(selection);
        ReplacePoints([], null);
        Skipped = 0;
    }

    public int Undo()
    {
        var previous = _history[^1];
        _history.RemoveAt(_history.Count - 1);
        ReplacePoints(previous.Points, previous.MapId);
        return previous.Selection;
    }

    private void ReplacePoints(IEnumerable<HuntRoutePoint> points, uint? mapId)
    {
        _points.Clear();
        _points.AddRange(points);
        MapId = mapId;
    }

    private void Remember(int selection)
    {
        if (_history.Count == UndoLimit) _history.RemoveAt(0);
        _history.Add((_points.ToArray(), MapId, selection));
    }

    public static double Distance(HuntRoutePoint left, HuntRoutePoint right)
    {
        var dx = (double)right.X - (double)left.X;
        var dy = (double)right.Y - (double)left.Y;
        var dz = (double)right.Z - (double)left.Z;
        return Math.Sqrt(dx * dx + dy * dy + dz * dz);
    }
}
