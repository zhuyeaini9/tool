using System.IO;
using System.Text.Json;

namespace MyTexPacker.Core;

public static class RecentProjectsStore
{
    public const int MaxItems = 10;

    private static string StoreFilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "MyTexPacker",
        "recent.json");

    public static List<string> Load(string? customPath = null)
    {
        string path = customPath ?? StoreFilePath;
        try
        {
            if (!File.Exists(path)) return new List<string>();
            string json = File.ReadAllText(path);
            var list = JsonSerializer.Deserialize<List<string>>(json);
            return list?.Where(p => !string.IsNullOrWhiteSpace(p)).Take(MaxItems).ToList()
                   ?? new List<string>();
        }
        catch
        {
            return new List<string>();
        }
    }

    public static void Save(IEnumerable<string> paths, string? customPath = null)
    {
        string path = customPath ?? StoreFilePath;
        try
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var clean = paths
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(MaxItems)
                .ToList();

            string json = JsonSerializer.Serialize(clean, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(path, json);
        }
        catch
        {
            // Ignore settings write failures
        }
    }

    public static List<string> AddRecent(List<string> current, string filePath)
    {
        string full = Path.GetFullPath(filePath);
        var updated = new List<string> { full };
        foreach (var item in current)
        {
            if (!item.Equals(full, StringComparison.OrdinalIgnoreCase))
                updated.Add(item);
            if (updated.Count >= MaxItems)
                break;
        }
        return updated;
    }
}
