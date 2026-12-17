using System.Runtime.InteropServices;
using DefinetlyNotUsageMonitor.Core.Services;
using DefinetlyNotUsageMonitor.Core.Settings;
using DefinetlyNotUsageMonitor.Outputs.Flipper;
using Microsoft.UI.Xaml;

namespace DefinetlyNotUsageMonitor.App;

public partial class App : Application
{
    private const string SingleInstanceMutexName = @"Local\DefinetlyNotUsageMonitor.SingleInstance";
    private Mutex? _instanceMutex;
    private MainWindow? _window;

    public App()
    {
        InitializeComponent();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        _instanceMutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out bool createdNew);
        if (!createdNew)
        {
            _instanceMutex.Dispose();
            _instanceMutex = null;
            Exit();
            return;
        }

        var settingsStore = new SettingsStore();
        var coordinator = new UsageCoordinator(settingsStore);

        var flipperOutput = new FlipperBleOutput(coordinator.Settings.Flipper.LastBluetoothAddress);
        flipperOutput.LastBluetoothAddressChanged += coordinator.UpdateLastBluetoothAddress;
        coordinator.RegisterOutput(flipperOutput);

        _window = new MainWindow(coordinator, flipperOutput);
        _window.Closed += (_, _) =>
        {
            _instanceMutex?.ReleaseMutex();
            _instanceMutex?.Dispose();
            _instanceMutex = null;
        };
        _window.Activate();
    }
}
