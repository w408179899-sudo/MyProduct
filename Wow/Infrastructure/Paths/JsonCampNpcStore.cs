using Wow.Core.Paths;
using Wow.Infrastructure.Persistence;

namespace Wow.Infrastructure.Paths;

internal sealed class JsonCampNpcStore(string path)
{
    private readonly JsonProfileFile<CampNpc> _file = new(path, "CampNpcs", "营地 NPC", rows =>
        rows.All(row => row is { IsValid: true }) && rows.Select(row => (row.MapId, row.ObjectId)).Distinct().Count() == rows.Length);

    internal IReadOnlyList<CampNpc> Load() => _file.Load();

    internal CampNpcSaveResult Save(IReadOnlyList<CampNpc> observed)
    {
        if (observed.Count == 0) return new(0, 0, 0);
        var added = 0;
        var updated = 0;
        var currentIds = observed.Select(npc => (npc.MapId, npc.ObjectId)).ToHashSet();
        _file.Update(current =>
        {
            var rows = current.ToList();
            foreach (var npc in observed)
            {
                var index = rows.FindIndex(previous => previous.MapId == npc.MapId && previous.ObjectId == npc.ObjectId);
                if (index < 0)
                {
                    // A new instance may assign a different GUID to the same standing NPC.
                    var nearby = rows.Select((previous, i) => (previous, i)).Where(row =>
                        row.previous.MapId == npc.MapId && row.previous.EntryId == npc.EntryId &&
                        !currentIds.Contains((row.previous.MapId, row.previous.ObjectId)) &&
                        PathRecordingBuffer.Distance(row.previous.Position, npc.Position) <= 3).Take(2).ToArray();
                    if (nearby.Length == 1) index = nearby[0].i;
                }
                if (index < 0)
                {
                    rows.Add(npc);
                    added++;
                }
                else if (rows[index] != npc)
                {
                    rows[index] = npc;
                    updated++;
                }
            }
            return rows;
        });
        return new(observed.Count, added, updated);
    }
}
