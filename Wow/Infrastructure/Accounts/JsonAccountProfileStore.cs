using Wow.Core.Accounts;
using Wow.Infrastructure.Config;
using Wow.Infrastructure.Persistence;

namespace Wow.Infrastructure.Accounts;

internal sealed class JsonAccountProfileStore(string path) : IAccountProfileStore
{
    private readonly JsonProfileFile<AccountProfile> _file = new(path, "AccountProfiles", "账号配置",
        items => items.All(x => x is not null && x.Id != Guid.Empty && !string.IsNullOrWhiteSpace(x.Name) &&
            x.CharacterName is not null && x.GameLoginAccount is not null && x.ProtectedGameLoginPassword is not null)
        && items.Select(x => x.Id).Distinct().Count() == items.Length);

    public static string DefaultPath => WowDataPaths.Current.Accounts;

    internal IReadOnlyList<AccountProfile> ReadPublished() => SharedBagRules.Project(_file.ReadPublished());
    public IReadOnlyList<AccountProfile> Load() => SharedBagRules.Project(_file.Load());
    public IReadOnlyList<AccountProfile> Update(
        Func<IReadOnlyList<AccountProfile>, IReadOnlyList<AccountProfile>> apply, Action? rollback = null) =>
        _file.Update(current => apply(SharedBagRules.Project(current)), rollback);
}
