using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Paths;
using Wow.Core.Radar;
using Wow.Infrastructure.Accounts;

namespace Wow.Application.Accounts;

internal sealed record AccountRunConfiguration(AccountAutomationSettings Automation, string[] ExcludedMonsters,
    string[] RevivePriorities, NavigationRadarMap[]? RadarMaps)
{
    public static async Task<AccountRunConfiguration> ResolveAsync(AccountProfile account, CloudPlanClient cloud,
        ISharedRouteStore localRoutes, ISharedMonsterFilters localFilters, IAppLogger logger, CancellationToken token,
        IMaintenanceSchemeStore? maintenanceSchemes = null)
    {
        if (account.CloudPlan is not { } binding)
        {
            var local = account.Automation?.Normalize() ?? new();
            if (!local.AutoHuntEnabled || !local.HasSkillWork)
                return new(local, [], [], local.PortableRules?.RadarMaps);
            return FromLocal(local, localRoutes, localFilters, maintenanceSchemes);
        }

        var loaded = await cloud.LoadAsync(binding, allowCache: true, token).ConfigureAwait(false);
        logger.Info("worker.cloud_plan.loaded", new Dictionary<string, object?>
        {
            ["planId"] = binding.Id,
            ["revision"] = loaded.Document.Info.Revision,
            ["fromCache"] = loaded.FromCache,
            ["downloadedAt"] = loaded.DownloadedAt
        });
        return new(loaded.Settings.Automation.WithLists(SharedBagRules.Rules(account).Normalize()), loaded.Settings.ExcludedMonsters, loaded.Settings.RevivePriorities,
            loaded.Settings.RadarMaps);
    }

    public static AccountRunConfiguration FromLocal(AccountAutomationSettings settings, ISharedRouteStore? routeStore,
        ISharedMonsterFilters? filters, IMaintenanceSchemeStore? maintenanceSchemes = null)
    {
        var automation = ApplyMaintenanceScheme(settings.Normalize(), maintenanceSchemes);
        if (automation.PortableRules is { } rules)
            return new(automation, rules.ExcludedMonsters ?? [], rules.RevivePriorities ?? [], rules.RadarMaps ?? []);

        var routes = routeStore?.Load() ?? [];
        var revive = routes.FirstOrDefault(route => MonsterSelection.Names.Equals(route.Name, automation.ReviveRoute.Name));
        if (automation.AutoHuntEnabled && automation.Mode == HuntMode.Stationary)
        {
            var hunt = routes.FirstOrDefault(route => MonsterSelection.Names.Equals(route.Name, automation.HuntRoute.Name));
            automation = automation with
            {
                ReviveRoute = automation.ReviveRoute.WithSharedStationaryRadius(revive?.BoundStationaryRadius),
                HuntRoute = automation.HuntRoute.WithSharedStationaryRadius(hunt?.BoundStationaryRadius)
            };
        }
        return new(automation, (filters?.Load() ?? []).ToArray(),
            revive?.MonsterKillPriorities ?? automation.UnboundMonsterPriorities ?? [], null);
    }

    private static AccountAutomationSettings ApplyMaintenanceScheme(AccountAutomationSettings automation, IMaintenanceSchemeStore? schemes) =>
        automation.Maintenance.SchemeId is { } id && schemes?.Load().SingleOrDefault(item => item.Id == id) is { } selected
            ? automation with { Maintenance = selected.Npcs.ApplyTo(automation.Maintenance) }
            : automation;
}
