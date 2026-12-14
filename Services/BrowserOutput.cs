using System.Runtime.InteropServices;
using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace PodBridge.Services;

// Audio session enumeration uses the Windows SDK audiopolicy.h layout.
// The optional per-app route is isolated here so unsupported Windows builds can skip it.
public static class BrowserOutput
{
    [ComImport, Guid("77aa99a0-1bd6-484f-8bc7-2c654c9a9b6f"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISessions
    {
        void Reserved0(); void Reserved1();
        [PreserveSig] int GetSessionEnumerator(out IListSessions list);
    }
    [ComImport, Guid("e2f5bb11-0570-40ca-acdd-3aa01277dee8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IListSessions
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int GetSession(int index, [MarshalAs(UnmanagedType.IUnknown)] out object session);
    }
    [ComImport, Guid("bfb7ff88-7239-4fc9-8fa2-07c950be9c6d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISession
    {
        [PreserveSig] int GetState(out int state);
        void Slot1(); void Slot2(); void Slot3(); void Slot4(); void Slot5(); void Slot6();
        void Slot7(); void Slot8(); void Slot9(); void Slot10();
        [PreserveSig] int GetProcessId(out uint id);
    }
    public sealed record Browser(uint Pid, string Name, long Started);
    public static bool Supported(string name) => name is "chrome" or "msedge" or "firefox" or "brave" or "vivaldi" or "opera"
        or "applemusic" or "cloudmusic" or "qqmusic" or "bilibili" or "potplayermini" or "potplayermini64";
    private static Browser? Identify(uint pid)
    {
        if (pid == 0 || pid > int.MaxValue) return null;
        try
        {
            using var process = Process.GetProcessById((int)pid);
            var name = process.ProcessName.ToLowerInvariant();
            if (!Supported(name)) return null;
            return new(pid, name, process.StartTime.ToUniversalTime().Ticks);
        }
        catch { return null; }
    }
    public static Task<Browser[]> ActiveAsync(string endpoint, bool requireSignal = false)
        => EnumerateAsync(endpoint,requireSignal,null);
    public static async Task<int> ReadableMetersAsync(string endpoint)
    {
        int samples=0;
        await EnumerateAsync(endpoint,false,()=>samples++);
        return samples;
    }
    private static Task<Browser[]> EnumerateAsync(string endpoint,bool requireSignal,Action? meterRead) => CoreAudioNative.RunAsync(() =>
    {
        CoreAudioNative.IMMDevice? device = null;
        object? sessions = null; IListSessions? list = null;
        var browsers = new HashSet<Browser>();
        try
        {
            device = CoreAudioNative.OpenActiveRender(endpoint);
            sessions = CoreAudioNative.Activate(device,typeof(ISessions).GUID);
            CoreAudioNative.Check(((ISessions)sessions).GetSessionEnumerator(out list));
            CoreAudioNative.Check(list.GetCount(out int n));
            for (int i=0; i<n; i++)
            {
                if(list.GetSession(i,out var raw)<0) continue;
                try
                {
                    if(meterRead!=null && raw is AudioEndpointControl.IAudioMeterInformation testMeter && testMeter.GetPeakValue(out _)>=0) meterRead();
                    var item=(ISession)raw;
                    if (item.GetState(out var state)>=0 && state==1 && item.GetProcessId(out var id)>=0 && Identify(id) is { } browser)
                    {
                        if (requireSignal && (raw is not AudioEndpointControl.IAudioMeterInformation meter
                            || meter.GetPeakValue(out float peak)<0 || peak<=0.0001f)) continue;
                        browsers.Add(browser);
                    }
                }
                finally { CoreAudioNative.Release(raw); }
            }
            return browsers.ToArray();
        }
        finally { CoreAudioNative.Release(list); CoreAudioNative.Release(sessions); CoreAudioNative.Release(device); }
    });

    // Windows.Media.Internal.AudioPolicyConfig, IInspectable + 19 methods.
    // ABI reference: https://github.com/File-New-Project/EarTrumpet/tree/master/EarTrumpet/Interop/MMDeviceAPI
    [DllImport("combase.dll")] private static extern int RoGetActivationFactory(IntPtr name, ref Guid iid, out IntPtr factory);
    [DllImport("combase.dll", CharSet=CharSet.Unicode, ExactSpelling=true)] private static extern int WindowsCreateString(string value, uint length, out IntPtr handle);
    [DllImport("combase.dll")] private static extern int WindowsDeleteString(IntPtr handle);
    [DllImport("combase.dll")] private static extern IntPtr WindowsGetStringRawBuffer(IntPtr handle, out uint length);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int ReadRoute(IntPtr factory, uint pid, int flow, int role, out IntPtr handle);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int WriteRoute(IntPtr factory, uint pid, int flow, int role, IntPtr handle);
    private static IntPtr HString(string value)
    {
        CoreAudioNative.Check(WindowsCreateString(value,(uint)value.Length,out var h));
        return h;
    }
    private static T Policy<T>(Func<IntPtr,T> action)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10,0,22000)) throw new PlatformNotSupportedException();
        var iid = new Guid("ab3d4648-e242-459f-b02f-541c70306324");
        var name = HString("Windows.Media.Internal.AudioPolicyConfig");
        IntPtr policy = IntPtr.Zero;
        try
        {
            CoreAudioNative.Check(RoGetActivationFactory(name, ref iid, out policy));
            return action(policy);
        }
        finally { if(policy!=IntPtr.Zero) Marshal.Release(policy); WindowsDeleteString(name); }
    }
    private static T Method<T>(IntPtr obj,int index) where T: Delegate
        => Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(obj),index*IntPtr.Size));
    private static string Read(IntPtr obj, Browser browser, int role)
    {
        if (Identify(browser.Pid)!=browser) throw new InvalidOperationException();
        int hr=Method<ReadRoute>(obj,26)(obj,browser.Pid,0,role,out var h);
        try
        {
            if(hr==unchecked((int)0x80070490)) return "";
            CoreAudioNative.Check(hr);
            if(h==IntPtr.Zero) return "";
            var address=WindowsGetStringRawBuffer(h,out uint n);
            return Marshal.PtrToStringUni(address,(int)n) ?? "";
        }
        finally { if(h!=IntPtr.Zero) WindowsDeleteString(h); }
    }
    public static Task<bool> FollowsDefaultAsync(Browser browser) => CoreAudioNative.RunAsync(() =>
        Policy(obj=>Read(obj,browser,0)=="" && Read(obj,browser,1)==""));

    private static void Write(IntPtr obj, Browser browser, int role, string target)
    {
        if (Identify(browser.Pid)!=browser) throw new InvalidOperationException();
        var h = target.Length==0 ? IntPtr.Zero : HString(target);
        try { CoreAudioNative.Check(Method<WriteRoute>(obj,25)(obj,browser.Pid,0,role,h)); }
        finally { if (h!=IntPtr.Zero) WindowsDeleteString(h); }
    }
    public static bool CanRefresh(bool stillDefault, bool silent, bool oldSignal, bool unpinned,
        int activeBrowsers, bool alreadyTried) =>
        stillDefault && silent && oldSignal && unpinned && activeBrowsers==1 && !alreadyTried;

    private sealed record Pending(Browser Player,string Target);
    private static readonly object Gate = new();
    private static string Journal => Path.Combine(SettingsStore.DataDirectory,"media-handoff.json");
    public static bool OwnsRoute(Browser expected, Browser? running, string desired, string actual)
        => running==expected && Supported(expected.Name) && !string.IsNullOrEmpty(desired)
            && string.Equals(desired,actual,StringComparison.OrdinalIgnoreCase);

    private static bool Rollback(IntPtr obj,Pending change)
    {
        var player=change.Player;
        if (Identify(player.Pid)!=player) return false;
        foreach(int role in new[]{1,0})
        {
            var actual=Read(obj,player,role);
            if (OwnsRoute(player,Identify(player.Pid),change.Target,actual)) Write(obj,player,role,"");
        }
        if (Enumerable.Range(0,2).Any(role=>OwnsRoute(player,player,change.Target,Read(obj,player,role)))) return false;
        File.Delete(Journal);
        return true;
    }
    public static Task<string> RecoverAsync() => CoreAudioNative.RunAsync(() =>
    {
        lock (Gate)
        {
            if(!File.Exists(Journal)) return "none";
            if(new FileInfo(Journal).Length>4096) return "invalid";
            var pending=JsonSerializer.Deserialize<Pending>(File.ReadAllBytes(Journal));
            if(pending==null || pending.Player==null || !Supported(pending.Player.Name)
                || pending.Target==null || !pending.Target.StartsWith(@"\\?\SWD#MMDEVAPI#{0.0.0.",StringComparison.OrdinalIgnoreCase)) return "invalid";
            if(Identify(pending.Player.Pid)!=pending.Player)
            {
                // Never use a recycled pid to edit another app's setting.
                File.Delete(Journal);
                return "expired-process";
            }
            return Policy(obj=>Rollback(obj,pending)) ? "restored" : "pending";
        }
    });

    public static Task<bool> RefreshAsync(Browser browser, string id, CancellationToken token)
        => CoreAudioNative.RunAsync(() =>
    {
        lock (Gate)
        {
            if (File.Exists(Journal)) return false;
            return Policy(obj =>
            {
                string target = @"\\?\SWD#MMDEVAPI#" + id + "#{e6327cad-dcec-4949-ae8a-991e976a79d2}";
                var change=new Pending(browser,target);
                CoreAudioNative.IMMDeviceEnumerator? enumerator=null;
                try
                {
                    enumerator=CoreAudioNative.CreateEnumerator();
                    foreach(var role in new[]{0,1})
                    {
                        CoreAudioNative.Check(enumerator.GetDefaultAudioEndpoint(0,role,out var device));
                        try
                        {
                            CoreAudioNative.Check(device.GetId(out var actual));
                            if (actual!=id) return false;
                        }
                        finally { CoreAudioNative.Release(device); }
                    }
                    token.ThrowIfCancellationRequested();
                    if (Read(obj,browser,0)!="" || Read(obj,browser,1)!="") return false;
                    Directory.CreateDirectory(SettingsStore.DataDirectory);
                    File.WriteAllBytes(Journal+".tmp",JsonSerializer.SerializeToUtf8Bytes(change));
                    File.Move(Journal+".tmp",Journal);
                    bool restored;
                    try
                    {
                        token.ThrowIfCancellationRequested();
                        Write(obj,browser,1,target);
                        if (Read(obj,browser,0)=="") Write(obj,browser,0,target);
                        token.WaitHandle.WaitOne(550);
                    }
                    finally { restored=Rollback(obj,change); }
                    return restored;
                }
                finally { CoreAudioNative.Release(enumerator); }
            });
        }
    });
}
