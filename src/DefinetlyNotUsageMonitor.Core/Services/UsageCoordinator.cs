using DefinetlyNotUsageMonitor.Core.Models;
using DefinetlyNotUsageMonitor.Core.Outputs;
using DefinetlyNotUsageMonitor.Core.Providers;
using DefinetlyNotUsageMonitor.Core.Settings;

namespace DefinetlyNotUsageMonitor.Core.Services;

/// <summary>
/// Orchestrates background quota polling, caching, active provider switching, and output publishing.
/// </summary>
public sealed class UsageCoordinator : IAsyncDisposable
{
    private readonly SettingsStore _settingsStore;
    private readonly CodexCliProvider _codexProvider;
    private readonly AntigravityCliProvider _antigravityProvider;
    private readonly List<IUsageOutput> _outputs = [];

    private readonly object _stateLock = new();
    private readonly Dictionary<string, UsageSnapshot> _snapshots = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _errors = new(StringComparer.Ordinal);
    private readonly HashSet<string> _refreshing = new(StringComparer.Ordinal);

    private readonly SemaphoreSlim _pollSignal = new(0, 1);
    private CancellationTokenSource? _runCts;
    private Task? _pollLoopTask;

    public UsageCoordinator(
        SettingsStore settingsStore,
        CodexCliProvider? codexProvider = null,
        AntigravityCliProvider? antigravityProvider = null)
    {
        _settingsStore = settingsStore;
        _codexProvider = codexProvider ?? new CodexCliProvider();
        _antigravityProvider = antigravityProvider ?? new AntigravityCliProvider();
        Settings = _settingsStore.Load();
    }

    public AppSettings Settings { get; }

    public string ActiveProviderId
    {
        get
        {
            lock (_stateLock)
            {
                return Settings.ActiveProviderId;
            }
        }
    }

    public string? EffectiveCodexPath => _codexProvider.ExecutablePath;
    public string? EffectiveAntigravityPath => _antigravityProvider.ExecutablePath;

    public event EventHandler? StateChanged;
    public event EventHandler<string>? ActiveProviderChanged;
    public event EventHandler<string>? LogEmitted;

    public void RegisterOutput(IUsageOutput output)
    {
        ArgumentNullException.ThrowIfNull(output);
        _outputs.Add(output);
        output.RefreshRequested += OnOutputRefreshRequested;
        output.StepProviderRequested += OnOutputStepProviderRequested;
        output.LogMessage += (_, msg) => EmitLog($"[{output.DisplayName}] {msg}");
        output.StatusChanged += (_, _) => StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public IReadOnlyList<IUsageOutput> Outputs => _outputs;

    public async Task StartAsync(CancellationToken ct = default)
    {
        await ResolveExecutablesAsync();

        _runCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _pollLoopTask = Task.Run(() => PollLoopAsync(_runCts.Token), _runCts.Token);

        if (Settings.SharingEnabled && Settings.Flipper.Enabled)
        {
            await StartOutputsAsync(_runCts.Token);
        }
    }

    public async Task ResolveExecutablesAsync()
    {
        var codexPath = !string.IsNullOrWhiteSpace(Settings.CodexExecutablePath)
            ? ExecutableLocator.ResolveCodexExecutable(Settings.CodexExecutablePath)
            : await Task.Run(ExecutableLocator.FindCodexExecutable);

        if (!string.IsNullOrWhiteSpace(Settings.CodexExecutablePath) && string.IsNullOrEmpty(codexPath))
        {
            Settings.CodexExecutablePath = string.Empty;
            _settingsStore.Save(Settings);
            codexPath = await Task.Run(ExecutableLocator.FindCodexExecutable);
        }

        var agyPath = !string.IsNullOrWhiteSpace(Settings.AntigravityExecutablePath)
            ? ExecutableLocator.ResolveAntigravityExecutable(Settings.AntigravityExecutablePath)
            : await Task.Run(ExecutableLocator.FindAntigravityExecutable);

        if (!string.IsNullOrWhiteSpace(Settings.AntigravityExecutablePath) && string.IsNullOrEmpty(agyPath))
        {
            Settings.AntigravityExecutablePath = string.Empty;
            _settingsStore.Save(Settings);
            agyPath = await Task.Run(ExecutableLocator.FindAntigravityExecutable);
        }

        _codexProvider.SetExecutablePath(codexPath);
        _antigravityProvider.SetExecutablePath(agyPath);
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public IReadOnlyList<ProviderDescriptor> GetAvailableProviders()
    {
        var list = new List<ProviderDescriptor>();
        if (_codexProvider.IsConfigured)
        {
            list.Add(ProviderCatalog.Codex);
        }

        if (_antigravityProvider.IsConfigured)
        {
            list.Add(ProviderCatalog.Gemini);
            list.Add(ProviderCatalog.AntigravityThirdParty);
        }

        return list.Count > 0 ? list : ProviderCatalog.All;
    }

    public ProviderState GetProviderState(string? providerId = null)
    {
        lock (_stateLock)
        {
            var id = providerId ?? Settings.ActiveProviderId;
            var descriptor = ProviderCatalog.GetOrDefault(id);
            _snapshots.TryGetValue(descriptor.Id, out var snap);
            _errors.TryGetValue(descriptor.Id, out var err);
            var refreshing = _refreshing.Contains(descriptor.Id);
            return new ProviderState(descriptor, snap, err, refreshing);
        }
    }

    public void SetActiveProvider(string providerId)
    {
        var descriptor = ProviderCatalog.Find(providerId);
        if (descriptor is null)
        {
            return;
        }

        bool changed;
        lock (_stateLock)
        {
            changed = !string.Equals(Settings.ActiveProviderId, descriptor.Id, StringComparison.Ordinal);
            Settings.ActiveProviderId = descriptor.Id;
        }

        if (changed)
        {
            _settingsStore.Save(Settings);
            ActiveProviderChanged?.Invoke(this, descriptor.Id);
            StateChanged?.Invoke(this, EventArgs.Empty);
            _ = PublishActiveToOutputsAsync();
        }
    }

    public void StepProvider(int delta)
    {
        var available = GetAvailableProviders();
        if (available.Count == 0)
        {
            return;
        }

        var currentId = ActiveProviderId;
        var currentIndex = -1;
        for (int i = 0; i < available.Count; i++)
        {
            if (string.Equals(available[i].Id, currentId, StringComparison.Ordinal))
            {
                currentIndex = i;
                break;
            }
        }

        int nextIndex = currentIndex >= 0
            ? ((currentIndex + delta) % available.Count + available.Count) % available.Count
            : 0;

        SetActiveProvider(available[nextIndex].Id);
    }

    public void RequestRefresh()
    {
        if (_pollSignal.CurrentCount == 0)
        {
            try { _pollSignal.Release(); } catch (SemaphoreFullException) { }
        }
    }

    public async Task SetExecutableOverrideAsync(string providerKind, string? path)
    {
        if (string.Equals(providerKind, "codex", StringComparison.OrdinalIgnoreCase))
        {
            var resolved = string.IsNullOrWhiteSpace(path) ? string.Empty : ExecutableLocator.ResolveCodexExecutable(path);
            if (!string.IsNullOrWhiteSpace(path) && string.IsNullOrEmpty(resolved))
            {
                throw new InvalidOperationException("Selected file is not a valid Codex CLI (chatgpt-desktop.exe is not supported).");
            }
            Settings.CodexExecutablePath = resolved;
        }
        else
        {
            var resolved = string.IsNullOrWhiteSpace(path) ? string.Empty : ExecutableLocator.ResolveAntigravityExecutable(path);
            if (!string.IsNullOrWhiteSpace(path) && string.IsNullOrEmpty(resolved))
            {
                throw new InvalidOperationException("Selected agy.exe path does not exist.");
            }
            Settings.AntigravityExecutablePath = resolved;
        }

        _settingsStore.Save(Settings);
        await ResolveExecutablesAsync();
        RequestRefresh();
    }

    public async Task AutoDetectExecutablesAsync(string? onlyKind = null)
    {
        if (onlyKind is null || string.Equals(onlyKind, "codex", StringComparison.OrdinalIgnoreCase))
        {
            Settings.CodexExecutablePath = string.Empty;
        }

        if (onlyKind is null || string.Equals(onlyKind, "antigravity", StringComparison.OrdinalIgnoreCase))
        {
            Settings.AntigravityExecutablePath = string.Empty;
        }

        _settingsStore.Save(Settings);
        await ResolveExecutablesAsync();
        RequestRefresh();
    }

    public async Task SignInCodexAsync(Action<Uri> openBrowser, CancellationToken ct = default)
    {
        if (!_codexProvider.IsConfigured)
        {
            await ResolveExecutablesAsync();
        }

        lock (_stateLock)
        {
            _snapshots.Remove(ProviderCatalog.Codex.Id);
            _errors.Remove(ProviderCatalog.Codex.Id);
        }
        StateChanged?.Invoke(this, EventArgs.Empty);

        await _codexProvider.StartBrowserLoginAsync(openBrowser, ct);
        EmitLog("Codex sign-in completed. Refreshing quotas...");
        RequestRefresh();
    }

    public async Task SetFlipperEnabledAsync(bool enabled)
    {
        Settings.Flipper.Enabled = enabled;
        Settings.SharingEnabled = enabled || Settings.SharingEnabled;
        _settingsStore.Save(Settings);

        var token = _runCts?.Token ?? CancellationToken.None;
        foreach (var output in _outputs)
        {
            if (enabled)
            {
                await output.StartAsync(token);
                await PublishToOutputAsync(output, token);
            }
            else
            {
                await output.StopAsync(CancellationToken.None);
            }
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void UpdateLastBluetoothAddress(string address)
    {
        if (string.IsNullOrWhiteSpace(address) ||
            string.Equals(Settings.Flipper.LastBluetoothAddress, address, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        Settings.Flipper.LastBluetoothAddress = address;
        _settingsStore.Save(Settings);
    }

    public void SetShowRemaining(bool showRemaining)
    {
        Settings.ShowRemainingPercent = showRemaining;
        _settingsStore.Save(Settings);
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private async Task StartOutputsAsync(CancellationToken ct)
    {
        foreach (var output in _outputs)
        {
            try
            {
                await output.StartAsync(ct);
            }
            catch (Exception ex)
            {
                EmitLog($"Could not start {output.DisplayName}: {ex.Message}");
            }
        }
    }

    private async Task PollLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            await RefreshAllInternalAsync(ct);

            var delay = TimeSpan.FromSeconds(Math.Clamp(Settings.PollIntervalSeconds, 15, 3600));
            try
            {
                await _pollSignal.WaitAsync(delay, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task RefreshAllInternalAsync(CancellationToken ct)
    {
        var tasks = new List<Task>();
        if (_codexProvider.IsConfigured)
        {
            tasks.Add(RefreshProviderAsync(_codexProvider, ct));
        }
        else
        {
            RecordError(ProviderCatalog.Codex.Id, "Codex CLI (codex.exe) was not found. Use Auto-Detect or Browse.");
        }

        if (_antigravityProvider.IsConfigured)
        {
            tasks.Add(RefreshProviderAsync(_antigravityProvider, ct));
        }
        else
        {
            RecordError(ProviderCatalog.Gemini.Id, "Antigravity CLI (agy.exe) was not found. Use Auto-Detect or Browse.");
            RecordError(ProviderCatalog.AntigravityThirdParty.Id, "Antigravity CLI (agy.exe) was not found. Use Auto-Detect or Browse.");
        }

        if (tasks.Count > 0)
        {
            await Task.WhenAll(tasks);
        }

        await PublishActiveToOutputsAsync(ct);
    }

    private async Task RefreshProviderAsync(IUsageProvider provider, CancellationToken ct)
    {
        lock (_stateLock)
        {
            foreach (var p in provider.SupportedProviders)
            {
                _refreshing.Add(p.Id);
            }
        }
        StateChanged?.Invoke(this, EventArgs.Empty);

        try
        {
            var results = await provider.FetchAsync(ct);
            lock (_stateLock)
            {
                foreach (var p in provider.SupportedProviders)
                {
                    if (results.TryGetValue(p.Id, out var snap))
                    {
                        _snapshots[p.Id] = snap;
                        _errors.Remove(p.Id);
                    }
                    else
                    {
                        _errors[p.Id] = $"Quota group '{p.DisplayName}' was not returned.";
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            lock (_stateLock)
            {
                foreach (var p in provider.SupportedProviders)
                {
                    _errors[p.Id] = ex.Message;
                }
            }
            EmitLog($"Refresh failed ({provider.SupportedProviders[0].ShortTag}): {ex.Message}");
        }
        finally
        {
            lock (_stateLock)
            {
                foreach (var p in provider.SupportedProviders)
                {
                    _refreshing.Remove(p.Id);
                }
            }
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private void RecordError(string providerId, string message)
    {
        lock (_stateLock)
        {
            if (!_snapshots.ContainsKey(providerId))
            {
                _errors[providerId] = message;
            }
        }
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private async Task PublishActiveToOutputsAsync(CancellationToken ct = default)
    {
        foreach (var output in _outputs)
        {
            await PublishToOutputAsync(output, ct);
        }
    }

    private async Task PublishToOutputAsync(IUsageOutput output, CancellationToken ct)
    {
        if (!output.IsRunning)
        {
            return;
        }

        var state = GetProviderState();
        try
        {
            await output.PublishAsync(state.Snapshot, state.Descriptor.ShortTag, state.ErrorMessage, ct);
        }
        catch (OperationCanceledException)
        {
            // Ignore cancellation on shutdown.
        }
        catch (Exception ex)
        {
            EmitLog($"[{output.DisplayName}] Publish failed: {ex.Message}");
        }
    }

    private void OnOutputRefreshRequested(object? sender, EventArgs e)
    {
        RequestRefresh();
    }

    private void OnOutputStepProviderRequested(object? sender, int delta)
    {
        StepProvider(delta);
    }

    private void EmitLog(string message) => LogEmitted?.Invoke(this, message);

    public async ValueTask DisposeAsync()
    {
        if (_runCts is not null)
        {
            await _runCts.CancelAsync();
        }

        if (_pollLoopTask is not null)
        {
            try { await _pollLoopTask; } catch (OperationCanceledException) { }
        }

        foreach (var output in _outputs)
        {
            await output.DisposeAsync();
        }

        await _codexProvider.DisposeAsync();
        _pollSignal.Dispose();
        _runCts?.Dispose();
    }
}
