using System.Runtime.InteropServices;
using PodBridge.Services.BluetoothKs;

namespace PodBridge.Services;

public sealed record BluetoothAudioEndpoint(string Id, string FilterId, bool Active);
public sealed record ReconnectRequestResult(int MatchedFilters, int AcceptedFilters, string[] Errors);

/// <summary>Windows Bluetooth audio reconnect request; never toggles profile drivers or pairing.</summary>
public static class BluetoothAudioReconnect
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    public static Task<IReadOnlyList<BluetoothAudioEndpoint>> EnumerateAsync(string container) => Run(() =>
    {
        var target = Target(container);
        IMMDeviceEnumerator? enumerator = null;
        try { enumerator = Create(); return (IReadOnlyList<BluetoothAudioEndpoint>)Enumerate(enumerator, target); }
        finally { Release(enumerator); }
    });
    public static Task<ReconnectRequestResult> RequestAsync(string container, bool connect = true, CancellationToken cancellationToken = default) => Run(() =>
    {
        var target = Target(container);
        IMMDeviceEnumerator? enumerator = null;
        try
        {
            enumerator = Create();
            var filters = Enumerate(enumerator, target).Select(e => e.FilterId).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            int accepted = 0; var errors = new List<string>();
            foreach (string filter in filters)
            {
                cancellationToken.ThrowIfCancellationRequested();
                IMMDevice? device = null; object? instance = null;
                try
                {
                    enumerator.GetDevice(filter, out device);
                    var iid = ComIds.KsControlIid; device.Activate(ref iid, ComIds.ClsCtxAll, IntPtr.Zero, out instance);
                    var property = new KsProperty { Set = KsBluetoothAudio.PropertySet,
                        Id = connect ? KsBluetoothAudio.OneShotReconnect : KsBluetoothAudio.OneShotDisconnect, Flags = KsBluetoothAudio.KsPropertyTypeGet };
                    cancellationToken.ThrowIfCancellationRequested();
                    int hr = ((IKsControl)instance).KsProperty(ref property, (uint)Marshal.SizeOf<KsProperty>(), IntPtr.Zero, 0, out _);
                    if (hr >= 0) accepted++; else errors.Add($"0x{hr:X8}");
                }
                catch (COMException ex) { errors.Add($"0x{ex.HResult:X8}"); }
                finally { Release(instance); Release(device); }
            }
            return new ReconnectRequestResult(filters.Length, accepted, errors.ToArray());
        }
        finally { Release(enumerator); }
    }, cancellationToken);
    private static Guid Target(string container) => Guid.TryParse(container, out Guid id) && id != Guid.Empty ? id : throw new ArgumentException("缺少有效的耳机容器标识。");
    private static IMMDeviceEnumerator Create() => (IMMDeviceEnumerator)Activator.CreateInstance(Type.GetTypeFromCLSID(ComIds.MMDeviceEnumeratorClsid, true)!)!;
    private static List<BluetoothAudioEndpoint> Enumerate(IMMDeviceEnumerator enumerator, Guid target)
    {
        IMMDeviceCollection? collection = null;
        var result = new List<BluetoothAudioEndpoint>();
        try
        {
            enumerator.EnumAudioEndpoints(EDataFlow.Render, DeviceState.Active | DeviceState.Unplugged, out collection);
            collection.GetCount(out uint count);
            for (uint i = 0; i < count; i++)
            {
                IMMDevice? endpoint = null; IPropertyStore? store = null; object? topology = null; IConnector? connector = null;
                try
                {
                    collection.Item(i, out endpoint); endpoint.OpenPropertyStore(ComIds.StgmRead, out store);
                    var key = PropertyKeys.DeviceContainerId; store.GetValue(ref key, out var value);
                    Guid? container;
                    try { container = value.AsGuid(); }
                    finally { NativeMethods.PropVariantClear(ref value); }
                    if (container != target) continue;
                    var iid = ComIds.DeviceTopologyIid; endpoint.Activate(ref iid, ComIds.ClsCtxAll, IntPtr.Zero, out topology);
                    ((IDeviceTopology)topology).GetConnectorCount(out uint connectors);
                    if (connectors == 0) continue;
                    ((IDeviceTopology)topology).GetConnector(0, out connector);
                    connector.GetDeviceIdConnectedTo(out string filter);
                    if (!filter.Contains(@"\\?\bthenum", StringComparison.OrdinalIgnoreCase)
                        && !filter.Contains(@"\\?\bthhfenum", StringComparison.OrdinalIgnoreCase)) continue;
                    endpoint.GetId(out string id); endpoint.GetState(out DeviceState state);
                    result.Add(new(id, filter, state == DeviceState.Active));
                }
                catch (COMException) { /* A disappearing endpoint must not change our target. */ }
                finally { Release(connector); Release(topology); Release(store); Release(endpoint); }
            }
        }
        finally { Release(collection); }
        return result;
    }
    private static Task<T> Run<T>(Func<T> action, CancellationToken cancellationToken = default) => Task.Run(async () =>
    {
        if (!await Gate.WaitAsync(TimeSpan.FromSeconds(3), cancellationToken)) throw new InvalidOperationException("上一个蓝牙音频操作仍在进行。");
        int hr = CoInitializeEx(IntPtr.Zero, 0);
        try { cancellationToken.ThrowIfCancellationRequested(); if (hr < 0) Marshal.ThrowExceptionForHR(hr); return action(); }
        finally { if (hr >= 0) CoUninitialize(); Gate.Release(); }
    });
    private static void Release(object? value) { if (value is not null && Marshal.IsComObject(value)) Marshal.ReleaseComObject(value); }
    [DllImport("ole32.dll")] private static extern int CoInitializeEx(IntPtr reserved, uint flags);
    [DllImport("ole32.dll")] private static extern void CoUninitialize();
}
