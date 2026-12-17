using System.Text.Json.Serialization;
using Wow.Core.Paths;

namespace Wow.Core.Accounts;

internal sealed record MaintenanceNpcSettings(CleanupNpcBinding? CleanupNpc, CleanupNpcBinding? RepairNpc,
    CleanupNpcBinding? ArrowNpc, int ArrowRestockThreshold)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CleanupNpcBinding? AuctionNpc { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? FixedCity { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool UseCityHearthstone { get; init; }

    internal static MaintenanceNpcSettings From(MaintenanceSettings settings) =>
        new(settings.CleanupNpc, settings.RepairNpc, settings.ArrowNpc, settings.ArrowRestockThreshold)
        { AuctionNpc = settings.AuctionNpc, FixedCity = settings.FixedCity, UseCityHearthstone = settings.UseCityHearthstone };

    internal MaintenanceNpcSettings Normalize() => this with
    {
        CleanupNpc = CleanupNpc is { IsValid: true, SellsGoods: true, Position: not null } ? CleanupNpc : null,
        RepairNpc = RepairNpc is { IsValid: true, CanRepair: true, Position: not null } ? RepairNpc : null,
        ArrowNpc = ArrowNpc is { IsValid: true, SellsGoods: true, Position: not null } ? ArrowNpc : null,
        AuctionNpc = AuctionNpc is { IsValid: true, CanAuction: true, Position: not null } ? AuctionNpc : null,
        ArrowRestockThreshold = Math.Clamp(ArrowRestockThreshold, 0, MaintenanceSettings.MaximumArrowRestockThreshold)
    };

    internal MaintenanceSettings ApplyTo(MaintenanceSettings settings) => settings with
    {
        CleanupNpc = CleanupNpc,
        RepairNpc = RepairNpc,
        ArrowNpc = ArrowNpc,
        AuctionNpc = AuctionNpc,
        FixedCity = FixedCity,
        UseCityHearthstone = UseCityHearthstone,
        ArrowRestockThreshold = ArrowRestockThreshold
    };
}

internal sealed record MaintenanceScheme(Guid Id, string Name, MaintenanceNpcSettings Npcs);

internal interface IMaintenanceSchemeStore
{
    IReadOnlyList<MaintenanceScheme> Load();
    MaintenanceScheme Save(string name, MaintenanceNpcSettings settings, MaintenanceScheme? expected = null);
}
