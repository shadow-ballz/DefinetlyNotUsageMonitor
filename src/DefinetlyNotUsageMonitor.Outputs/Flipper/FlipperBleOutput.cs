using System.Globalization;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Text.RegularExpressions;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using DefinetlyNotUsageMonitor.Core.Models;
using DefinetlyNotUsageMonitor.Core.Outputs;

namespace DefinetlyNotUsageMonitor.Outputs.Flipper;

/// <summary>
/// Native WinRT Bluetooth LE output pushing DNU 1 quota frames to the Flipper Zero Serial Profile.
/// </summary>
public sealed partial class FlipperBleOutput : IUsageOutput
{
    private static readonly Guid FlipperTxCharacteristicUuid = Guid.Parse("19ed82ae-ed21-4c9d-4145-228e61fe0000");
    private static readonly Guid FlipperRxCharacteristicUuid = Guid.Parse("19ed82ae-ed21-4c9d-4145-228e62fe0000");

    [GeneratedRegex(@"^0000308[0-9a-f]-0000-1000-8000-00805f9b34fb$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FlipperAdvertisingUuidPattern();

    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly object _payloadLock = new();

    private CancellationTokenSource? _runCts;
    private Task? _workerTask;

    private BluetoothLEDevice? _device;
    private GattCharacteristic? _txChar;
    private GattCharacteristic? _rxChar;
    private TaskCompletionSource<bool>? _helloTcs;
    private TaskCompletionSource<bool>? _disconnectTcs;

    private readonly List<byte> _rxBuffer = [];
    private UsageSnapshot? _latestSnapshot;
    private string _latestTag = "CODEX";
    private string? _latestError;

    private string _lastAddress;

    public FlipperBleOutput(string? lastBluetoothAddress = null)
    {
        _lastAddress = lastBluetoothAddress ?? string.Empty;
    }

    public string Id => "flipper-ble";
    public string DisplayName => "Flipper Zero (BLE)";
    public bool IsRunning { get; private set; }
    public string ConnectionStatus { get; private set; } = "Off";

    public event EventHandler<string>? StatusChanged;
    public event EventHandler<string>? LogMessage;
    public event EventHandler? RefreshRequested;
    public event EventHandler<int>? StepProviderRequested;
    public event Action<string>? LastBluetoothAddressChanged;

    public async Task StartAsync(CancellationToken ct)
    {
        await _lifecycleLock.WaitAsync(ct);
        try
        {
            if (IsRunning)
            {
                return;
            }

            _runCts = new CancellationTokenSource();
            IsRunning = true;
            SetStatus("Searching for Flipper...");
            _workerTask = Task.Run(() => RunLoopAsync(_runCts.Token));
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task StopAsync(CancellationToken ct)
    {
        await _lifecycleLock.WaitAsync(CancellationToken.None);
        try
        {
            if (!IsRunning)
            {
                return;
            }

            IsRunning = false;
            if (_runCts is not null)
            {
                await _runCts.CancelAsync();
            }

            if (_workerTask is not null)
            {
                try { await _workerTask; } catch (OperationCanceledException) { }
                _workerTask = null;
            }

            await CleanupConnectionAsync();
            _runCts?.Dispose();
            _runCts = null;
            SetStatus("Off");
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task PublishAsync(UsageSnapshot? snapshot, string providerTag, string? errorMessage, CancellationToken ct)
    {
        lock (_payloadLock)
        {
            _latestSnapshot = snapshot;
            _latestTag = string.IsNullOrWhiteSpace(providerTag) ? "USAGE" : providerTag;
            _latestError = errorMessage;
        }

        if (!IsRunning || _rxChar is null || _helloTcs?.Task.IsCompletedSuccessfully != true)
        {
            return;
        }

        await SendLatestFrameAsync(ct);
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        EmitLog("Open DNU Monitor on Flipper Zero. Scanning Bluetooth LE...");

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var foundAddress = await ScanForFlipperAsync(TimeSpan.FromSeconds(6), ct);
                ulong? targetAddress = foundAddress;

                if (targetAddress is null && TryParseBluetoothAddress(_lastAddress, out var remembered))
                {
                    targetAddress = remembered;
                }

                if (targetAddress is null)
                {
                    continue;
                }

                if (foundAddress.HasValue)
                {
                    var formatted = FormatBluetoothAddress(foundAddress.Value);
                    if (!string.Equals(_lastAddress, formatted, StringComparison.OrdinalIgnoreCase))
                    {
                        _lastAddress = formatted;
                        LastBluetoothAddressChanged?.Invoke(formatted);
                    }
                }

                await ConnectAndServeAsync(targetAddress.Value, ct);
                if (!ct.IsCancellationRequested)
                {
                    EmitLog("Flipper disconnected. Reconnecting...");
                    SetStatus("Reconnecting...");
                    await Task.Delay(TimeSpan.FromSeconds(1), ct);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                EmitLog($"BLE connection interrupted ({ex.Message}). Retrying in 5 s.");
                SetStatus("Retrying...");
                await CleanupConnectionAsync();
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }

    private async Task<ulong?> ScanForFlipperAsync(TimeSpan timeout, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<ulong?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var watcher = new BluetoothLEAdvertisementWatcher
        {
            ScanningMode = BluetoothLEScanningMode.Active,
        };

        void OnReceived(BluetoothLEAdvertisementWatcher _, BluetoothLEAdvertisementReceivedEventArgs args)
        {
            foreach (var uuid in args.Advertisement.ServiceUuids)
            {
                if (FlipperAdvertisingUuidPattern().IsMatch(uuid.ToString("D")))
                {
                    tcs.TrySetResult(args.BluetoothAddress);
                    break;
                }
            }
        }

        watcher.Received += OnReceived;
        using var reg = ct.Register(() => tcs.TrySetCanceled(ct));
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        using var timeoutReg = timeoutCts.Token.Register(() =>
        {
            if (!ct.IsCancellationRequested)
            {
                tcs.TrySetResult(null);
            }
        });

        try
        {
            watcher.Start();
            return await tcs.Task;
        }
        finally
        {
            watcher.Received -= OnReceived;
            try { watcher.Stop(); } catch { }
        }
    }

    private async Task ConnectAndServeAsync(ulong bluetoothAddress, CancellationToken ct)
    {
        SetStatus("Connecting...");
        EmitLog($"Connecting to Flipper ({FormatBluetoothAddress(bluetoothAddress)})...");

        _helloTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _disconnectTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var device = await BluetoothLEDevice.FromBluetoothAddressAsync(bluetoothAddress).AsTask(ct);
        if (device is null)
        {
            throw new InvalidOperationException("Flipper device could not be opened.");
        }

        _device = device;
        device.ConnectionStatusChanged += OnDeviceConnectionStatusChanged;

        // Flipper swaps GATT profiles between apps; Uncached bypasses Windows' stale service cache.
        var servicesResult = await device.GetGattServicesAsync(BluetoothCacheMode.Uncached).AsTask(ct);
        if (servicesResult.Status != GattCommunicationStatus.Success)
        {
            throw new InvalidOperationException($"GATT service discovery failed ({servicesResult.Status}).");
        }

        GattCharacteristic? tx = null;
        GattCharacteristic? rx = null;

        foreach (var service in servicesResult.Services)
        {
            var charsResult = await service.GetCharacteristicsAsync(BluetoothCacheMode.Uncached).AsTask(ct);
            if (charsResult.Status != GattCommunicationStatus.Success)
            {
                continue;
            }

            foreach (var ch in charsResult.Characteristics)
            {
                if (ch.Uuid == FlipperTxCharacteristicUuid)
                {
                    tx = ch;
                }
                else if (ch.Uuid == FlipperRxCharacteristicUuid)
                {
                    rx = ch;
                }
            }
        }

        if (tx is null || rx is null)
        {
            throw new InvalidOperationException("Flipper Serial GATT characteristics were not found. Open DNU Monitor on Flipper.");
        }

        _txChar = tx;
        _rxChar = rx;
        lock (_rxBuffer)
        {
            _rxBuffer.Clear();
        }

        tx.ValueChanged += OnTxValueChanged;
        var cccdStatus = await tx.WriteClientCharacteristicConfigurationDescriptorAsync(
            GattClientCharacteristicConfigurationDescriptorValue.Notify).AsTask(ct);

        if (cccdStatus != GattCommunicationStatus.Success)
        {
            throw new InvalidOperationException($"Failed to subscribe to Flipper notifications ({cccdStatus}).");
        }

        // Wait up to 1.5 s for DNU 1 hello; if not received yet, probe with PING\n.
        var completed = await Task.WhenAny(_helloTcs.Task, _disconnectTcs.Task, Task.Delay(TimeSpan.FromSeconds(1.5), ct));
        ct.ThrowIfCancellationRequested();

        if (!_helloTcs.Task.IsCompletedSuccessfully && !_disconnectTcs.Task.IsCompleted)
        {
            await WriteFrameAsync(DnuProtocol.PingFrame, ct);
            await Task.WhenAny(_helloTcs.Task, _disconnectTcs.Task, Task.Delay(TimeSpan.FromSeconds(6.5), ct));
            ct.ThrowIfCancellationRequested();
        }

        if (_disconnectTcs.Task.IsCompleted)
        {
            await CleanupConnectionAsync();
            return;
        }

        if (!_helloTcs.Task.IsCompletedSuccessfully)
        {
            throw new TimeoutException("Flipper DNU 1 handshake timed out.");
        }

        SetStatus("Connected (DNU 1)");
        EmitLog("Flipper connected (DNU 1). Syncing quota data.");

        await SendLatestFrameAsync(ct);

        using var reg = ct.Register(() => _disconnectTcs?.TrySetResult(true));
        await _disconnectTcs.Task;
        await CleanupConnectionAsync();
    }

    private void OnDeviceConnectionStatusChanged(BluetoothLEDevice sender, object args)
    {
        if (sender.ConnectionStatus == BluetoothConnectionStatus.Disconnected)
        {
            _disconnectTcs?.TrySetResult(true);
        }
    }

    private void OnTxValueChanged(GattCharacteristic sender, GattValueChangedEventArgs args)
    {
        var bytes = args.CharacteristicValue.ToArray();
        List<string>? lines = null;

        lock (_rxBuffer)
        {
            _rxBuffer.AddRange(bytes);
            if (_rxBuffer.Count > 1024)
            {
                _rxBuffer.Clear();
                return;
            }

            while (true)
            {
                int newlineIdx = _rxBuffer.IndexOf((byte)'\n');
                if (newlineIdx < 0)
                {
                    break;
                }

                var rawLine = _rxBuffer.GetRange(0, newlineIdx).ToArray();
                _rxBuffer.RemoveRange(0, newlineIdx + 1);
                var line = Encoding.ASCII.GetString(rawLine).TrimEnd('\r');
                lines ??= [];
                lines.Add(line);
            }
        }

        if (lines is null)
        {
            return;
        }

        foreach (var line in lines)
        {
            if (!DnuProtocol.TryParseInboundLine(line, out var command))
            {
                continue;
            }

            switch (command)
            {
                case DnuInboundCommand.Hello:
                    bool firstHello = _helloTcs?.TrySetResult(true) ?? false;
                    if (!firstHello)
                    {
                        _ = SendLatestFrameAsync(_runCts?.Token ?? CancellationToken.None);
                    }
                    break;
                case DnuInboundCommand.Refresh:
                    RefreshRequested?.Invoke(this, EventArgs.Empty);
                    break;
                case DnuInboundCommand.NextProvider:
                    StepProviderRequested?.Invoke(this, 1);
                    break;
                case DnuInboundCommand.PrevProvider:
                    StepProviderRequested?.Invoke(this, -1);
                    break;
            }
        }
    }

    private async Task SendLatestFrameAsync(CancellationToken ct)
    {
        UsageSnapshot? snapshot;
        string tag;
        string? error;

        lock (_payloadLock)
        {
            snapshot = _latestSnapshot;
            tag = _latestTag;
            error = _latestError;
        }

        byte[]? payload = null;
        if (snapshot is not null)
        {
            payload = DnuProtocol.EncodeDataFrame(snapshot, DateTimeOffset.UtcNow);
        }
        else if (!string.IsNullOrWhiteSpace(error))
        {
            payload = DnuProtocol.EncodeErrorFrame(tag);
        }

        if (payload is null)
        {
            return;
        }

        try
        {
            await WriteFrameAsync(payload, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            EmitLog($"BLE write failed ({ex.Message}).");
            _disconnectTcs?.TrySetResult(true);
        }
    }

    private async Task WriteFrameAsync(byte[] payload, CancellationToken ct)
    {
        var rx = _rxChar;
        if (rx is null)
        {
            return;
        }

        await _writeLock.WaitAsync(ct);
        try
        {
            foreach (var chunk in DnuProtocol.ChunkForBle(payload, 20))
            {
                using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                writeCts.CancelAfter(TimeSpan.FromSeconds(6));

                var status = await rx.WriteValueAsync(
                    chunk.AsBuffer(),
                    GattWriteOption.WriteWithResponse).AsTask(writeCts.Token);

                if (status != GattCommunicationStatus.Success)
                {
                    throw new IOException($"GATT write returned {status}.");
                }
            }
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task CleanupConnectionAsync()
    {
        if (_txChar is not null)
        {
            _txChar.ValueChanged -= OnTxValueChanged;
            try
            {
                await _txChar.WriteClientCharacteristicConfigurationDescriptorAsync(
                    GattClientCharacteristicConfigurationDescriptorValue.None);
            }
            catch
            {
                // Device may already be disconnected.
            }
            _txChar = null;
        }

        _rxChar = null;

        if (_device is not null)
        {
            _device.ConnectionStatusChanged -= OnDeviceConnectionStatusChanged;
            _device.Dispose();
            _device = null;
        }
    }

    private static bool TryParseBluetoothAddress(string? text, out ulong address)
    {
        address = 0;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var hex = text.Replace(":", string.Empty, StringComparison.Ordinal)
                      .Replace("-", string.Empty, StringComparison.Ordinal)
                      .Trim();

        return ulong.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out address);
    }

    private static string FormatBluetoothAddress(ulong address)
    {
        var hex = address.ToString("X12", CultureInfo.InvariantCulture);
        return $"{hex[0..2]}:{hex[2..4]}:{hex[4..6]}:{hex[6..8]}:{hex[8..10]}:{hex[10..12]}";
    }

    private void SetStatus(string status)
    {
        ConnectionStatus = status;
        StatusChanged?.Invoke(this, status);
    }

    private void EmitLog(string message) => LogMessage?.Invoke(this, message);

    public async ValueTask DisposeAsync()
    {
        await StopAsync(CancellationToken.None);
        _lifecycleLock.Dispose();
        _writeLock.Dispose();
    }
}
