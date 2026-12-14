using System.Runtime.InteropServices;

namespace PodBridge.Services;

public static class SessionLock
{
    // WTSINFOEXW Level 1, Windows x64. Read just the header, never user or station names.
    [DllImport("wtsapi32.dll",EntryPoint="WTSQuerySessionInformationW")]
    private static extern bool Query(IntPtr server,int session,int info,out IntPtr data,out int bytes);
    [DllImport("wtsapi32.dll")] private static extern void WTSFreeMemory(IntPtr data);
    public static bool? Read()
    {
        if(!Query(IntPtr.Zero,-1,25,out var data,out int bytes)) return null;
        try
        {
            if(bytes<20 || Marshal.ReadInt32(data)!=1) return null;
            return Marshal.ReadInt32(data,16) switch { 0=>true, 1=>false, _=>null };
        }
        finally { WTSFreeMemory(data); }
    }
}
