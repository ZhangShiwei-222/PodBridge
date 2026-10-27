using System.IO;
using System.Text.Json;
using PodBridge.Services;

namespace PodBridge;

public static class DiagnosticsRunner
{
    public static async Task RunAsync(string output, int seconds = 7, string? keysPath = null)
    {
        using var monitor = new BluetoothMonitor();
        using var integration = new WindowsIntegration();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var readings = new Dictionary<ulong, AirPodsReading>();
        var statuses = new List<string>();
        var gate = new object();
        monitor.ReadingReceived += reading => { lock (gate) readings[reading.AdvertisementAddress] = reading; };
        monitor.StatusChanged += status => { lock (gate) statuses.Add(status); };
        IReadOnlyList<PairedDevice> devices = Array.Empty<PairedDevice>();
        IReadOnlyList<AudioOutput> audio = Array.Empty<AudioOutput>();
        IReadOnlyList<AapInterfaceInfo> aap = Array.Empty<AapInterfaceInfo>();
        var errors = new List<string>();
        IReadOnlyList<AudioStreamingDevice> streamingDevices = Array.Empty<AudioStreamingDevice>();
        IReadOnlyList<InstalledSpeechVoice> voices = Array.Empty<InstalledSpeechVoice>();
        var volumes = new List<EndpointVolumeSnapshot>();
        var audioEndpoints = new List<BluetoothAudioEndpoint>();
        try { devices = await monitor.GetPairedDevicesAsync(cancellation.Token); } catch (Exception ex) { errors.Add("配对枚举：" + ex.Message); }
        if (keysPath is not null)
        {
            try
            {
                using var profile = await ProximityKeyStore.ReadJsonFileAsync(keysPath, cancellationToken: cancellation.Token);
                if (devices.Any(device => device.BluetoothAddress == profile.DeviceAddress)) monitor.SetProximityKeys(profile);
                else errors.Add("密钥目标不在当前已配对设备列表中；未使用该文件的任何密钥。");
            }
            // JSON, keys and decrypted payloads must never appear in diagnostic errors.
            catch (Exception) { errors.Add("密钥文件未加载：读取、格式或目标校验失败。"); }
        }
        else
        {
            var vault = new ProximityKeyStore();
            foreach (var device in devices)
            {
                if (!vault.TryLoad(device.BluetoothAddress, out var profile, out _) || profile is null) continue;
                using (profile) monitor.SetProximityKeys(profile);
                break;
            }
        }
        try { audio = await integration.GetAudioOutputsAsync().WaitAsync(cancellation.Token); } catch (Exception ex) { errors.Add("音频枚举：" + ex.Message); }
        foreach (var endpoint in audio)
            try { volumes.Add(await AudioEndpointControl.ReadAsync(endpoint.Id).WaitAsync(cancellation.Token)); }
            catch (Exception ex) { errors.Add("输出音量读取：" + ex.GetType().Name); }
        try { voices = integration.GetInstalledVoices(); } catch (Exception ex) { errors.Add("已安装语音：" + ex.GetType().Name); }
        using (var streaming = new AudioStreamingService())
            try { streamingDevices = await streaming.DiscoverAsync(cancellation.Token); }
            catch (Exception ex) { errors.Add("串流来源枚举：" + ex.GetType().Name); }
        var notificationAccess = integration.GetNotificationAccessInfo();
        object? mediaState = null;
        string? defaultOutputContainer = null;
        try { var media = await integration.GetMediaStateAsync(); mediaState = new { media.SessionId, media.IsPlaying }; defaultOutputContainer = await integration.GetDefaultOutputContainerIdAsync(); }
        catch (Exception ex) { errors.Add("媒体状态读取：" + ex.GetType().Name); }
        object notificationRead;
        try
        {
            var apps = await integration.GetNotificationAppsAsync().WaitAsync(cancellation.Token);
            notificationRead = new { succeeded = true, knownAppCount = apps.Count, contentsExported = false };
        }
        catch (Exception ex) { notificationRead = new { succeeded = false, errorKind = ex.GetType().Name, hresult = $"0x{ex.HResult:X8}", contentsExported = false }; }
        try { aap = await AapMonitor.GetInterfacesAsync(cancellation.Token); } catch (Exception ex) { errors.Add("AAP 接口枚举：" + ex.Message); }
        foreach (var device in devices)
            if (!string.IsNullOrWhiteSpace(device.ContainerId))
                try { audioEndpoints.AddRange(await BluetoothAudioReconnect.EnumerateAsync(device.ContainerId).WaitAsync(cancellation.Token)); }
                catch (Exception ex) { errors.Add("音频连接端点：" + ex.GetType().Name); }
        try { await monitor.StartAsync(cancellation.Token); await Task.Delay(TimeSpan.FromSeconds(seconds), cancellation.Token); }
        catch (Exception ex) { errors.Add("扫描：" + ex.Message); }
        monitor.Stop();
        object snapshot;
        lock (gate)
        {
            snapshot = new { version = "0.4.1", observedAt = DateTimeOffset.Now, readOnly = true, seconds,
                pairedDevices = devices, audioOutputs = audio, bluetoothAudioEndpoints = audioEndpoints, aapInterfaces = aap, statuses = statuses.ToArray(),
                audioVolumes = volumes, installedVoices = voices, streamingDevices, notificationAccess, notificationRead,
                mediaState, defaultOutputContainer,
                encryptedBle = new { keysRequested = keysPath is not null, keySource = keysPath is not null ? "explicit-file" : "current-user-vault", statistics = monitor.GetProximityStatistics(),
                    limits = "实验性加密字段解码；IRK识别广播且要求明文电量一致，不构成AES消息认证。型号兼容性需实机确认。" },
                readings = readings.Values.ToArray(), errors,
                limits = "只读短时观察；未执行播放、切换输出、朗读、驱动、权限或开机启动操作。没有广播不证明设备不受支持。" };
        }
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
        await File.WriteAllTextAsync(output, JsonSerializer.Serialize(snapshot, new JsonSerializerOptions { WriteIndented = true }));
    }
}
