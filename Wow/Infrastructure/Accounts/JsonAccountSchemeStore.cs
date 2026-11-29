using Wow.Core.Accounts;
using Wow.Infrastructure.Persistence;

namespace Wow.Infrastructure.Accounts;

internal sealed class JsonAccountSchemeStore(string path) : IAccountSchemeStore
{
    private readonly JsonProfileFile<AccountScheme> _file = new(path, "AccountSchemes", "账号方案",
        items => items.All(IsValid) && items.Select(x => x.Name).Distinct(AccountScheme.NameComparer).Count() == items.Length);

    public IReadOnlyList<AccountScheme> Load() =>
        _file.Load().OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();

    public IReadOnlyList<AccountScheme> Update(Func<IReadOnlyList<AccountScheme>, IReadOnlyList<AccountScheme>> apply) =>
        _file.Update(apply);

    public bool Delete(string name)
    {
        var normalized = AccountScheme.NormalizeName(name);
        if (normalized.Length == 0)
            return false;
        var deleted = false;
        _file.Update(existing =>
        {
            var remaining = existing.Where(x => !AccountScheme.NameComparer.Equals(x.Name, normalized)).ToArray();
            deleted = remaining.Length != existing.Count;
            return remaining;
        });
        return deleted;
    }

    private static bool IsValid(AccountScheme? scheme)
    {
        if (scheme is null || scheme.Name is not { Length: > 0 and <= AccountScheme.MaximumNameLength } ||
            scheme.Name != scheme.Name.Trim() || scheme.Settings is null)
            return false;

        try
        {
            _ = scheme.Settings.Normalize();
            return true;
        }
        catch (Exception error) when (error is ArgumentException or InvalidDataException or InvalidOperationException)
        {
            return false;
        }
    }
}
