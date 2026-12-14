using Windows.Devices.Enumeration;
using Windows.Media.Devices;

namespace PodBridge.Services;

/// Windows notifications only shorten a wait. The selected Bluetooth container is always checked again.
public sealed class RenderWake : IDisposable
{
    private readonly SemaphoreSlim _signal = new(0, 1);
    private DeviceWatcher? _watcher;
    private readonly Action? _changed;
    public RenderWake(Action? changed = null)
    {
        try
        {
            _changed=changed;
            _watcher = DeviceInformation.CreateWatcher(MediaDevice.GetAudioRenderSelector());
            _watcher.Added += Added;
            _watcher.Updated += Updated;
            _watcher.Removed += Updated;
            _watcher.Start();
        }
        catch { Stop(); } // Timed checks still work when enumeration is unavailable.
    }
    public bool Watching => _watcher?.Status is DeviceWatcherStatus.Started or DeviceWatcherStatus.EnumerationCompleted;
    private void Added(DeviceWatcher sender, DeviceInformation item)
    { if (sender.Status == DeviceWatcherStatus.EnumerationCompleted) Pulse(); }
    private void Updated(DeviceWatcher sender, DeviceInformationUpdate item) => Pulse();
    public void Pulse()
    {
        if (_changed!=null) { _changed(); return; }
        try { _signal.Release(); } catch (SemaphoreFullException) { }
    }
    public Task<bool> WaitAsync(int ms, CancellationToken token) => _signal.WaitAsync(ms, token);
    private void Stop()
    {
        var watcher = _watcher;
        _watcher = null;
        if (watcher == null) return;
        try
        {
            watcher.Added -= Added; watcher.Updated -= Updated;
            if (watcher.Status is DeviceWatcherStatus.Started or DeviceWatcherStatus.EnumerationCompleted) watcher.Stop();
        }
        catch (Exception) { }
    }
    // A final queued callback can still pulse the managed semaphore after Stop.
    public void Dispose() => Stop();
}
