using System.Runtime.InteropServices;

namespace PodBridge.Services;

/// <summary>
/// Optional WASAPI shared-mode silent render stream on one explicit endpoint.
/// This keeps the audio path active; it does not reduce Bluetooth codec latency.
/// It never changes the default endpoint, master volume, mute, or other sessions.
/// </summary>
public sealed class AudioKeepAlive : IDisposable, IAsyncDisposable
{
    private readonly SemaphoreSlim _operations = new(1, 1);
    private CancellationTokenSource? _stop;
    private Task? _worker;
    private int _disposed;
    private volatile bool _running;
    public bool IsRunning => _running;
    public string? EndpointId { get; private set; }
    public string? LastError { get; private set; }

    public async Task StartAsync(string endpointId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(endpointId)) throw new ArgumentException("请选择耳机音频输出。", nameof(endpointId));
        await _operations.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            if (IsRunning && string.Equals(EndpointId, endpointId, StringComparison.OrdinalIgnoreCase)) return;
            await StopCoreAsync().ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            _stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var token = _stop.Token;
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            EndpointId = endpointId; LastError = null;
            _worker = Task.Run(() => Render(endpointId, token, started), CancellationToken.None);
            await started.Task.ConfigureAwait(false);
        }
        catch
        {
            await StopCoreAsync().ConfigureAwait(false);
            throw;
        }
        finally { _operations.Release(); }
    }
    public async Task StopAsync()
    {
        await _operations.WaitAsync().ConfigureAwait(false);
        try { await StopCoreAsync().ConfigureAwait(false); }
        finally { _operations.Release(); }
    }
    private async Task StopCoreAsync()
    {
        _stop?.Cancel();
        if (_worker is not null) await _worker.ConfigureAwait(false);
        _worker = null; _stop?.Dispose(); _stop = null; EndpointId = null;
    }
    private void Render(string endpointId, CancellationToken token, TaskCompletionSource started)
    {
        CoreAudioNative.IMMDevice? device = null;
        IAudioClient? client = null; IAudioRenderClient? render = null;
        IntPtr format = IntPtr.Zero;
        bool com = false, active = false;
        try
        {
            token.ThrowIfCancellationRequested();
            CoreAudioNative.Check(CoreAudioNative.CoInitializeEx(IntPtr.Zero, 0)); com = true;
            device = CoreAudioNative.OpenActiveRender(endpointId);
            client = (IAudioClient)CoreAudioNative.Activate(device, typeof(IAudioClient).GUID);
            CoreAudioNative.Check(client.GetMixFormat(out format));
            Guid session = new("c9dfe4a9-f2d1-4f2a-95ad-1a218583b654");
            // 200 ms shared buffer; no endpoint-role or auto-conversion flags.
            CoreAudioNative.Check(client.Initialize(0, 0, 2_000_000, 0, format, ref session));
            CoreAudioNative.Check(client.GetBufferSize(out uint frames));
            Guid renderId = typeof(IAudioRenderClient).GUID;
            CoreAudioNative.Check(client.GetService(ref renderId, out IntPtr pointer));
            try { render = (IAudioRenderClient)Marshal.GetObjectForIUnknown(pointer); }
            finally { Marshal.Release(pointer); }
            FillSilence(render, frames);
            token.ThrowIfCancellationRequested();
            CoreAudioNative.Check(client.Start()); active = true; _running = true; started.TrySetResult();
            while (!token.WaitHandle.WaitOne(30))
            {
                CoreAudioNative.Check(device.GetState(out uint state));
                if (state != 1) throw new InvalidOperationException("耳机音频输出已断开，静音保活已停止。");
                CoreAudioNative.Check(client.GetCurrentPadding(out uint padding));
                if (padding < frames) FillSilence(render, frames - padding);
            }
        }
        catch (OperationCanceledException) { started.TrySetCanceled(token); }
        catch (Exception ex)
        {
            LastError = $"静音保活已停止：{ex.GetType().Name} (0x{ex.HResult:X8})";
            started.TrySetException(new InvalidOperationException(LastError, ex));
        }
        finally
        {
            _running = false;
            if (active && client is not null) { try { client.Stop(); client.Reset(); } catch (COMException) { } }
            CoreAudioNative.Release(render); CoreAudioNative.Release(client); CoreAudioNative.Release(device);
            if (format != IntPtr.Zero) Marshal.FreeCoTaskMem(format);
            if (com) CoreAudioNative.CoUninitialize();
        }
    }
    private static void FillSilence(IAudioRenderClient render, uint frames)
    {
        if (frames == 0) return;
        CoreAudioNative.Check(render.GetBuffer(frames, out _));
        CoreAudioNative.Check(render.ReleaseBuffer(frames, 2)); // AUDCLNT_BUFFERFLAGS_SILENT
    }
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        // Worker has no dispatcher dependency. The asynchronous path owns cleanup;
        // synchronous window shutdown must not block its UI behind a driver call.
        _ = StopAsync();
    }
    public async ValueTask DisposeAsync()
    {
        Interlocked.Exchange(ref _disposed, 1);
        await StopAsync().ConfigureAwait(false);
    }
    [ComImport, Guid("1cb9ad4c-dbfa-4c32-b178-c2f568a703b2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        [PreserveSig] int Initialize(int shareMode, uint flags, long duration, long periodicity, IntPtr format, ref Guid session);
        [PreserveSig] int GetBufferSize(out uint frames);
        [PreserveSig] int GetStreamLatency(out long latency);
        [PreserveSig] int GetCurrentPadding(out uint frames);
        [PreserveSig] int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closest);
        [PreserveSig] int GetMixFormat(out IntPtr format);
        [PreserveSig] int GetDevicePeriod(out long normal, out long minimum);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr handle);
        [PreserveSig] int GetService(ref Guid iid, out IntPtr service);
    }
    [ComImport, Guid("f294acfc-3146-4483-a7bf-addca7c260e2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioRenderClient
    {
        [PreserveSig] int GetBuffer(uint frames, out IntPtr buffer);
        [PreserveSig] int ReleaseBuffer(uint frames, uint flags);
    }
}
