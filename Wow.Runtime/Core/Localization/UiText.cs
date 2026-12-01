using System.Resources;

namespace Wow.Core.Localization;

internal static class UiText
{
    internal const string Chinese = "zh-CN";
    internal const string English = "en-US";

    // Keep the English catalog in the runtime assembly so it ships with client updates.
    private static readonly ResourceManager EnglishText = new(
        "Wow.Runtime.Core.Localization.EnglishText", typeof(UiText).Assembly);
    private static string _language = Chinese;

    internal static string Language
    {
        get => Volatile.Read(ref _language);
        set => Volatile.Write(ref _language, NormalizeLanguage(value));
    }

    internal static string NormalizeLanguage(string? language) =>
        string.Equals(language, English, StringComparison.OrdinalIgnoreCase) ? English : Chinese;

    internal static string Get(string text) =>
        Language == English && text.Length != 0 ? EnglishText.GetString(text) ?? text : text;

    internal static string Format(string template, params object?[] arguments) =>
        string.Format(Get(template), arguments);
}
