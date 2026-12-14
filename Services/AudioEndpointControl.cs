using System.Runtime.InteropServices;

namespace PodBridge.Services;

public sealed record EndpointVolumeSnapshot(string EndpointId, int VolumePercent, bool Muted);

/// <summary>Explicit active render endpoint only. Never silently targets the system default.</summary>
public static class AudioEndpointControl
{
    public static async Task<string?> FindPreferredRenderEndpointAsync(string containerId)
    {
        // Classic stereo and hands-free can both be active. Prefer the unique
        // BTHENUM stereo path from the exact selected device's topology.
        var endpoints = await BluetoothAudioReconnect.EnumerateAsync(containerId);
        var stereo = endpoints.Where(e => e.Active && e.FilterId.Contains(@"\\?\bthenum", StringComparison.OrdinalIgnoreCase)).ToArray();
        return stereo.Length == 1 ? stereo[0].Id : await FindRenderEndpointAsync(containerId);
    }
    [ComImport, Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioMeterInformation
    {
        [PreserveSig] int GetPeakValue(out float peak);
    }
    // Read only an instantaneous output level. No microphone, capture stream or audio data.
    public static Task<bool> HasSignalAsync(string id) => CoreAudioNative.RunAsync(() =>
    {
        CoreAudioNative.IMMDevice? device = null;
        object? meter = null;
        try
        {
            device = CoreAudioNative.OpenActiveRender(id);
            meter = CoreAudioNative.Activate(device, typeof(IAudioMeterInformation).GUID);
            CoreAudioNative.Check(((IAudioMeterInformation)meter).GetPeakValue(out float peak));
            return peak > 0.0001f;
        }
        finally { CoreAudioNative.Release(meter); CoreAudioNative.Release(device); }
    });

    public static Task<EndpointVolumeSnapshot> ReadAsync(string endpointId) => CoreAudioNative.RunAsync(() =>
        WithVolume(endpointId, volume =>
        {
            CoreAudioNative.Check(volume.GetMasterVolumeLevelScalar(out float scalar));
            CoreAudioNative.Check(volume.GetMute(out bool muted));
            return new EndpointVolumeSnapshot(endpointId, (int)Math.Round(scalar * 100), muted);
        }));

    public static Task SetVolumeAsync(string endpointId, int percent)
    {
        if (percent is < 0 or > 100) throw new ArgumentOutOfRangeException(nameof(percent));
        return CoreAudioNative.RunAsync(() => WithVolume(endpointId, volume =>
        {
            Guid context = CoreAudioNative.EventContext;
            CoreAudioNative.Check(volume.SetMasterVolumeLevelScalar(percent / 100f, ref context));
            return true;
        }));
    }
    public static Task SetMuteAsync(string endpointId, bool muted) => CoreAudioNative.RunAsync(() =>
        WithVolume(endpointId, volume =>
        {
            Guid context = CoreAudioNative.EventContext;
            CoreAudioNative.Check(volume.SetMute(muted, ref context));
            return true;
        }));

    public static Task<string?> FindRenderEndpointAsync(string containerId)
    {
        if (!Guid.TryParse(containerId, out Guid target) || target == Guid.Empty)
            throw new ArgumentException("需要有效的耳机设备容器。", nameof(containerId));
        return CoreAudioNative.RunAsync(() =>
        {
            CoreAudioNative.IMMDeviceEnumerator? enumerator = null;
            CoreAudioNative.IMMDeviceCollection? collection = null;
            try
            {
                enumerator = CoreAudioNative.CreateEnumerator();
                CoreAudioNative.Check(enumerator.EnumAudioEndpoints(0, 1, out collection));
                CoreAudioNative.Check(collection.GetCount(out uint count));
                var matches = new List<string>();
                for (uint i = 0; i < count; i++)
                {
                    CoreAudioNative.IMMDevice? device = null;
                    try
                    {
                        CoreAudioNative.Check(collection.Item(i, out device));
                        if (CoreAudioNative.ContainerId(device) == target)
                        {
                            CoreAudioNative.Check(device.GetId(out string id));
                            matches.Add(id);
                        }
                    }
                    finally { CoreAudioNative.Release(device); }
                }
                // Do not guess between stereo and hands-free endpoints for the same device.
                return matches.Count == 1 ? matches[0] : null;
            }
            finally { CoreAudioNative.Release(collection); CoreAudioNative.Release(enumerator); }
        });
    }
    private static T WithVolume<T>(string id, Func<CoreAudioNative.IAudioEndpointVolume, T> action)
    {
        CoreAudioNative.IMMDevice? device = null;
        object? volume = null;
        try
        {
            device = CoreAudioNative.OpenActiveRender(id);
            volume = CoreAudioNative.Activate(device, typeof(CoreAudioNative.IAudioEndpointVolume).GUID);
            return action((CoreAudioNative.IAudioEndpointVolume)volume);
        }
        finally { CoreAudioNative.Release(volume); CoreAudioNative.Release(device); }
    }
}

// COM interfaces follow Windows SDK native vtable ordering. All RCWs live and are released
// within their owning worker thread/apartment. References: Microsoft Core Audio documentation.
internal static class CoreAudioNative
{
    internal static readonly Guid EventContext = new("638f6ba0-9b98-40a9-a994-81721cb12d93");
    internal static Task<T> RunAsync<T>(Func<T> action) => Task.Run(() =>
    {
        Check(CoInitializeEx(IntPtr.Zero, 0));
        try { return action(); } finally { CoUninitialize(); }
    });
    internal static void Check(int hr) { if (hr < 0) Marshal.ThrowExceptionForHR(hr); }
    internal static void Release(object? value) { if (value is not null && Marshal.IsComObject(value)) Marshal.ReleaseComObject(value); }
    internal static object Activate(IMMDevice device, Guid iid)
    {
        Check(device.Activate(ref iid, 23, IntPtr.Zero, out IntPtr pointer));
        try { return Marshal.GetObjectForIUnknown(pointer); } finally { Marshal.Release(pointer); }
    }
    internal static IMMDevice OpenActiveRender(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) throw new ArgumentException("需要明确指定音频输出设备。", nameof(id));
        IMMDeviceEnumerator? enumerator = null; IMMDeviceCollection? collection = null;
        try
        {
            enumerator = CreateEnumerator();
            Check(enumerator.EnumAudioEndpoints(0, 1, out collection));
            Check(collection.GetCount(out uint count));
            for (uint i = 0; i < count; i++)
            {
                IMMDevice? device = null;
                try
                {
                    Check(collection.Item(i, out device)); Check(device.GetId(out string current));
                    if (!string.Equals(current, id, StringComparison.OrdinalIgnoreCase)) continue;
                    Check(device.GetState(out uint state));
                    if (state != 1) break;
                    var result = device; device = null; return result;
                }
                finally { Release(device); }
            }
            throw new InvalidOperationException("指定的音频输出不可用；未改动其他设备。");
        }
        finally { Release(collection); Release(enumerator); }
    }
    internal static Guid? ContainerId(IMMDevice device)
    {
        IPropertyStore? store = null; PropVariant value = default;
        try
        {
            Check(device.OpenPropertyStore(0, out store));
            var key = new PropertyKey { Format = new Guid("8c7ed206-3f8a-4827-b3ab-ae9e1faefc6c"), Id = 2 };
            Check(store.GetValue(ref key, out value));
            if (value.Type == 72 && value.Pointer != IntPtr.Zero) return Marshal.PtrToStructure<Guid>(value.Pointer);
            if (value.Type == 31 && Guid.TryParse(Marshal.PtrToStringUni(value.Pointer), out Guid parsed)) return parsed;
            return null;
        }
        finally { PropVariantClear(ref value); Release(store); }
    }
    [DllImport("ole32.dll")] internal static extern int CoInitializeEx(IntPtr reserved, uint flags);
    [DllImport("ole32.dll")] internal static extern void CoUninitialize();
    [DllImport("ole32.dll")] private static extern int PropVariantClear(ref PropVariant value);
    [StructLayout(LayoutKind.Sequential)] internal struct PropertyKey { public Guid Format; public uint Id; }
    [StructLayout(LayoutKind.Explicit, Size = 24)] internal struct PropVariant
    { [FieldOffset(0)] public ushort Type; [FieldOffset(8)] public IntPtr Pointer; }
    // All audio paths activate an untyped RCW, then query the interface.
    // Mixing an imported coclass constructor with Activator on the same
    // MTA singleton identity can return an existing __ComObject that cannot
    // be cast to the managed coclass, despite supporting the correct IID.
    internal static object CreateEnumeratorObject() => Activator.CreateInstance(
        Type.GetTypeFromCLSID(new Guid("bcde0395-e52f-467c-8e3d-c4579291692e"), true)!)!;
    internal static IMMDeviceEnumerator CreateEnumerator() => (IMMDeviceEnumerator)CreateEnumeratorObject();
    [ComImport, Guid("a95664d2-9614-4f35-a746-de8db63617e6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int flow, uint mask, out IMMDeviceCollection devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int flow, int role, out IMMDevice device);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
        [PreserveSig] int RegisterEndpointNotificationCallback(IntPtr callback);
        [PreserveSig] int UnregisterEndpointNotificationCallback(IntPtr callback);
    }
    [ComImport, Guid("0bd7a1be-7a1a-44db-8397-cc5392387b5e"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMMDeviceCollection
    { [PreserveSig] int GetCount(out uint count); [PreserveSig] int Item(uint index, out IMMDevice device); }
    [ComImport, Guid("d666063f-1587-4e43-81f1-b948e807363f"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, uint context, IntPtr parameters, out IntPtr instance);
        [PreserveSig] int OpenPropertyStore(uint access, out IPropertyStore properties);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetState(out uint state);
    }
    [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out PropertyKey key);
        [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
        [PreserveSig] int SetValue(ref PropertyKey key, ref PropVariant value);
        [PreserveSig] int Commit();
    }
    [ComImport, Guid("5cdf2c82-841e-4546-9722-0cf74078229a"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioEndpointVolume
    {
        [PreserveSig] int RegisterControlChangeNotify(IntPtr callback);
        [PreserveSig] int UnregisterControlChangeNotify(IntPtr callback);
        [PreserveSig] int GetChannelCount(out uint channels);
        [PreserveSig] int SetMasterVolumeLevel(float decibels, ref Guid context);
        [PreserveSig] int SetMasterVolumeLevelScalar(float scalar, ref Guid context);
        [PreserveSig] int GetMasterVolumeLevel(out float decibels);
        [PreserveSig] int GetMasterVolumeLevelScalar(out float scalar);
        [PreserveSig] int SetChannelVolumeLevel(uint channel, float decibels, ref Guid context);
        [PreserveSig] int SetChannelVolumeLevelScalar(uint channel, float scalar, ref Guid context);
        [PreserveSig] int GetChannelVolumeLevel(uint channel, out float decibels);
        [PreserveSig] int GetChannelVolumeLevelScalar(uint channel, out float scalar);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool muted, ref Guid context);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool muted);
        [PreserveSig] int GetVolumeStepInfo(out uint step, out uint count);
        [PreserveSig] int VolumeStepUp(ref Guid context);
        [PreserveSig] int VolumeStepDown(ref Guid context);
        [PreserveSig] int QueryHardwareSupport(out uint mask);
        [PreserveSig] int GetVolumeRange(out float minimum, out float maximum, out float increment);
    }
}
