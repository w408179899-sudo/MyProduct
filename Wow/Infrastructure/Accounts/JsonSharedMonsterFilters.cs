using Wow.Core.Accounts;
using Wow.Infrastructure.Persistence;

namespace Wow.Infrastructure.Accounts;

internal sealed class JsonSharedMonsterFilters(string path) : ISharedMonsterFilters
{
    private readonly JsonProfileFile<string> _file = new(path, "MonsterFilters", "共享怪物过滤",
        names => names.SequenceEqual(MonsterSelection.NormalizeNames(names)),
        defaults: () => ["兔子", "鹿", "奶牛", "猫", "绵羊"]);

    public IReadOnlyList<string> Load() => _file.ReadPublished();

    public IReadOnlyList<string> Save(IReadOnlyList<string> expected, IReadOnlyList<string> names) =>
        _file.Update(current => current.SequenceEqual(expected, MonsterSelection.Names)
            ? MonsterSelection.NormalizeNames(names)
            : throw new InvalidOperationException("共享过滤名单已被修改，请核对当前名单后重试。"));
}
