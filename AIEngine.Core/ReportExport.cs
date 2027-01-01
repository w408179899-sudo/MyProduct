using System.Text.Json;
namespace AIEngine.Core;

public static class ReportExport
{
    public static void Write(string directory, string json)
    {
        var report = Wire.Parse(json);
        var summary = report.S("summary");
        var target = Path.GetFullPath(directory);
        if (Directory.Exists(target)) throw new IOException("Choose a new report directory");
        var temp = target + "." + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(temp);
        try
        {
            File.WriteAllText(Path.Combine(temp, "summary.json"), JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
            File.WriteAllText(Path.Combine(temp, "summary.txt"), summary);
            Directory.Move(temp, target);
        }
        finally
        {
            if (Directory.Exists(temp))
            {
                foreach (var name in new[] { "summary.json", "summary.txt" }) File.Delete(Path.Combine(temp, name));
                Directory.Delete(temp);
            }
        }
    }
}
