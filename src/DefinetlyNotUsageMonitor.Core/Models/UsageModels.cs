namespace DefinetlyNotUsageMonitor.Core.Models;

/// <summary>
/// Describes a single quota provider group exposed in the UI and outputs.
/// </summary>
public sealed record ProviderDescriptor(
    string Id,
    string DisplayName,
    string ShortTag,
    string EngineKind);

/// <summary>
/// Registry of built-in usage provider descriptors.
/// </summary>
public static class ProviderCatalog
{
    public static readonly ProviderDescriptor Codex =
        new("codex", "Codex", "CODEX", "codex");

    public static readonly ProviderDescriptor Gemini =
        new("gemini", "Gemini (Antigravity)", "GEMINI", "antigravity");

    public static readonly ProviderDescriptor AntigravityThirdParty =
        new("agy-3p", "Claude & GPT (Antigravity)", "AGY-3P", "antigravity");

    public static IReadOnlyList<ProviderDescriptor> All { get; } =
    [
        Codex,
        Gemini,
        AntigravityThirdParty,
    ];

    public static ProviderDescriptor? Find(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        foreach (var provider in All)
        {
            if (string.Equals(provider.Id, id, StringComparison.OrdinalIgnoreCase))
            {
                return provider;
            }
        }

        return null;
    }

    public static ProviderDescriptor GetOrDefault(string? id)
        => Find(id) ?? Codex;
}

/// <summary>
/// Represents a single quota time window (e.g. 5-hour or 7-day).
/// </summary>
public sealed record QuotaWindow(
    int UsedPercent,
    int DurationMinutes,
    DateTimeOffset? ResetsAtUtc)
{
    public int RemainingPercent => Math.Clamp(100 - UsedPercent, 0, 100);

    public string FormatSpan()
    {
        if (DurationMinutes <= 0)
        {
            return "—";
        }

        if (DurationMinutes % 1440 == 0)
        {
            return $"{DurationMinutes / 1440} d";
        }

        if (DurationMinutes % 60 == 0)
        {
            return $"{DurationMinutes / 60} h";
        }

        return $"{DurationMinutes} min";
    }

    public string FormatCountdown(DateTimeOffset now)
    {
        if (ResetsAtUtc is null)
        {
            return UsedPercent == 0 ? "Full allowance · ready" : "Reset time unavailable";
        }

        var remaining = ResetsAtUtc.Value - now;
        if (remaining <= TimeSpan.Zero)
        {
            return "Waiting for a fresh reading";
        }

        var totalSeconds = (long)remaining.TotalSeconds;
        var days = totalSeconds / 86400;
        var hours = (totalSeconds % 86400) / 3600;
        var minutes = (totalSeconds % 3600) / 60;

        if (days > 0)
        {
            return $"Resets in {days} d {hours} h";
        }

        if (hours > 0)
        {
            return $"Resets in {hours} h {minutes:D2} min";
        }

        return minutes > 0 ? $"Resets in {minutes} min" : "Resets in less than a minute";
    }
}

/// <summary>
/// Immutable snapshot of usage data for a provider at a point in time.
/// </summary>
public sealed record UsageSnapshot(
    string ProviderId,
    string ShortTag,
    string BucketLabel,
    DateTimeOffset FetchedAtUtc,
    QuotaWindow? PrimaryWindow,
    QuotaWindow? SecondaryWindow);

/// <summary>
/// Current UI-facing state for a provider.
/// </summary>
public sealed record ProviderState(
    ProviderDescriptor Descriptor,
    UsageSnapshot? Snapshot,
    string? ErrorMessage,
    bool IsRefreshing);
