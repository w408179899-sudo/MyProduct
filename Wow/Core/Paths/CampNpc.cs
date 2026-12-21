using System.Text.Json.Serialization;
using Wow.Core.Accounts;
using Wow.Core.Skills;

namespace Wow.Core.Paths;

[Flags]
[JsonConverter(typeof(JsonStringEnumConverter<CampNpcServices>))]
internal enum CampNpcServices { None = 0, Vendor = 1, Repair = 2, Auction = 4, Flight = 8, Skinning = 16 }

internal sealed record CampNpc(Guid ObjectId, uint EntryId, string Name, uint MapId, HuntRoutePoint Position,
    CampNpcServices Services)
{
    public DateTimeOffset? ObservedAt { get; init; }
    internal bool IsValid => ObjectId != Guid.Empty && EntryId != 0 &&
        Name is { Length: > 0 and <= 128 } && !string.IsNullOrWhiteSpace(Name) && !Name.Any(char.IsControl);
}

internal sealed record CampNpcSurvey(SkillGameSession Session, CampNpc[] Npcs);
internal sealed record CampNpcSaveResult(int Found, int Added, int Updated);
