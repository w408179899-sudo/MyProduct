using System.Text.Json.Serialization;
using Wow.Application.Scheduling;
using Wow.Core.Input;

namespace Wow.Core.Accounts;

internal sealed record AccountProfile(Guid Id, string Name, string CharacterName, Guid? HardwareProfileId)
{
    public string GameLoginAccount { get; init; } = "";
    public string ProtectedGameLoginPassword { get; init; } = "";
    public bool EnableFileLogging { get; init; } = true;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public HuntRhythm? Rhythm { get; init; }
    public DailyScheduleSettings? Schedule { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public PointMouseMovementMode PointMouseMovement => PointMouseMovementMode.Natural;
    public string SchemeName { get; init; } = "";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CloudPlanBinding? CloudPlan { get; init; }
    public AccountAutomationSettings Automation { get; init; } = new();
#if WOW_LOCAL_AUCTION
    public AuctionFavorite[] AuctionFavorites { get; init; } = [];
#endif
}

internal interface IAccountProfileStore
{
    IReadOnlyList<AccountProfile> Load();
    IReadOnlyList<AccountProfile> Update(Func<IReadOnlyList<AccountProfile>, IReadOnlyList<AccountProfile>> apply,
        Action? rollback = null);
}
