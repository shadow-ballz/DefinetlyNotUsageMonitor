namespace DefinetlyNotUsageMonitor.Core.Settings;

/// <summary>
/// Flipper Zero output configuration.
/// </summary>
public sealed class FlipperSettings
{
    public bool Enabled { get; set; } = true;
    public string LastBluetoothAddress { get; set; } = string.Empty;
}

/// <summary>
/// Persisted application preferences stored in LocalAppData.
/// </summary>
public sealed class AppSettings
{
    public string ActiveProviderId { get; set; } = "codex";
    public string CodexExecutablePath { get; set; } = string.Empty;
    public string AntigravityExecutablePath { get; set; } = string.Empty;
    public int PollIntervalSeconds { get; set; } = 60;
    public bool ShowRemainingPercent { get; set; } = true;
    public bool SharingEnabled { get; set; } = true;
    public FlipperSettings Flipper { get; set; } = new();
}
