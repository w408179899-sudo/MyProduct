using Wow.Core.Accounts;
using Wow.Core.Localization;
using Wow.Infrastructure.Persistence;

namespace Wow.Infrastructure.Accounts;

internal sealed class JsonMaintenanceSchemeStore(string path) : IMaintenanceSchemeStore
{
    private readonly JsonProfileFile<MaintenanceScheme> _file = new(path, "MaintenanceSchemes", "整备方案",
        items => items.All(IsValid) && items.Select(item => item.Id).Distinct().Count() == items.Length &&
            items.Select(item => item.Name).Distinct(AccountScheme.NameComparer).Count() == items.Length);

    public IReadOnlyList<MaintenanceScheme> Load() =>
        _file.Load().OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();

    public MaintenanceScheme Save(string name, MaintenanceNpcSettings settings, MaintenanceScheme? expected = null)
    {
        var normalized = AccountScheme.NormalizeName(name);
        if (normalized.Length == 0) throw new ArgumentException(UiText.Get("请填写整备方案名。"));
        var saved = new MaintenanceScheme(expected?.Id ?? Guid.NewGuid(), normalized, settings.Normalize());
        _file.Update(existing =>
        {
            if (expected is not null && existing.SingleOrDefault(item => item.Id == expected.Id) != expected)
                throw new InvalidOperationException(UiText.Get("整备方案已在别处修改，请重新载入。"));
            if (existing.Any(item => item.Id != saved.Id && AccountScheme.NameComparer.Equals(item.Name, saved.Name)))
                throw new InvalidOperationException(UiText.Get("已有同名整备方案。请选择该方案后更新，或使用新名称。"));
            return [.. existing.Where(item => item.Id != saved.Id), saved];
        });
        return saved;
    }

    private static bool IsValid(MaintenanceScheme? scheme) => scheme is
        { Name.Length: > 0 and <= AccountScheme.MaximumNameLength, Npcs: not null } &&
        scheme.Id != Guid.Empty && scheme.Name == scheme.Name.Trim() && scheme.Npcs == scheme.Npcs.Normalize();
}
