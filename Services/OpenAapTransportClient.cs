using System.Buffers.Binary;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace PodBridge.Services;

/// <summary>Independent encoding of the published OpenAapIoctl.h ABI 1.2 (pack 8, little endian).</summary>
public static class OpenAapAbi
{
    public const int FrameHeaderSize = 48, MaxSduBytes = 4096;
    public const uint GetCaps = 0x226000, GetState = 0x226004, Connect = 0x22a008,
        Disconnect = 0x22a00c, ReadSdu = 0x226010, WriteSdu = 0x22a014;
    private static uint U32(ReadOnlySpan<byte> p, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(p.Slice(offset, 4));
    private static ulong U64(ReadOnlySpan<byte> p, int offset) => BinaryPrimitives.ReadUInt64LittleEndian(p.Slice(offset, 8));
    private static void Put32(Span<byte> p, int offset, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(p.Slice(offset, 4), value);
    private static void Put64(Span<byte> p, int offset, ulong value) => BinaryPrimitives.WriteUInt64LittleEndian(p.Slice(offset, 8), value);
    private static bool Version(ReadOnlySpan<byte> p) => p[4] == 1 && p[5] == 0 && p[6] == 2 && p[7] == 0;
    private static bool Zero(ReadOnlySpan<byte> p) { foreach (byte value in p) if (value != 0) return false; return true; }
    private static byte[] Header(int size)
    {
        byte[] p = new byte[size]; Put32(p, 0, (uint)size); p[4] = 1; p[6] = 2; return p;
    }
    public static byte[] BuildControl() => Header(32);
    public static byte[] BuildReadRequest(ulong generation, ulong requestId)
    {
        if (generation == 0 || requestId == 0) throw new ArgumentOutOfRangeException(nameof(generation));
        byte[] p = Header(48); Put64(p, 16, generation); Put64(p, 24, requestId); return p;
    }
    public static byte[] BuildWriteFrame(ReadOnlySpan<byte> payload, ulong generation, ulong requestId)
    {
        if (payload.Length is < 1 or > MaxSduBytes || generation == 0 || requestId == 0)
            throw new ArgumentOutOfRangeException(nameof(payload));
        byte[] p = Header(48 + payload.Length); Put32(p, 12, (uint)payload.Length);
        Put64(p, 16, requestId); Put64(p, 24, generation); payload.CopyTo(p.AsSpan(48)); return p;
    }
    public static bool TryParseCaps(ReadOnlySpan<byte> p, out int maxSdu)
    {
        maxSdu = 0;
        if (p.Length != 60 || U32(p, 0) != 60 || !Version(p) || !Zero(p[28..])) return false;
        uint maximum = U32(p, 8), backlog = U32(p, 20);
        if (maximum is < 16 or > MaxSduBytes || U32(p, 12) != 1 || U32(p, 16) != 1
            || backlog < maximum || backlog > MaxSduBytes * 4 || U32(p, 24) != 3) return false;
        maxSdu = (int)maximum; return true;
    }
    public static bool TryParseConnectedState(ReadOnlySpan<byte> p, int maxSdu, out ulong generation, out int inMtu, out int outMtu)
    {
        generation = 0; inMtu = outMtu = 0;
        if (p.Length != 104 || U32(p, 0) != 104 || !Version(p) || U32(p, 8) != 3
            || !Zero(p.Slice(12, 4)) || !Zero(p[72..]) || U64(p, 16) == 0 || U64(p, 24) == 0
            || U64(p, 24) > 0xffffffffffff || U32(p, 32) == 0 || U32(p, 36) == 0
            || U32(p, 32) > maxSdu || U32(p, 36) > maxSdu || U32(p, 44) > MaxSduBytes * 4) return false;
        generation = U64(p, 16); inMtu = (int)U32(p, 32); outMtu = (int)U32(p, 36); return true;
    }
    public static bool TryUnwrapReadFrame(ReadOnlySpan<byte> p, ulong expectedGeneration, ulong expectedRequestId,
        int limit, out byte[]? payload)
    {
        payload = null;
        if (p.Length is <= FrameHeaderSize or > FrameHeaderSize + MaxSduBytes || !Version(p)
            || U32(p, 0) != p.Length || U32(p, 8) != 0 || U32(p, 12) == 0 || U32(p, 12) > limit
            || U32(p, 12) + FrameHeaderSize != p.Length || expectedGeneration == 0 || expectedRequestId == 0
            || U64(p, 16) != expectedRequestId || U64(p, 24) != expectedGeneration || !Zero(p.Slice(32, 16))) return false;
        payload = p[48..].ToArray(); return true;
    }
}

/// <summary>Only CONNECT, fixed subscription, validated READ_SDU and own-session DISCONNECT are exposed.</summary>
internal sealed class OpenAapTransportClient : IDisposable
{
    private readonly SafeFileHandle _handle;
    private long _requestId;
    private int _disposed;
    private bool _connectAttempted;
    private int _maxSdu, _inMtu, _outMtu;
    private ulong _generation;
    private readonly TaskCompletionSource<bool> _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task CleanupCompleted => _closed.Task;
    public bool Connected { get; private set; }
    public OpenAapTransportClient(SafeFileHandle handle) => _handle = handle;

    public async Task ConnectAndSubscribeAsync(CancellationToken token)
    {
        byte[] caps = await IoctlAsync(OpenAapAbi.GetCaps, Array.Empty<byte>(), 60, token);
        if (!OpenAapAbi.TryParseCaps(caps, out _maxSdu)) throw new IOException("OpenAAP ABI/feature/边界校验失败，需要 generation V2 ABI 1.2。");
        token.ThrowIfCancellationRequested();
        _connectAttempted = true;
        byte[] connected = await IoctlAsync(OpenAapAbi.Connect, OpenAapAbi.BuildControl(), 0, token);
        if (connected.Length != 0) throw new IOException("CONNECT 返回了非空数据。");
        byte[] state = await IoctlAsync(OpenAapAbi.GetState, Array.Empty<byte>(), 104, token);
        if (!OpenAapAbi.TryParseConnectedState(state, _maxSdu, out _generation, out _inMtu, out _outMtu))
            throw new IOException("OpenAAP 未确认已连接状态、有效 MTU 与 generation。");
        await WriteFixedAsync(Convert.FromHexString("00000400010002000000000000000000"), token);
        await WriteFixedAsync(Convert.FromHexString("040004000f00ffffffff"), token);
        state = await IoctlAsync(OpenAapAbi.GetState, Array.Empty<byte>(), 104, token);
        if (!OpenAapAbi.TryParseConnectedState(state, _maxSdu, out ulong generation, out _inMtu, out _outMtu) || generation != _generation)
            throw new IOException("订阅过程中 OpenAAP 连接 generation 已改变。");
        token.ThrowIfCancellationRequested();
        Connected = true;
    }
    private ulong NextRequest()
    {
        long id = Interlocked.Increment(ref _requestId);
        if (id <= 0) throw new IOException("OpenAAP 请求标识已耗尽。");
        return (ulong)id;
    }
    private async Task WriteFixedAsync(byte[] bytes, CancellationToken token)
    {
        if (bytes.Length > _outMtu) throw new IOException("AAP 固定订阅包超过 OutMtu。");
        byte[] result = await IoctlAsync(OpenAapAbi.WriteSdu, OpenAapAbi.BuildWriteFrame(bytes, _generation, NextRequest()), 0, token);
        if (result.Length != 0) throw new IOException("WRITE_SDU 返回了非空数据。");
    }
    public async Task<byte[]> ReadSduAsync(CancellationToken token)
    {
        if (!Connected || Volatile.Read(ref _disposed) != 0) throw new IOException("OpenAAP 会话未连接。");
        ulong request = NextRequest();
        byte[] frame = await IoctlAsync(OpenAapAbi.ReadSdu, OpenAapAbi.BuildReadRequest(_generation, request), 48 + _maxSdu, token);
        if (!OpenAapAbi.TryUnwrapReadFrame(frame, _generation, request, Math.Min(_inMtu, _maxSdu), out var payload) || payload is null)
            throw new IOException("OpenAAP SDU 的大小、requestId 或 generation 不匹配，已拒绝。");
        return payload;
    }
    private Task<byte[]> IoctlAsync(uint code, byte[] input, int capacity, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return OverlappedIo.InvokeAsync(_handle, code, input, capacity, token);
    }
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Connected = false;
        OverlappedIo.CancelAll(_handle);
        _ = CleanupAsync();
    }
    private async Task CleanupAsync()
    {
        Exception? failure = null;
        try
        {
            if (_connectAttempted && !_handle.IsInvalid && !_handle.IsClosed)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                await OverlappedIo.InvokeAsync(_handle, OpenAapAbi.Disconnect, OpenAapAbi.BuildControl(), 0, timeout.Token);
                // DISCONNECT accepts an asynchronous close. Do not reopen this transport until it drained.
                while (true)
                {
                    byte[] state = await OverlappedIo.InvokeAsync(_handle, OpenAapAbi.GetState, Array.Empty<byte>(), 104, timeout.Token);
                    if (state.Length != 104) throw new IOException("关闭后的状态响应无效。");
                    uint phase = BinaryPrimitives.ReadUInt32LittleEndian(state.AsSpan(8, 4));
                    if (phase is 0 or 1) break;
                    await Task.Delay(60, timeout.Token);
                }
            }
        }
        catch (Exception ex) { failure = ex; }
        finally
        {
            _handle.Dispose();
            if (failure is null) _closed.TrySetResult(true);
            else _closed.TrySetException(new IOException("AAP 关闭尚未确认；为避免旧连接影响新会话，请重启应用后重试。", failure));
        }
    }
}

/// <summary>Native OVERLAPPED buffers remain alive until kernel completion, including after caller cancellation.</summary>
internal static class OverlappedIo
{
    [StructLayout(LayoutKind.Sequential)] private struct NativeOverlappedData
    {
        public UIntPtr Internal, InternalHigh;
        public uint Offset, OffsetHigh;
        public IntPtr Event;
    }
    public static void CancelAll(SafeFileHandle handle)
    {
        try { if (!handle.IsClosed && !handle.IsInvalid) CancelIoEx(handle.DangerousGetHandle(), IntPtr.Zero); }
        catch (ObjectDisposedException) { }
    }
    public static Task<byte[]> InvokeAsync(SafeFileHandle handle, uint code, byte[] input, int capacity, CancellationToken token) =>
        InvokeCoreAsync(handle, code, input, capacity, token, null);
    public static Task<byte[]> ReadRawAsync(SafeFileHandle handle, CancellationToken token) =>
        InvokeCoreAsync(handle, 0, Array.Empty<byte>(), 4096, token, false);
    public static Task<byte[]> WriteRawAsync(SafeFileHandle handle, byte[] bytes, CancellationToken token) =>
        InvokeCoreAsync(handle, 0, bytes, 0, token, true);
    private static async Task<byte[]> InvokeCoreAsync(SafeFileHandle handle, uint code, byte[] input, int capacity, CancellationToken token, bool? rawWrite)
    {
        token.ThrowIfCancellationRequested();
        if (input.Length > 4144 || capacity is < 0 or > 4144) throw new ArgumentOutOfRangeException(nameof(capacity));
        bool added = false;
        handle.DangerousAddRef(ref added);
        IntPtr nativeHandle = handle.DangerousGetHandle();
        IntPtr inBuffer = IntPtr.Zero, outBuffer = IntPtr.Zero, overlapped = IntPtr.Zero;
        EventWaitHandle? signal = null;
        RegisteredWaitHandle? wait = null;
        CancellationTokenRegistration cancellation = default;
        var completion = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool submitted = false;
        int cleaned = 0;
        void Cleanup()
        {
            if (Interlocked.Exchange(ref cleaned, 1) != 0) return;
            cancellation.Dispose(); wait?.Unregister(null); signal?.Dispose();
            if (inBuffer != IntPtr.Zero) Marshal.FreeHGlobal(inBuffer);
            if (outBuffer != IntPtr.Zero) Marshal.FreeHGlobal(outBuffer);
            if (overlapped != IntPtr.Zero) Marshal.FreeHGlobal(overlapped);
            if (added) handle.DangerousRelease();
        }
        void Complete()
        {
            if (GetOverlappedResult(nativeHandle, overlapped, out uint bytes, false))
                completion.TrySetResult(checked((int)bytes));
            else
            {
                int error = Marshal.GetLastWin32Error();
                if (error == 995) completion.TrySetCanceled();
                else completion.TrySetException(new Win32Exception(error, "OpenAAP IOCTL 失败（Win32 " + error + "）。"));
            }
        }
        try
        {
            signal = new EventWaitHandle(false, EventResetMode.ManualReset);
            if (input.Length > 0) { inBuffer = Marshal.AllocHGlobal(input.Length); Marshal.Copy(input, 0, inBuffer, input.Length); }
            if (capacity > 0) outBuffer = Marshal.AllocHGlobal(capacity);
            overlapped = Marshal.AllocHGlobal(Marshal.SizeOf<NativeOverlappedData>());
            Marshal.StructureToPtr(new NativeOverlappedData { Event = signal.SafeWaitHandle.DangerousGetHandle() }, overlapped, false);
            uint immediateBytes;
            bool immediate = rawWrite switch
            {
                true => WriteFile(nativeHandle, inBuffer, input.Length, out immediateBytes, overlapped),
                false => ReadFile(nativeHandle, outBuffer, capacity, out immediateBytes, overlapped),
                null => DeviceIoControl(nativeHandle, code, inBuffer, input.Length, outBuffer, capacity, out immediateBytes, overlapped)
            };
            int error = immediate ? 0 : Marshal.GetLastWin32Error();
            if (!immediate && error != 997) throw new Win32Exception(error, "OpenAAP IOCTL 提交失败（Win32 " + error + "）。");
            submitted = true;
            if (immediate) completion.TrySetResult(checked((int)immediateBytes));
            else wait = ThreadPool.RegisterWaitForSingleObject(signal, (_, _) => Complete(), null, Timeout.Infinite, true);
            cancellation = token.Register(() => CancelIoEx(nativeHandle, overlapped));
            int count = await completion.Task.WaitAsync(token);
            if (rawWrite == true)
            {
                if (count != input.Length) throw new IOException("AAP raw-SDU 写入未完整完成。");
                return Array.Empty<byte>();
            }
            if (count < 0 || count > capacity) throw new IOException("驱动返回的数据超过输出缓冲区容量。");
            byte[] result = new byte[count];
            if (count != 0) Marshal.Copy(outBuffer, result, 0, count);
            return result;
        }
        finally
        {
            if (!submitted || completion.Task.IsCompleted) Cleanup();
            else
            {
                CancelIoEx(nativeHandle, overlapped);
                // Never free an OVERLAPPED or its buffers while a kernel transfer is still pending.
                _ = completion.Task.ContinueWith(t => { _ = t.Exception; Cleanup(); }, CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
    }
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool DeviceIoControl(IntPtr handle, uint code,
        IntPtr input, int inputBytes, IntPtr output, int outputBytes, out uint returned, IntPtr overlapped);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetOverlappedResult(IntPtr handle, IntPtr overlapped, out uint bytes, bool wait);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CancelIoEx(IntPtr handle, IntPtr overlapped);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool ReadFile(IntPtr handle, IntPtr buffer, int size, out uint bytes, IntPtr overlapped);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool WriteFile(IntPtr handle, IntPtr buffer, int size, out uint bytes, IntPtr overlapped);
}
