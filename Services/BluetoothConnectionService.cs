using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace PodBridge.Services;

public enum BluetoothAudioService { A2dp, HandsFree }
public enum BluetoothServiceOutcome { Observed, Applied, AlreadySet, Busy, TimedOut, Cancelled, NotPaired, AmbiguousRadio, Failed, ConnectionNeedsWindows, CoolingDown }
public sealed record BluetoothServiceResult(BluetoothServiceOutcome Outcome, ulong DeviceAddress,
    BluetoothAudioService Service, bool? ServiceEnabled, bool? WindowsConnected, uint? NativeError, string Message);

/// <summary>
/// Explicit per-device profile configuration, NOT a general Connect/Disconnect API.
/// BluetoothSetServiceState installs/removes the corresponding profile device driver.
/// Enabling a profile does not prove an ACL or audio connection; fConnected is reported separately.
/// No pairing, radio, security-policy, or unrelated-device changes are performed.
/// https://learn.microsoft.com/windows/win32/api/bluetoothapis/nf-bluetoothapis-bluetoothsetservicestate
/// </summary>
public sealed class BluetoothConnectionService : IDisposable
{
    private static readonly Guid A2dpSink = new("0000110b-0000-1000-8000-00805f9b34fb");
    private static readonly Guid HandsFree = new("0000111e-0000-1000-8000-00805f9b34fb");
    // Shared across instances: a timed-out native call cannot overlap a later profile mutation.
    private static readonly SemaphoreSlim NativeGate = new(1, 1);
    public static bool NativeOperationPending => NativeGate.CurrentCount == 0;
    private readonly object _autoGate = new();
    private readonly Dictionary<ulong, long> _lastAutomaticAttempt = new();
    private volatile bool _disposed;

    public Task<BluetoothServiceResult> QueryAsync(ulong address, BluetoothAudioService service,
        CancellationToken cancellationToken = default) => RunAsync(address, service, null, TimeSpan.FromSeconds(10), cancellationToken);

    /// <summary>UI must call this an audio service enable/disable action, not Connect/Disconnect.
    /// A timeout means the native call may still finish; its serialization lock remains held.</summary>
    public Task<BluetoothServiceResult> SetServiceEnabledAsync(ulong address, BluetoothAudioService service, bool enabled,
        CancellationToken cancellationToken = default) => RunAsync(address, service, enabled, TimeSpan.FromSeconds(15), cancellationToken);

    /// <summary>Conservative automatic reconnect capability probe. Does not toggle profile drivers.
    /// No documented connection API is claimed; caller should offer Windows Bluetooth settings.</summary>
    public async Task<BluetoothServiceResult> TryAutoConnectAsync(ulong address, CancellationToken cancellationToken = default)
    {
        Validate(address, BluetoothAudioService.A2dp);
        lock (_autoGate)
        {
            long now = Environment.TickCount64;
            if (_lastAutomaticAttempt.TryGetValue(address, out long previous) && now - previous < 60_000)
                return Result(BluetoothServiceOutcome.CoolingDown, address, BluetoothAudioService.A2dp, "自动连接检查冷却中（60秒）；未更改设备服务。");
            if (_lastAutomaticAttempt.Count >= 32 && !_lastAutomaticAttempt.ContainsKey(address)) _lastAutomaticAttempt.Clear();
            _lastAutomaticAttempt[address] = now;
        }
        var state = await QueryAsync(address, BluetoothAudioService.A2dp, cancellationToken);
        if (state.Outcome != BluetoothServiceOutcome.Observed || state.WindowsConnected == true) return state;
        return state with { Outcome = BluetoothServiceOutcome.ConnectionNeedsWindows,
            Message = "Windows 尚未报告设备连接。服务启用不等于连接；请在 Windows 蓝牙设置中连接，未自动翻转驱动。" };
    }

    private async Task<BluetoothServiceResult> RunAsync(ulong address, BluetoothAudioService service, bool? enabled,
        TimeSpan timeout, CancellationToken cancellationToken)
    {
        Validate(address, service);
        if (cancellationToken.IsCancellationRequested) return Result(BluetoothServiceOutcome.Cancelled, address, service, "操作已取消，未提交服务变更。");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        // Capture the token itself; the native operation can outlive the caller's deadline scope.
        CancellationToken token = deadline.Token;
        var pending = Task.Run(() =>
        {
            if (!NativeGate.Wait(0)) return Result(BluetoothServiceOutcome.Busy, address, service, "上一项蓝牙服务操作尚未完成；未启动新的操作。");
            try
            {
                if (_disposed || token.IsCancellationRequested) return Result(BluetoothServiceOutcome.Cancelled, address, service, "操作已取消，未提交服务变更。");
                return Execute(address, service, enabled, token);
            }
            catch (Exception ex) { return Result(BluetoothServiceOutcome.Failed, address, service, "蓝牙服务操作失败：" + ex.GetType().Name); }
            finally { NativeGate.Release(); }
        });
        try { return await pending.WaitAsync(token); }
        catch (OperationCanceledException)
        {
            return Result(cancellationToken.IsCancellationRequested ? BluetoothServiceOutcome.Cancelled : BluetoothServiceOutcome.TimedOut,
                address, service, "等待已结束；若原生服务调用已经开始，它仍可能完成。结果未知，请稍后刷新；期间禁止重叠操作。");
        }
    }

    private void Validate(ulong address, BluetoothAudioService service)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (address == 0 || address > 0xFFFFFFFFFFFFUL) throw new ArgumentOutOfRangeException(nameof(address));
        if (!Enum.IsDefined(service)) throw new ArgumentOutOfRangeException(nameof(service));
    }
    private static BluetoothServiceResult Execute(ulong address, BluetoothAudioService service, bool? enabled, CancellationToken token)
    {
        var radios = new List<SafeFileHandle>();
        IntPtr finder = IntPtr.Zero;
        try
        {
            var search = new RadioFindParams { Size = (uint)Marshal.SizeOf<RadioFindParams>() };
            finder = BluetoothFindFirstRadio(ref search, out IntPtr radio);
            if (finder == IntPtr.Zero) return Result(BluetoothServiceOutcome.Failed, address, service, "未找到蓝牙适配器。", nativeError: (uint)Marshal.GetLastWin32Error());
            do { radios.Add(new SafeFileHandle(radio, true)); } while (BluetoothFindNextRadio(finder, out radio));
            SafeFileHandle? target = null;
            DeviceInfo targetInfo = default;
            int matches = 0;
            foreach (var handle in radios)
            {
                if (token.IsCancellationRequested) return Result(BluetoothServiceOutcome.Cancelled, address, service, "操作已取消，未提交服务变更。");
                var info = CreateInfo(address);
                uint error = BluetoothGetDeviceInfo(handle, ref info);
                if (error != 0 || !info.Authenticated || !info.Remembered || info.Address != address) continue;
                target = handle; targetInfo = info; matches++;
            }
            if (matches == 0 || target is null) return Result(BluetoothServiceOutcome.NotPaired, address, service, "精确地址未在本机适配器上找到已认证配对；未更改任何服务。");
            if (matches != 1) return Result(BluetoothServiceOutcome.AmbiguousRadio, address, service, "多个适配器包含同一配对地址；需先确定适配器，未执行操作。");
            Guid requested = service == BluetoothAudioService.A2dp ? A2dpSink : HandsFree;
            var before = ReadEnabled(target, ref targetInfo, requested);
            if (before.Error != 0) return Result(BluetoothServiceOutcome.Failed, address, service, "无法查询已启用服务；未执行变更。", targetInfo.Connected, before.Error);
            if (!enabled.HasValue) return Result(BluetoothServiceOutcome.Observed, address, service, "已读取 Windows 设备连接标志及已启用服务。", targetInfo.Connected, 0, before.Enabled);
            if (before.Enabled == enabled.Value) return Result(BluetoothServiceOutcome.AlreadySet, address, service, "服务已处于所选状态；未翻转服务。", targetInfo.Connected, 0, before.Enabled);
            if (token.IsCancellationRequested) return Result(BluetoothServiceOutcome.Cancelled, address, service, "操作已取消，未提交服务变更。", targetInfo.Connected, null, before.Enabled);
            uint nativeResult = BluetoothSetServiceState(target, ref targetInfo, ref requested, enabled.Value ? 1u : 0u);
            // Query actual state after the native return. Never infer connection from a successful enable.
            var refreshed = CreateInfo(address);
            uint infoError = BluetoothGetDeviceInfo(target, ref refreshed);
            bool? connected = infoError == 0 ? refreshed.Connected : null;
            var after = ReadEnabled(target, ref targetInfo, requested);
            if (nativeResult != 0) return Result(BluetoothServiceOutcome.Failed, address, service,
                "Windows 未确认服务变更：" + new Win32Exception(unchecked((int)nativeResult)).Message,
                connected, nativeResult, after.Error == 0 ? after.Enabled : null);
            bool verified = after.Error == 0 && after.Enabled == enabled.Value;
            return Result(verified ? BluetoothServiceOutcome.Applied : BluetoothServiceOutcome.Failed, address, service,
                verified ? "服务配置已回读确认；设备是否连接以 WindowsConnected 标志为准。" : "原生调用已返回，但服务状态尚未确认，请刷新。",
                connected, after.Error, after.Error == 0 ? after.Enabled : null);
        }
        finally
        {
            if (finder != IntPtr.Zero) BluetoothFindRadioClose(finder);
            foreach (var radio in radios) radio.Dispose();
        }
    }
    private static (bool Enabled, uint Error) ReadEnabled(SafeFileHandle radio, ref DeviceInfo info, Guid service)
    {
        var buffer = new Guid[64]; uint count = (uint)buffer.Length;
        uint error = BluetoothEnumerateInstalledServices(radio, ref info, ref count, buffer);
        if (error != 0 || count > buffer.Length) return (false, error == 0 ? 234u : error);
        return (buffer.Take((int)count).Contains(service), 0);
    }
    private static DeviceInfo CreateInfo(ulong address) => new() { Size = (uint)Marshal.SizeOf<DeviceInfo>(), Address = address, Name = "" };
    private static BluetoothServiceResult Result(BluetoothServiceOutcome outcome, ulong address, BluetoothAudioService service,
        string message, bool? connected = null, uint? nativeError = null, bool? enabled = null)
        => new(outcome, address, service, enabled, connected, nativeError, message);
    public void Dispose() => _disposed = true;

    [StructLayout(LayoutKind.Sequential)] private struct RadioFindParams { public uint Size; }
    [StructLayout(LayoutKind.Sequential)] private struct SystemTime
    { public ushort Year, Month, DayOfWeek, Day, Hour, Minute, Second, Milliseconds; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DeviceInfo
    {
        public uint Size;
        public ulong Address;
        public uint ClassOfDevice;
        [MarshalAs(UnmanagedType.Bool)] public bool Connected;
        [MarshalAs(UnmanagedType.Bool)] public bool Remembered;
        [MarshalAs(UnmanagedType.Bool)] public bool Authenticated;
        public SystemTime LastSeen, LastUsed;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 248)] public string Name;
    }
    [DllImport("bthprops.cpl", SetLastError = true)] private static extern IntPtr BluetoothFindFirstRadio(ref RadioFindParams parameters, out IntPtr radio);
    [DllImport("bthprops.cpl", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool BluetoothFindNextRadio(IntPtr finder, out IntPtr radio);
    [DllImport("bthprops.cpl")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool BluetoothFindRadioClose(IntPtr finder);
    [DllImport("bthprops.cpl", CharSet = CharSet.Unicode)] private static extern uint BluetoothGetDeviceInfo(SafeFileHandle radio, ref DeviceInfo info);
    [DllImport("bthprops.cpl", CharSet = CharSet.Unicode)] private static extern uint BluetoothEnumerateInstalledServices(SafeFileHandle radio, ref DeviceInfo info, ref uint count, [Out] Guid[] services);
    [DllImport("bthprops.cpl", CharSet = CharSet.Unicode)] private static extern uint BluetoothSetServiceState(SafeFileHandle radio, ref DeviceInfo info, ref Guid service, uint flags);
}
