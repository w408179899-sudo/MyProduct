using Wow.Core.Accounts;
using Wow.Core.Localization;
using Wow.Infrastructure.Persistence;

namespace Wow.Infrastructure.Accounts;

internal sealed class JsonFreeHuntPointStore(string path) : IFreeHuntPointStore
{
    private readonly JsonProfileFile<SavedFreeHuntPoint> _file = new(path, "FreeHuntPoints", "挂机点",
        points => points.All(point => point is not null && IsNameValid(point.Name)) &&
            points.Select(point => point.Name).Distinct(AccountScheme.NameComparer).Count() == points.Length);

    public IReadOnlyList<SavedFreeHuntPoint> Load() =>
        _file.ReadPublished().OrderBy(point => point.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();

    public SavedFreeHuntPoint Save(string name, FreeHuntStart start)
    {
        var trimmed = AccountScheme.NormalizeName(name);
        if (!IsNameValid(trimmed)) throw new ArgumentException(UiText.Get("请输入有效的挂机点名称。"));
        var point = new SavedFreeHuntPoint(trimmed, start.MapId, start.Point.X, start.Point.Y, start.Point.Z);
        _file.Update(existing => existing.Any(item => AccountScheme.NameComparer.Equals(item.Name, point.Name))
            ? throw new InvalidOperationException(UiText.Get("已有同名挂机点，请换个名称。"))
            : [.. existing, point]);
        return point;
    }

    private static bool IsNameValid(string? name) => name is { Length: > 0 and <= AccountScheme.MaximumNameLength } &&
        name == name.Trim() && !name.Any(char.IsControl);
}
