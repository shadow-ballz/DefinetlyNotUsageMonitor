using DefinetlyNotUsageMonitor.Core.Models;

namespace DefinetlyNotUsageMonitor.Core.Providers;

/// <summary>
/// Contract for a local quota source capable of returning one or more provider snapshots.
/// </summary>
public interface IUsageProvider
{
    IReadOnlyList<ProviderDescriptor> SupportedProviders { get; }
    string? ExecutablePath { get; }
    bool IsConfigured { get; }
    Task<IReadOnlyDictionary<string, UsageSnapshot>> FetchAsync(CancellationToken ct);
}
