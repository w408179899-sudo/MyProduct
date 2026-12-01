using System.Text.Json;

namespace Wow.Cloud;

public static class CloudPlanProtocol
{
    public const string Path = "api/v1/plans";
    public const int MaximumNameLength = 80;
    public const int MaximumRequestBytes = 8 * 1024 * 1024;
}

public sealed record CloudPlanInfo(Guid Id, string Name, long Revision, int SchemaVersion,
    DateTimeOffset UpdatedAt, string UpdatedBy);

public sealed record CloudPlanDocument(CloudPlanInfo Info, JsonElement Settings);

public sealed record CloudPlanWrite(Guid OperationId, long ExpectedRevision, string Name, int SchemaVersion,
    JsonElement Settings);
