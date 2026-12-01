using Microsoft.Win32;
using Wow.Core.Localization;
using Wow.Infrastructure.Vmm;

namespace Wow.Infrastructure.Paths;

internal static class WowClientDirectory
{
    internal const string Product = "wowf";

    public static string? Find()
    {
        if (BundledNavigationArchive.Exists(AppContext.BaseDirectory))
            return Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        const string blizzard = @"Software\Blizzard Entertainment\World of Warcraft";
        foreach (var (hive, view) in new[] { (RegistryHive.LocalMachine, RegistryView.Registry32), (RegistryHive.CurrentUser, RegistryView.Default) })
        {
            using var root = RegistryKey.OpenBaseKey(hive, view);
            using var game = root.OpenSubKey(blizzard);
            if (game?.GetValue("InstallPath") is string directory && Normalize(directory) is { } found) return found;
        }
        return null;
    }

    public static string RequireMatching(string selected)
    {
        var path = Normalize(selected) ?? throw new ArgumentException("请选择包含 .build.info 的魔兽世界客户端安装目录。");
        var lines = File.ReadAllLines(Path.Combine(path, ".build.info"));
        var columns = lines.FirstOrDefault()?.Split('|').Select(value => value.Split('!')[0]).ToArray() ?? [];
        var product = Array.IndexOf(columns, "Product");
        var active = Array.IndexOf(columns, "Active");
        var version = Array.IndexOf(columns, "Version");
        var expected = WowClientOffsets.Current.SourceBuild.ToString();
        if (product >= 0 && active >= 0 && version >= 0 && lines.Skip(1).Select(line => line.Split('|')).Any(fields =>
                fields.Length == columns.Length && fields[product] == Product && fields[active] == "1" && fields[version] == expected))
            return path;
        throw new InvalidOperationException(UiText.Format("客户端目录需要安装当前支持的 WoW Forever {0}。", expected));
    }

    private static string? Normalize(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) return null;
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (File.Exists(Path.Combine(path, ".build.info"))) return path;
        if (Path.GetFileName(path).Equals("_forever_", StringComparison.OrdinalIgnoreCase) &&
            Path.GetDirectoryName(path) is { } parent && File.Exists(Path.Combine(parent, ".build.info")))
            return parent;
        return null;
    }
}
