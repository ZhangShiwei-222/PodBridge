using Windows.Devices.Enumeration;
using Windows.Media.Audio;

namespace PodBridge.Services;

public sealed record AudioStreamingDevice(string Id, string Name);

/// <summary>Windows Bluetooth A2DP sink. No radio, pairing, or driver changes.</summary>
public sealed class AudioStreamingService : IDisposable
{
    private AudioPlaybackConnection? _connection;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _disposed;
    public string? DeviceId { get; private set; }
    public string Status { get; private set; } = "未启用串流";
    public event Action<string>? StatusChanged;
    private void Report(string status) { Status = status; StatusChanged?.Invoke(status); }
    public async Task<IReadOnlyList<AudioStreamingDevice>> DiscoverAsync(CancellationToken token = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var devices = await DeviceInformation.FindAllAsync(AudioPlaybackConnection.GetDeviceSelector()).AsTask(token);
        return devices.Select(d => new AudioStreamingDevice(d.Id, d.Name)).ToArray();
    }
    public async Task ConnectAsync(string id, CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        await _gate.WaitAsync(token);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            CloseConnection();
            var connection = AudioPlaybackConnection.TryCreateFromId(id)
                ?? throw new InvalidOperationException("所选设备不支持向电脑串流音频。");
            _connection = connection; DeviceId = id;
            connection.StateChanged += OnStateChanged;
            Report("正在启用蓝牙音频接收…");
            await connection.StartAsync().AsTask(token);
            ObjectDisposedException.ThrowIf(_disposed, this);
            Report("正在连接音频来源…");
            var result = await connection.OpenAsync().AsTask(token);
            if (result.Status != AudioPlaybackConnectionOpenResultStatus.Success)
                throw new InvalidOperationException("Windows 未能打开串流：" + result.Status);
            ObjectDisposedException.ThrowIf(_disposed, this);
            Report("串流状态：" + connection.State);
        }
        catch { CloseConnection(); Report("串流连接未完成"); throw; }
        finally { _gate.Release(); }
    }
    private void OnStateChanged(AudioPlaybackConnection sender, object args)
    {
        if (!_disposed && ReferenceEquals(sender, _connection)) Report("串流状态：" + sender.State);
    }
    public async Task DisconnectAsync()
    {
        await _gate.WaitAsync();
        try { CloseConnection(); Report("串流已断开"); }
        finally { _gate.Release(); }
    }
    private void CloseConnection()
    {
        var old = _connection; _connection = null; DeviceId = null;
        if (old is not null) { old.StateChanged -= OnStateChanged; old.Dispose(); }
    }
    public void Dispose() { _disposed = true; _ = DisconnectAsync(); }
}
