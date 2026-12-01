using Wow.Core.Localization;
namespace Wow.Core.Accounts;

internal sealed record AccountScheme(string Name, AccountAutomationSettings Settings)
{
    public Guid Revision { get; init; }

    internal const int MaximumNameLength = 80;
    internal static StringComparer NameComparer { get; } = StringComparer.OrdinalIgnoreCase;

    internal static string NormalizeName(string name)
    {
        var trimmed = name.Trim();
        if (trimmed.Length > MaximumNameLength)
            throw new ArgumentException(UiText.Format("方案名不能超过 {0} 个字符。", MaximumNameLength));
        return trimmed;
    }
}

internal interface IAccountSchemeStore
{
    IReadOnlyList<AccountScheme> Load();
    IReadOnlyList<AccountScheme> Update(Func<IReadOnlyList<AccountScheme>, IReadOnlyList<AccountScheme>> apply);
    bool Delete(string name);
}
