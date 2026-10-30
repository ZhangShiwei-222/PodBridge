using PodBridge.Protocol;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Enumeration;
using Windows.Devices.Radios;
using Windows.Storage.Streams;

namespace PodBridge.Services;

/// <summary>Read-only Windows Bluetooth discovery; never connects or modifies pairing.</summary>
public sealed class BluetoothMonitor : IDisposable
{
    private readonly object _gate = new();
    private readonly Dictionary<ulong, AirPodsReading> _pending = new();
    private readonly Timer _publishTimer;
    private BluetoothLEAdvertisementWatcher? _watcher;
    private long _generation;
    private bool _disposed;
    private bool _publishing;
    private bool _publishScheduled;
    private ProximityKeyProfile? _proximityKeys;
    private long _keyGeneration;
    private long _identityMatches, _preciseReadings, _precisionRejected;
    public bool IsRunning { get { lock (_gate) return !_disposed && _watcher?.Status == BluetoothLEAdvertisementWatcherStatus.Started; } }
    public bool HasKeysFor(ulong address) { lock (_gate) return !_disposed && _proximityKeys?.DeviceAddress == address; }

    public ProximityDecodeStatistics GetProximityStatistics()
    {
        lock (_gate) return new ProximityDecodeStatistics(_proximityKeys is not null,
            _identityMatches, _preciseReadings, _precisionRejected);
    }

    public void SetProximityKeys(ProximityKeyProfile? profile)
    {
        var owned = profile?.Clone();
        lock (_gate)
        {
            if (_disposed) { owned?.Dispose(); throw new ObjectDisposedException(nameof(BluetoothMonitor)); }
            _proximityKeys?.Dispose(); _proximityKeys = owned; ++_keyGeneration;
            _pending.Clear(); _identityMatches = _preciseReadings = _precisionRejected = 0;
        }
    }

    public event Action<AirPodsReading>? ReadingReceived;
    public event Action<string>? StatusChanged;

    public BluetoothMonitor()
    {
        _publishTimer = new Timer(PublishPending, null, Timeout.Infinite, Timeout.Infinite);
    }

    public async Task<IReadOnlyList<PairedDevice>> GetPairedDevicesAsync(
        CancellationToken cancellationToken = default)
    {
        lock (_gate) ObjectDisposedException.ThrowIf(_disposed, this);
        var devices = await DeviceInformation.FindAllAsync(
            BluetoothDevice.GetDeviceSelectorFromPairingState(true),
            new[] { "System.Devices.Aep.ContainerId", "System.Devices.ContainerId" },
            DeviceInformationKind.AssociationEndpoint).AsTask(cancellationToken);
        var result = new List<PairedDevice>();
        foreach (var information in devices)
        {
            cancellationToken.ThrowIfCancellationRequested();
            BluetoothDevice? device = null;
            try
            {
                device = await BluetoothDevice.FromIdAsync(information.Id).AsTask(cancellationToken);
                if (device is null || !device.DeviceInformation.Pairing.IsPaired)
                    continue;
                string? containerId = information.Properties.TryGetValue("System.Devices.Aep.ContainerId", out var value)
                    ? value?.ToString() : information.Properties.TryGetValue("System.Devices.ContainerId", out value) ? value?.ToString() : null;
                result.Add(new PairedDevice(information.Id,
                    string.IsNullOrWhiteSpace(device.Name) ? information.Name : device.Name,
                    device.BluetoothAddress, "未知（名称不能证明型号）",
                    device.ConnectionStatus == BluetoothConnectionStatus.Connected,
                    containerId));
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                RaiseStatus($"配对设备读取不完整：{information.Name}，{ex.Message}");
            }
            finally { device?.Dispose(); }
        }
        return result.OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        long generation;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_watcher is not null) return;
            generation = ++_generation;
        }
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var adapter = await BluetoothAdapter.GetDefaultAsync().AsTask(cancellationToken);
            if (adapter is null)
            {
                RaiseCurrentStatus(generation, "没有可用的蓝牙适配器。请检查 Windows 蓝牙设置。");
                return;
            }
            if (!adapter.IsLowEnergySupported)
            {
                RaiseCurrentStatus(generation, "当前蓝牙适配器不支持 BLE 广播扫描。");
                return;
            }
            var radio = await adapter.GetRadioAsync().AsTask(cancellationToken);
            if (radio is not null && radio.State != RadioState.On)
            {
                RaiseCurrentStatus(generation, $"蓝牙无线电未开启（{radio.State}），请在 Windows 设置中开启。");
                return;
            }
            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate)
            {
                if (_disposed || generation != _generation) return;
                var watcher = new BluetoothLEAdvertisementWatcher
                {
                    ScanningMode = BluetoothLEScanningMode.Passive
                };
                watcher.Received += OnReceived;
                watcher.Stopped += OnStopped;
                _watcher = watcher;
                try
                {
                    watcher.Start();
                }
                catch
                {
                    _watcher = null;
                    watcher.Received -= OnReceived;
                    watcher.Stopped -= OnStopped;
                    throw;
                }
            }
            RaiseCurrentStatus(generation, "BLE 监听已启动；等待附近 Apple 耳机广播。广播归属需结合配对设备确认。");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            RaiseCurrentStatus(generation, $"无法启动 BLE 监听：{ex.Message}");
        }
    }

    public void Stop()
    {
        BluetoothLEAdvertisementWatcher? watcher;
        lock (_gate)
        {
            ++_generation;
            watcher = _watcher;
            _watcher = null;
            _pending.Clear();
            _publishScheduled = false;
            if (!_disposed) _publishTimer.Change(Timeout.Infinite, Timeout.Infinite);
            if (watcher is not null)
            {
                watcher.Received -= OnReceived;
                watcher.Stopped -= OnStopped;
            }
        }
        if (watcher is not null)
        {
            try { watcher.Stop(); }
            catch (Exception ex) { RaiseStatus($"BLE 停止请求失败：{ex.Message}"); }
        }
    }

    private void OnReceived(BluetoothLEAdvertisementWatcher sender,
        BluetoothLEAdvertisementReceivedEventArgs args)
    {
        lock (_gate)
            if (_disposed || !ReferenceEquals(sender, _watcher)) return;
        try
        {
            foreach (var manufacturer in args.Advertisement.ManufacturerData)
            {
                // Reject oversized/short buffers before allocating or reading any bytes.
                if (manufacturer.CompanyId != 0x004c || manufacturer.Data.Length != 27) continue;
                var bytes = new byte[27];
                using (var reader = DataReader.FromBuffer(manufacturer.Data))
                    reader.ReadBytes(bytes);
                if (!AirPodsDecoder.TryDecode(bytes, args.BluetoothAddress,
                    args.RawSignalStrengthInDBm, args.Timestamp, out var reading) || reading is null)
                    continue;
                lock (_gate)
                {
                    if (_disposed || !ReferenceEquals(sender, _watcher)) return;
                    if (_proximityKeys is { } keys
                        && EncryptedAirPodsDecoder.AddressMatchesIdentity(args.BluetoothAddress, keys.IdentityKey))
                    {
                        ++_identityMatches;
                        // Identification also enables open-case handling when a component
                        // has not yet supplied battery data. Do not invent a 1% reading.
                        reading = reading with { BoundDeviceAddress = keys.DeviceAddress };
                        if (EncryptedAirPodsDecoder.TryDecodeIdentified(bytes, keys.EncryptionKey, keys.IdentityKey,
                            args.BluetoothAddress, args.RawSignalStrengthInDBm, args.Timestamp, out var exact)
                            && exact is { CoarseBatteryAgreement: true }
                            && (exact.LeftBattery.HasValue || exact.RightBattery.HasValue || exact.CaseBattery.HasValue))
                        {
                            // Layout remains experimental on AirPods 2. IRK resolution identifies
                            // the advertiser; the unauthenticated AES payload is not a signed message.
                            reading = reading with
                            {
                                LeftBattery = exact.LeftBattery, RightBattery = exact.RightBattery, CaseBattery = exact.CaseBattery,
                                LeftCharging = exact.LeftCharging, RightCharging = exact.RightCharging, CaseCharging = exact.CaseCharging,
                                BatteryResolutionPercent = 1, BatterySource = "BLE加密字段 · IRK与明文一致 · 实验性1%",
                                BoundDeviceAddress = keys.DeviceAddress
                            };
                            ++_preciseReadings;
                        }
                        else ++_precisionRejected;
                    }
                    if (!_pending.ContainsKey(reading.AdvertisementAddress) && _pending.Count >= 32)
                        _pending.Remove(_pending.MinBy(item => item.Value.ReceivedAt).Key);
                    _pending[reading.AdvertisementAddress] = reading;
                    SchedulePublishLocked();
                }
            }
        }
        // Malformed radio traffic or a stopped WinRT reader must not kill the listener.
        catch (Exception) { }
    }

    private void OnStopped(BluetoothLEAdvertisementWatcher sender,
        BluetoothLEAdvertisementWatcherStoppedEventArgs args)
    {
        long generation;
        lock (_gate)
        {
            if (_disposed || !ReferenceEquals(sender, _watcher)) return;
            _watcher = null;
            generation = ++_generation;
            _pending.Clear();
            _publishScheduled = false;
            _publishTimer.Change(Timeout.Infinite, Timeout.Infinite);
            sender.Received -= OnReceived;
            sender.Stopped -= OnStopped;
        }
        RaiseCurrentStatus(generation, $"BLE 监听已停止（{args.Error}）。可检查蓝牙状态后重新扫描。");
    }

    private void PublishPending(object? state)
    {
        AirPodsReading[] batch;
        long generation;
        long keyGeneration;
        lock (_gate)
        {
            _publishScheduled = false;
            if (_disposed || _watcher is null || _publishing) return;
            _publishing = true;
            generation = _generation;
            keyGeneration = _keyGeneration;
            batch = _pending.Values.ToArray();
            _pending.Clear();
        }
        try
        {
            foreach (var reading in batch)
            {
                lock (_gate)
                    if (_disposed || generation != _generation || keyGeneration != _keyGeneration) return;
                var handler = ReadingReceived;
                if (handler is not null)
                    foreach (Action<AirPodsReading> subscriber in handler.GetInvocationList())
                        try { subscriber(reading); } catch (Exception) { }
            }
        }
        finally { lock (_gate) { _publishing = false; if (_pending.Count > 0) SchedulePublishLocked(); } }
    }
    private void SchedulePublishLocked()
    {
        if (_disposed || _watcher is null || _publishScheduled) return;
        _publishScheduled = true;
        _publishTimer.Change(100, Timeout.Infinite);
    }

    private void RaiseCurrentStatus(long generation, string message)
    {
        lock (_gate)
            if (_disposed || generation != _generation) return;
        RaiseStatus(message);
    }

    private void RaiseStatus(string message)
    {
        lock (_gate) if (_disposed) return;
        var handler = StatusChanged;
        if (handler is not null)
            foreach (Action<string> subscriber in handler.GetInvocationList())
                try { subscriber(message); } catch (Exception) { }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _proximityKeys?.Dispose(); _proximityKeys = null;
        }
        Stop();
        _publishTimer.Dispose();
        ReadingReceived = null;
        StatusChanged = null;
    }
}

public sealed record ProximityDecodeStatistics(bool KeysLoaded, long IdentityMatchedAdvertisements,
    long PreciseReadings, long RejectedPrecisionAdvertisements);
