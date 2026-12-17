using System.Text.Json;
using DefinetlyNotUsageMonitor.Core.Models;

namespace DefinetlyNotUsageMonitor.Core.Settings;

/// <summary>
/// Loads and saves <see cref="AppSettings"/> as JSON in %LOCALAPPDATA%\DefinetlyNotUsageMonitor\settings.json.
/// </summary>
public sealed class SettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public string FilePath { get; }

    public SettingsStore(string? customFilePath = null)
    {
        if (!string.IsNullOrWhiteSpace(customFilePath))
        {
            FilePath = customFilePath;
        }
        else
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(localAppData))
            {
                localAppData = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            }

            FilePath = Path.Combine(localAppData, "DefinetlyNotUsageMonitor", "settings.json");
        }
    }

    public AppSettings Load()
    {
        try
        {
            if (!File.Exists(FilePath))
            {
                return new AppSettings();
            }

            var json = File.ReadAllText(FilePath);
            var settings = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) ?? new AppSettings();
            settings.ActiveProviderId = ProviderCatalog.GetOrDefault(settings.ActiveProviderId).Id;
            settings.PollIntervalSeconds = Math.Clamp(settings.PollIntervalSeconds, 15, 3600);
            settings.Flipper ??= new FlipperSettings();
            settings.CodexExecutablePath ??= string.Empty;
            settings.AntigravityExecutablePath ??= string.Empty;
            settings.Flipper.LastBluetoothAddress ??= string.Empty;
            return settings;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new AppSettings();
        }
    }

    public void Save(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        try
        {
            var dir = Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var json = JsonSerializer.Serialize(settings, JsonOptions);
            File.WriteAllText(FilePath, json);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Non-fatal: failing to persist settings should not crash the monitor.
        }
    }
}
