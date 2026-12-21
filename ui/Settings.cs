using System.IO;
using System.Text.Json;

namespace ProtectCleaner;

public sealed class AppSettings
{
    public string Theme { get; set; } = "fluent-dark";
    public bool Compact { get; set; } = true;
    public bool HideLow { get; set; }
    public bool ShowDetails { get; set; } = true;
    public bool ShowLog { get; set; } = true;
    public double Width { get; set; } = 1320;
    public double Height { get; set; } = 820;

    // online update (subscribe to a manifest feed + channel)
    public string UpdateFeedUrl { get; set; } = UpdateService.DefaultFeedUrl;
    public string UpdateChannel { get; set; } = "stable";
    public bool AutoCheckUpdates { get; set; } = true;
}

public static class SettingsStore
{
    private static readonly string Folder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ProtectCleaner");
    private static readonly string FilePath = Path.Combine(Folder, "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new AppSettings();
                var feed = (settings.UpdateFeedUrl ?? "").Trim();
                if (string.IsNullOrEmpty(feed) ||
                    feed.Equals("https://github.com/SingcaiGorlan/protect-cleaner", StringComparison.OrdinalIgnoreCase) ||
                    feed.Equals("https://github.com/SingcaiGorlan/protect-cleaner/", StringComparison.OrdinalIgnoreCase))
                {
                    // empty or an accidentally pasted repo page instead of the manifest URL
                    settings.UpdateFeedUrl = UpdateService.DefaultFeedUrl;
                }
                if (string.IsNullOrWhiteSpace(settings.UpdateChannel))
                    settings.UpdateChannel = "stable";
                return settings;
            }
        }
        catch { /* corrupted settings: fall back to defaults */ }
        return new AppSettings();
    }

    public static void Save(AppSettings settings)
    {
        try
        {
            Directory.CreateDirectory(Folder);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { /* best effort */ }
    }
}
