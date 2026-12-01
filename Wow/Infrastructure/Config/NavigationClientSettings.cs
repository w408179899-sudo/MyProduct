using Wow.Infrastructure.Accounts;
using Wow.Infrastructure.Paths;
using Wow.Infrastructure.Persistence;

namespace Wow.Infrastructure.Config;

internal sealed class NavigationClientSettings(WowDataPaths paths)
{
    private readonly JsonProfileFile<Settings> _file = new(paths.NavigationSettings, "NavigationClientSettings", "客户端目录",
        entries => entries.Length <= 1 && entries.All(entry => entry?.Directory is not null));
    private readonly Lazy<string?> _legacyDirectory = new(() => FindLegacyDirectory(paths.Accounts));

    public string ReadConfiguredDirectory()
    {
        if (_file.ReadPublished().SingleOrDefault() is { } settings) return settings.Directory;
        if (_legacyDirectory.Value is not { } legacy) return "";
        return _file.Update(current => current.Count == 0 ? [new(legacy)] : current).Single().Directory;
    }

    public string Resolve()
    {
        var configured = ReadConfiguredDirectory();
        return configured.Length > 0 ? configured : WowClientDirectory.Find() ?? "";
    }

    public void Save(string directory)
    {
        var normalized = Validate(directory);
        _file.Update(_ => [new(normalized)]);
    }

    private static string Validate(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) return "";
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory.Trim()));
        if (!BundledNavigationArchive.Exists(path)) return WowClientDirectory.RequireMatching(path);
        using var archive = BundledNavigationArchive.Open(path);
        return path;
    }

    private static string? FindLegacyDirectory(string accounts)
    {
        var prior = new JsonAccountProfileStore(accounts).Load()
            .Select(profile => profile.Automation?.FreeHunt?.LegacyClientDirectory)
            .Where(directory => !string.IsNullOrWhiteSpace(directory))
            .Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var directory in prior)
        {
            try { return Validate(directory!); }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or InvalidOperationException) { }
        }
        return null;
    }

    private sealed record Settings(string Directory);
}
