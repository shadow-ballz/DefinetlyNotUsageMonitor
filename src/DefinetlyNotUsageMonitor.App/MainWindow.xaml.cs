using System.Diagnostics;
using DefinetlyNotUsageMonitor.Core.Models;
using DefinetlyNotUsageMonitor.Core.Services;
using DefinetlyNotUsageMonitor.Outputs.Flipper;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace DefinetlyNotUsageMonitor.App;

public sealed partial class MainWindow : Window
{
    private readonly UsageCoordinator _coordinator;
    private readonly FlipperBleOutput _flipperOutput;
    private readonly DispatcherQueueTimer _tickTimer;
    private bool _suppressToggleEvent;
    private bool _closing;

    public MainWindow(UsageCoordinator coordinator, FlipperBleOutput flipperOutput)
    {
        _coordinator = coordinator;
        _flipperOutput = flipperOutput;

        InitializeComponent();

        TryApplyMicaBackdrop();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBarDragRegion);
        AppWindow.Resize(new SizeInt32(840, 650));

        _suppressToggleEvent = true;
        FlipperToggle.IsOn = _coordinator.Settings.Flipper.Enabled;
        _suppressToggleEvent = false;

        _coordinator.StateChanged += OnCoordinatorStateChanged;
        _coordinator.ActiveProviderChanged += OnCoordinatorStateChanged;
        _coordinator.LogEmitted += OnCoordinatorLogEmitted;

        _tickTimer = DispatcherQueue.CreateTimer();
        _tickTimer.Interval = TimeSpan.FromSeconds(1);
        _tickTimer.Tick += (_, _) => RenderCurrentState();
        _tickTimer.Start();

        Closed += OnWindowClosed;

        RenderCurrentState();
        _ = StartCoordinatorAsync();
    }

    private void TryApplyMicaBackdrop()
    {
        try
        {
            if (MicaController.IsSupported())
            {
                SystemBackdrop = new MicaBackdrop();
            }
        }
        catch
        {
            // Safe fallback to default window background if Mica is unavailable.
        }
    }

    private async Task StartCoordinatorAsync()
    {
        try
        {
            await _coordinator.StartAsync();
        }
        catch (Exception ex)
        {
            EnqueueUi(() => LogStatusText.Text = ex.Message);
        }
    }

    private void OnCoordinatorStateChanged(object? sender, EventArgs e)
        => EnqueueUi(RenderCurrentState);

    private void OnCoordinatorStateChanged(object? sender, string _)
        => EnqueueUi(RenderCurrentState);

    private void OnCoordinatorLogEmitted(object? sender, string message)
        => EnqueueUi(() => LogStatusText.Text = message);

    private void EnqueueUi(Action action)
    {
        if (_closing)
        {
            return;
        }

        if (DispatcherQueue.HasThreadAccess)
        {
            action();
        }
        else
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!_closing)
                {
                    action();
                }
            });
        }
    }

    private void RenderCurrentState()
    {
        var activeId = _coordinator.ActiveProviderId;
        var state = _coordinator.GetProviderState(activeId);
        var showRemaining = _coordinator.Settings.ShowRemainingPercent;
        var now = DateTimeOffset.UtcNow;

        ModeToggleButton.Content = showRemaining ? "Showing: Remaining" : "Showing: Used";

        UpdateTabButtonStyle(CodexTabButton, activeId == ProviderCatalog.Codex.Id);
        UpdateTabButtonStyle(GeminiTabButton, activeId == ProviderCatalog.Gemini.Id);
        UpdateTabButtonStyle(AgyThirdPartyTabButton, activeId == ProviderCatalog.AntigravityThirdParty.Id);

        if (state.IsRefreshing)
        {
            ProviderStatusPill.Text = "Syncing…";
        }
        else if (state.Snapshot is not null)
        {
            ProviderStatusPill.Text = "Live";
        }
        else if (!string.IsNullOrWhiteSpace(state.ErrorMessage))
        {
            ProviderStatusPill.Text = "Attention";
        }
        else
        {
            ProviderStatusPill.Text = "Waiting";
        }

        if (state.Snapshot is not null)
        {
            var age = Math.Max(0, (int)(now - state.Snapshot.FetchedAtUtc).TotalSeconds);
            LastUpdatedText.Text = age < 60 ? $"Updated {age} s ago" : $"Updated {age / 60} min ago";
            SubtitleText.Text = $"{state.Descriptor.DisplayName} · {state.Snapshot.BucketLabel}";
        }
        else
        {
            LastUpdatedText.Text = string.Empty;
            SubtitleText.Text = !string.IsNullOrWhiteSpace(state.ErrorMessage)
                ? state.ErrorMessage
                : $"{state.Descriptor.DisplayName} · Fetching usage limits…";
        }

        RenderWindowCard(
            state.Snapshot?.PrimaryWindow,
            state.Snapshot is not null,
            showRemaining,
            now,
            PrimarySpanText,
            PrimaryPercentText,
            PrimaryModeCaption,
            PrimaryResetText,
            PrimaryResetExactText);

        RenderWindowCard(
            state.Snapshot?.SecondaryWindow,
            state.Snapshot is not null,
            showRemaining,
            now,
            SecondarySpanText,
            SecondaryPercentText,
            SecondaryModeCaption,
            SecondaryResetText,
            SecondaryResetExactText);

        FlipperStatusText.Text = _flipperOutput.ConnectionStatus;
        CodexPathText.Text = string.IsNullOrWhiteSpace(_coordinator.EffectiveCodexPath)
            ? "Not detected"
            : _coordinator.EffectiveCodexPath;
        AgyPathText.Text = string.IsNullOrWhiteSpace(_coordinator.EffectiveAntigravityPath)
            ? "Not detected"
            : _coordinator.EffectiveAntigravityPath;
    }

    private static void RenderWindowCard(
        QuotaWindow? window,
        bool hasSnapshot,
        bool showRemaining,
        DateTimeOffset now,
        TextBlock spanText,
        TextBlock percentText,
        TextBlock modeCaption,
        TextBlock resetText,
        TextBlock resetExactText)
    {
        modeCaption.Text = showRemaining ? "remaining" : "used";

        if (window is null)
        {
            spanText.Text = "—";
            percentText.Text = "—";
            resetText.Text = hasSnapshot ? "No data for this window" : "Fetching usage limits…";
            resetExactText.Text = string.Empty;
            return;
        }

        spanText.Text = window.FormatSpan();
        int value = showRemaining ? window.RemainingPercent : window.UsedPercent;
        percentText.Text = $"{value}%";
        resetText.Text = window.FormatCountdown(now);
        resetExactText.Text = window.ResetsAtUtc?.ToLocalTime().ToString("dd.MM · HH:mm") ?? string.Empty;
    }

    private void UpdateTabButtonStyle(Button button, bool isActive)
    {
        if (isActive && Application.Current.Resources.TryGetValue("AccentButtonStyle", out var accentStyle) && accentStyle is Style style)
        {
            button.Style = style;
        }
        else
        {
            button.Style = null;
        }
    }

    private void OnProviderButtonClicked(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string providerId)
        {
            _coordinator.SetActiveProvider(providerId);
        }
    }

    private void OnToggleModeClicked(object sender, RoutedEventArgs e)
    {
        _coordinator.SetShowRemaining(!_coordinator.Settings.ShowRemainingPercent);
    }

    private void OnRefreshClicked(object sender, RoutedEventArgs e)
    {
        _coordinator.RequestRefresh();
    }

    private async void OnFlipperToggled(object sender, RoutedEventArgs e)
    {
        if (_suppressToggleEvent)
        {
            return;
        }

        await _coordinator.SetFlipperEnabledAsync(FlipperToggle.IsOn);
    }

    private async void OnBrowseCodexClicked(object sender, RoutedEventArgs e)
        => await BrowseExecutableAsync("codex");

    private async void OnBrowseAgyClicked(object sender, RoutedEventArgs e)
        => await BrowseExecutableAsync("antigravity");

    private async Task BrowseExecutableAsync(string kind)
    {
        var picker = new FileOpenPicker();
        picker.FileTypeFilter.Add(".exe");
        var hwnd = WindowNative.GetWindowHandle(this);
        InitializeWithWindow.Initialize(picker, hwnd);

        var file = await picker.PickSingleFileAsync();
        if (file is null)
        {
            return;
        }

        try
        {
            await _coordinator.SetExecutableOverrideAsync(kind, file.Path);
            LogStatusText.Text = $"Saved {kind} executable path.";
        }
        catch (Exception ex)
        {
            LogStatusText.Text = ex.Message;
        }
    }

    private async void OnAutoDetectClicked(object sender, RoutedEventArgs e)
    {
        await _coordinator.AutoDetectExecutablesAsync();
        LogStatusText.Text = "Auto-detected CLI paths.";
    }

    private async void OnSignInCodexClicked(object sender, RoutedEventArgs e)
    {
        CodexSignInButton.IsEnabled = false;
        LogStatusText.Text = "Complete the OpenAI sign-in in your browser…";
        try
        {
            await _coordinator.SignInCodexAsync(uri =>
            {
                Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
            });
        }
        catch (Exception ex)
        {
            LogStatusText.Text = ex.Message;
        }
        finally
        {
            CodexSignInButton.IsEnabled = true;
        }
    }

    private void OnWindowClosed(object sender, WindowEventArgs args)
    {
        _closing = true;
        _tickTimer.Stop();
        _coordinator.StateChanged -= OnCoordinatorStateChanged;
        _coordinator.ActiveProviderChanged -= OnCoordinatorStateChanged;
        _coordinator.LogEmitted -= OnCoordinatorLogEmitted;

        _ = Task.Run(async () => await _coordinator.DisposeAsync());
    }
}
