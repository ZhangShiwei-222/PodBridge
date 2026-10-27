function Get-PodBridgeCodeIntegrity {
    if(-not ('PodBridgeCodeIntegrityQuery' -as [type])){
        Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class PodBridgeCodeIntegrityQuery {
    [StructLayout(LayoutKind.Sequential)] public struct Info { public uint Length; public uint Options; }
    [DllImport("ntdll.dll")] private static extern int NtQuerySystemInformation(int informationClass, ref Info information, uint informationLength, out uint returnLength);
    public static uint Read() {
        var info = new Info { Length = 8 }; uint returned;
        int status = NtQuerySystemInformation(103, ref info, 8, out returned);
        if(status < 0 || returned != 8) throw new InvalidOperationException("CodeIntegrity runtime query failed: " + status.ToString("X8"));
        return info.Options;
    }
}
'@
    }
    $pbOptions=[PodBridgeCodeIntegrityQuery]::Read()
    [pscustomobject]@{options=$pbOptions;testSigningActive=(($pbOptions -band 0x02) -ne 0);hvciEnabled=(($pbOptions -band 0x400) -ne 0)}
}
