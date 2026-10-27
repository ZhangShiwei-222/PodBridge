using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using PodBridge.Protocol;
using Windows.Devices.Enumeration;

namespace PodBridge.Services;

/// <summary>
/// Independent raw-SDU AAP client. StartAsync explicitly opens a hardware channel and subscribes.
/// Construction and device-interface inventory never connect, install a driver, or change security policy.
/// </summary>
public sealed class AapMonitor : IDisposable
{
    public const string RawInterfaceGuid = "9eec98bb-3c54-45d4-a843-7900c4635e08";
    public const string OpenAapInterfaceGuid = "1940220e-91ac-4db9-b735-2f595d93f001";
    private static readonly byte[] Handshake = Convert.FromHexString("00000400010002000000000000000000");
    private static readonly byte[] NotificationRequest = Convert.FromHexString("040004000f00ffffffff");
    private readonly object _gate = new();
    private Session? _current;
    private bool _disposed;
    private long _generation;
    private Task _pendingClose = Task.CompletedTask;
    private readonly SemaphoreSlim _startGate = new(1, 1);
    private static readonly SemaphoreSlim OpenGate = new(1, 1);
    public event Action<AapBatterySnapshot>? BatteryReceived;
    public event Action<string>? StatusChanged;
    public string? DeviceInterfacePath { get { lock (_gate) return _current?.Path; } }
    public bool IsRunning { get { lock (_gate) return _current is { Connected: true } s && IsCurrentLocked(s); } }

    private sealed class Session
    {
        public required CancellationTokenSource Cancellation;
        public required long Generation;
        public required string ContainerId;
        public string? Path;
        public SafeFileHandle? Handle;
        public OpenAapTransportClient? OpenAap;
        public bool Connected;
        public Task? Pump;
        public int Closing;
        public readonly TaskCompletionSource<bool> Closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public async Task StartAsync(string containerId, CancellationToken cancellationToken = default)
    {
        await _startGate.WaitAsync(cancellationToken);
        try { await StartCoreAsync(containerId, cancellationToken); }
        finally { _startGate.Release(); }
    }

    private async Task StartCoreAsync(string containerId, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(containerId, out var selected) || selected == Guid.Empty)
        {
            RaiseStatus(null, "AAP 未连接：请选择具有有效 ContainerId 的配对耳机。");
            return;
        }
        Stop();
        Task pending;
        lock (_gate) pending = _pendingClose;
        try { await pending.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken); }
        catch (Exception ex)
        {
            RaiseStatus(null, "AAP 未启动：上一通道关闭未确认。" + ex.Message);
            return;
        }
        Session session;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            session = new Session
            {
                Cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken),
                Generation = ++_generation, ContainerId = selected.ToString("B")
            };
            _current = session;
        }
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(session.Cancellation.Token);
        startup.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            RaiseStatus(session, "正在查找所选耳机的 AAP 驱动接口；此操作会建立硬件通道。");
            var interfaces = await EnumerateAsync(OpenAapInterfaceGuid, startup.Token);
            var matches = interfaces.Where(d => d.IsEnabled && ContainerMatches(d, selected)).ToArray();
            bool useOpenAap = matches.Length > 0;
            if (!useOpenAap)
            {
                interfaces = await EnumerateAsync(RawInterfaceGuid, startup.Token);
                matches = interfaces.Where(d => d.IsEnabled && ContainerMatches(d, selected)).ToArray();
            }
            if (matches.Length == 0)
            {
                RaiseStatus(session, interfaces.Count == 0
                        ? "AAP 未连接：未发现已安装的 raw-SDU AAP 驱动接口。需要将兼容驱动绑定到这副耳机的 AAP 服务；未以 BLE 电量冒充 1%。"
                        : "AAP 未连接：已有 AAP 接口，但没有接口的 ContainerId 与所选耳机精确匹配。未打开其他设备。");
                EndSession(session);
                return;
            }
            if (matches.Length != 1)
            {
                RaiseStatus(session, "AAP 未连接：同一 ContainerId 存在多个启用接口，无法唯一选择，未打开硬件。");
                EndSession(session);
                return;
            }
            string path = matches[0].Id;
            if (string.IsNullOrWhiteSpace(path) || path.Length > 32767)
                throw new InvalidOperationException("设备接口路径无效。");
            SafeFileHandle handle = await OpenBoundedAsync(path, startup.Token);
            bool transferred = false;
            try
            {
                startup.Token.ThrowIfCancellationRequested();
                lock (_gate)
                {
                    if (!IsCurrentLocked(session)) throw new OperationCanceledException();
                    session.Path = path; session.Handle = handle;
                    if (useOpenAap) session.OpenAap = new OpenAapTransportClient(handle);
                    transferred = true;
                }
                if (session.OpenAap is { } client)
                {
                    await client.ConnectAndSubscribeAsync(startup.Token);
                    startup.Token.ThrowIfCancellationRequested(); EnsureCurrent(session);
                }
                else
                {
                    // Raw interface: one native OVERLAPPED operation per SDU, with no FileStream seeking or buffering.
                    await OverlappedIo.WriteRawAsync(handle, Handshake, startup.Token);
                    startup.Token.ThrowIfCancellationRequested(); EnsureCurrent(session);
                    await OverlappedIo.WriteRawAsync(handle, NotificationRequest, startup.Token);
                    startup.Token.ThrowIfCancellationRequested(); EnsureCurrent(session);
                }
                lock (_gate) { if (!IsCurrentLocked(session)) throw new OperationCanceledException(); session.Connected = true; }
                RaiseStatus(session, "AAP 握手与通知订阅已发送；等待真实整数电量帧。设备接口：" + path);
                session.Pump = ReadPumpAsync(session);
            }
            finally
            {
                if (!transferred) handle.Dispose();
            }
        }
        catch (OperationCanceledException)
        {
            if (IsCurrent(session)) RaiseStatus(session, session.Cancellation.IsCancellationRequested
                ? "AAP 连接已取消。" : "AAP 连接超时（15 秒）；未获得可用通道。");
            EndSession(session);
        }
        catch (Exception ex)
        {
            RaiseStatus(session, "AAP 连接失败：" + ex.Message);
            EndSession(session);
        }
        finally { if (session.Pump is null) session.Cancellation.Dispose(); }
    }

    private static async Task<IReadOnlyList<DeviceInformation>> EnumerateAsync(string interfaceGuid, CancellationToken token)
    {
        string selector = "System.Devices.InterfaceClassGuid:=\"{" + interfaceGuid + "}\"";
        return await DeviceInformation.FindAllAsync(selector, new[] { "System.Devices.ContainerId" }, DeviceInformationKind.DeviceInterface).AsTask(token);
    }

    public static async Task<IReadOnlyList<AapInterfaceInfo>> GetInterfacesAsync(CancellationToken token)
    {
        var result = new List<AapInterfaceInfo>();
        foreach (string guid in new[] { OpenAapInterfaceGuid, RawInterfaceGuid })
            foreach (var device in await EnumerateAsync(guid, token))
            {
                device.Properties.TryGetValue("System.Devices.ContainerId", out var container);
                result.Add(new AapInterfaceInfo(guid, device.Id, device.Name, device.IsEnabled, container?.ToString()));
            }
        return result;
    }

    private static bool ContainerMatches(DeviceInformation device, Guid selected) =>
        device.Properties.TryGetValue("System.Devices.ContainerId", out var value)
        && Guid.TryParse(value?.ToString(), out var container) && container == selected;

    private static async Task<SafeFileHandle> OpenBoundedAsync(string path, CancellationToken token)
    {
        // Even if a legacy driver's FileCreate hangs, only one native open worker can remain pending.
        await OpenGate.WaitAsync(token);
        // CreateFile can block in a driver's FileCreate callback even with OVERLAPPED set.
        // A token-aware wrapper closes any late handle and uses CancelSynchronousIo on the opening thread.
        var open = Task.Run(() =>
        {
            token.ThrowIfCancellationRequested();
            SafeFileHandle? threadHandle = null;
            try
            {
                if (DuplicateHandle(GetCurrentProcess(), GetCurrentThread(), GetCurrentProcess(), out var realThread, 0, false, 2))
                    threadHandle = realThread;
                using var registration = token.Register(() =>
                {
                    if (threadHandle is not null && !threadHandle.IsInvalid && !threadHandle.IsClosed)
                        CancelSynchronousIo(threadHandle);
                });
                var handle = CreateFile(path, 0xc0000000, 3, IntPtr.Zero, 3, 0x40000000, IntPtr.Zero);
                if (handle.IsInvalid)
                {
                    int error = Marshal.GetLastWin32Error(); handle.Dispose();
                    throw new Win32Exception(error, "打开 AAP 设备接口失败（Win32 " + error + "）。");
                }
                if (token.IsCancellationRequested) { handle.Dispose(); token.ThrowIfCancellationRequested(); }
                return handle;
            }
            finally { threadHandle?.Dispose(); OpenGate.Release(); }
        });
        try { return await open.WaitAsync(token); }
        catch
        {
            _ = open.ContinueWith(t =>
            {
                if (t.Status == TaskStatus.RanToCompletion) t.Result.Dispose();
                else _ = t.Exception;
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            throw;
        }
    }

    private async Task ReadPumpAsync(Session session)
    {
        try
        {
            while (IsCurrent(session))
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(session.Cancellation.Token);
                deadline.CancelAfter(TimeSpan.FromSeconds(60));
                byte[] buffer = session.OpenAap is { } client
                    ? await client.ReadSduAsync(deadline.Token)
                    : await OverlappedIo.ReadRawAsync(session.Handle ?? throw new IOException("AAP 句柄未初始化。"), deadline.Token);
                int count = buffer.Length;
                EnsureCurrent(session);
                if (count == 0) { RaiseStatus(session, "AAP 通道已结束，当前 1% 电量应标为过期。"); break; }
                // This ABI carries one L2CAP SDU per driver read. Never concatenate unrelated packets
                // or search for a battery marker inside a malformed SDU and accept a partial record.
                if (AapDecoder.TryDecodeBattery(buffer.AsSpan(0, count), DateTimeOffset.UtcNow, session.ContainerId, out var snapshot)
                    && snapshot is not null)
                {
                    RaiseBattery(session, snapshot with { Source = session.OpenAap is not null ? "OpenAAP ABI 1.2 · 真实整数电量" : "AAP raw SDU · 真实整数电量" });
                    continue;
                }
                // Non-battery AAP SDUs (handshake, ear state, metadata) are allowed but not interpreted.
                // Bounded framing is checked; battery-shaped malformed packets are rejected atomically.
                if (count >= 6 && buffer[0] == 4 && buffer[1] == 0 && buffer[2] == 4 && buffer[3] == 0
                    && buffer[4] == 4 && buffer[5] == 0)
                    RaiseStatus(session, "AAP 收到无效电量帧，整帧已拒绝，未更新任何组件。");
            }
        }
        catch (OperationCanceledException)
        {
            if (!session.Cancellation.IsCancellationRequested) RaiseStatus(session, "AAP 60 秒未收到 SDU，通道已停止；上次电量不代表实时读取。");
        }
        catch (Exception ex) { RaiseStatus(session, "AAP 读取已停止：" + ex.Message); }
        finally { EndSession(session); session.Cancellation.Dispose(); }
    }

    private bool IsCurrentLocked(Session session) => !_disposed && ReferenceEquals(_current, session)
        && session.Generation == _generation && !session.Cancellation.IsCancellationRequested;
    private bool IsCurrent(Session session) { lock (_gate) return IsCurrentLocked(session); }
    private void EnsureCurrent(Session session) { if (!IsCurrent(session)) throw new OperationCanceledException(); }

    public void Stop()
    {
        Session? session;
        lock (_gate) { session = _current; _current = null; ++_generation; }
        if (session is not null) TrackClose(CloseSession(session));
    }

    private void EndSession(Session session)
    {
        lock (_gate) { if (ReferenceEquals(_current, session)) { _current = null; ++_generation; } }
        TrackClose(CloseSession(session));
    }
    private void TrackClose(Task closing)
    {
        lock (_gate) _pendingClose = _pendingClose.IsCompletedSuccessfully
            ? closing : Task.WhenAll(_pendingClose, closing);
    }
    private static Task CloseSession(Session session)
    {
        if (Interlocked.Exchange(ref session.Closing, 1) != 0) return session.Closed.Task;
        try { session.Cancellation.Cancel(); } catch (ObjectDisposedException) { }
        session.Connected = false;
        CancelHandle(session.Handle);
        if (session.OpenAap is not null) session.OpenAap.Dispose();
        else session.Handle?.Dispose();
        _ = FinishCloseAsync(session);
        return session.Closed.Task;
    }
    private static async Task FinishCloseAsync(Session session)
    {
        try
        {
            if (session.OpenAap is not null) await session.OpenAap.CleanupCompleted;
            if (session.Pump is not null) await session.Pump;
            session.Closed.TrySetResult(true);
        }
        catch (Exception ex) { session.Closed.TrySetException(ex); }
        finally { session.Cancellation.Dispose(); }
    }
    private static void CancelHandle(SafeFileHandle? handle)
    {
        if (handle is null || handle.IsInvalid || handle.IsClosed) return;
        try { CancelIoEx(handle, IntPtr.Zero); } catch (ObjectDisposedException) { }
    }

    private void RaiseStatus(Session? session, string message)
    {
        lock (_gate) if (_disposed || (session is not null && !IsCurrentLocked(session))) return;
        var handler = StatusChanged;
        if (handler is not null) foreach (Action<string> subscriber in handler.GetInvocationList()) try { subscriber(message); } catch (Exception) { }
    }
    private void RaiseBattery(Session session, AapBatterySnapshot snapshot)
    {
        if (!IsCurrent(session)) return;
        var handler = BatteryReceived;
        if (handler is not null) foreach (Action<AapBatterySnapshot> subscriber in handler.GetInvocationList())
        {
            if (!IsCurrent(session)) return;
            try { subscriber(snapshot); } catch (Exception) { }
        }
    }
    public void Dispose()
    {
        lock (_gate) { if (_disposed) return; _disposed = true; }
        Stop(); BatteryReceived = null; StatusChanged = null;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CancelIoEx(SafeFileHandle handle, IntPtr overlapped);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CancelSynchronousIo(SafeFileHandle thread);
    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentThread();
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool DuplicateHandle(IntPtr sourceProcess, IntPtr sourceHandle,
        IntPtr targetProcess, out SafeFileHandle targetHandle, uint access, bool inherit, uint options);
}

public sealed record AapInterfaceInfo(string InterfaceGuid, string Path, string Name, bool Enabled, string? ContainerId);
