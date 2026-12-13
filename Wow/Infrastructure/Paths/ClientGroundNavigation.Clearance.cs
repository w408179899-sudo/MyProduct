using DotRecast.Core.Numerics;
using DotRecast.Detour;

namespace Wow.Infrastructure.Paths;

internal static partial class ClientGroundNavigation
{
    private const float PreferredClearance = 2.5f;
    private static readonly float[] CornerOffsets = [.75f, 1.5f, 2.5f, 3.5f];

    private sealed class GroundClearanceFilter(DtNavMesh mesh, CancellationToken token) : IDtQueryFilter
    {
        private readonly DtQueryDefaultFilter _filter = new();
        // Distance-to-wall has its own scratch state and must not use the active A* query.
        private readonly DtNavMeshQuery _walls = new(mesh);
        private readonly Dictionary<(long Prior, long Current, long Next), float> _penalties = [];

        public bool PassFilter(long reference, DtMeshTile tile, DtPoly polygon) =>
            _filter.PassFilter(reference, tile, polygon);

        public float GetCost(RcVec3f start, RcVec3f end, long prior, DtMeshTile priorTile, DtPoly priorPoly,
            long current, DtMeshTile currentTile, DtPoly currentPoly, long next, DtMeshTile nextTile, DtPoly nextPoly)
        {
            token.ThrowIfCancellationRequested();
            var distance = RcVec3f.Distance(start, end);
            if (distance < .2f || currentPoly.GetPolyType() != DtPolyTypes.DT_POLYTYPE_GROUND) return distance;
            var key = (prior, current, next);
            if (!_penalties.TryGetValue(key, out var penalty))
            {
                var sample = RcVec3f.Lerp(start, end, .5f);
                var shortage = 1 - WallClearance(_walls, _filter, current, sample) / PreferredClearance;
                penalty = 1 + 4 * shortage * shortage;
                _penalties.Add(key, penalty);
            }
            return distance * penalty;
        }
    }

    private static float WallClearance(DtNavMeshQuery query, IDtQueryFilter filter, long polygon, RcVec3f point) =>
        query.FindDistanceToWall(polygon, point, PreferredClearance, filter, out var distance, out _, out _).Succeeded()
            ? distance : 0;

    private static RcVec3f[] CenterGroundCorners(DtNavMeshQuery query, IDtQueryFilter filter, RcVec3f start,
        List<RcVec3f> points, CancellationToken token, out RcVec3f[] centered)
    {
        centered = [];
        if (points.Count < 2) return points.ToArray();
        var result = new List<RcVec3f>(points.Count);
        var adjusted = new List<RcVec3f>();
        var previous = start;
        for (var index = 0; index < points.Count - 1; index++)
        {
            token.ThrowIfCancellationRequested();
            var point = points[index];
            var next = points[index + 1];
            if (!Project(query, filter, point, out var reference, out var ground) ||
                WallClearance(query, filter, reference, ground) >= .85f ||
                Math.Abs(previous.Y - point.Y) > 1.5f || Math.Abs(point.Y - next.Y) > 1.5f)
            {
                result.Add(previous = point);
                continue;
            }

            // A bevel at the inside edge can produce two adjacent funnel vertices for one bend.
            var merge = index + 2 < points.Count && HorizontalDistance(point, next) <= 3.75f &&
                Math.Abs(next.Y - points[index + 2].Y) <= 1.5f;
            var center = merge ? FindCenteredPoint(RcVec3f.Lerp(point, next, .5f), previous, points[index + 2]) : null;
            if (center.HasValue) index++;
            else center = FindCenteredPoint(point, previous, next);
            if (center.HasValue) adjusted.Add(center.Value);
            result.Add(previous = center ?? point);
        }
        result.Add(points[^1]);
        centered = adjusted.ToArray();
        return result.ToArray();

        RcVec3f? FindCenteredPoint(RcVec3f origin, RcVec3f from, RcVec3f to)
        {
            RcVec3f? best = null;
            var bestClearance = .8f;
            var bestLength = float.PositiveInfinity;
            if (!Project(query, filter, from, out var fromRef, out var a) ||
                !Project(query, filter, to, out var toRef, out var b)) return null;
            foreach (var radius in CornerOffsets)
            foreach (var direction in RecoveryDirections)
            {
                var sample = new RcVec3f(origin.X + radius * direction.X, origin.Y, origin.Z + radius * direction.Y);
                if (!Project(query, filter, sample, out var candidateRef, out var candidate,
                    heightTolerance: .45f, horizontalTolerance: .20f)) continue;
                var clearance = WallClearance(query, filter, candidateRef, candidate);
                var length = HorizontalDistance(a, candidate) + HorizontalDistance(candidate, b);
                if (clearance < bestClearance || clearance <= bestClearance + .01f && length >= bestLength ||
                    !HasContinuousGround(query, filter, fromRef, a, candidateRef, candidate) ||
                    !HasContinuousGround(query, filter, candidateRef, candidate, toRef, b)) continue;
                best = candidate;
                bestClearance = clearance;
                bestLength = length;
            }
            return best;
        }
    }

    private static bool HasContinuousGround(DtNavMeshQuery query, IDtQueryFilter filter, long startRef,
        RcVec3f start, long endRef, RcVec3f end)
    {
        Span<long> polygons = stackalloc long[512];
        return query.Raycast(startRef, start, end, filter, out var hit, out _, polygons, out var count, polygons.Length).Succeeded() &&
            hit >= 1 && count > 0 && polygons[count - 1] == endRef;
    }
}
