using DefinetlyNotUsageMonitor.Core.Models;

namespace DefinetlyNotUsageMonitor.Core.Outputs;

/// <summary>
/// Contract for modular usage output targets (Flipper BLE/USB, HTTP JSON, LAN Web UI, etc.).
/// </summary>
public interface IUsageOutput : IAsyncDisposable
{
    string Id { get; }
    string DisplayName { get; }
    bool IsRunning { get; }
    string ConnectionStatus { get; }

    event EventHandler<string>? StatusChanged;
    event EventHandler<string>? LogMessage;
    event EventHandler? RefreshRequested;
    event EventHandler<int>? StepProviderRequested;

    Task StartAsync(CancellationToken ct);
    Task StopAsync(CancellationToken ct);
    Task PublishAsync(UsageSnapshot? snapshot, string providerTag, string? errorMessage, CancellationToken ct);
}
