[CmdletBinding()]
param(
    [ValidateSet('Preflight','Install','Restore')][string]$Mode='Preflight',
    [switch]$ReleaseAirPodsAudio,
    [string]$PackagePath='',
    [string]$StatePath=''
)
$ErrorActionPreference='Stop'
if(!$PackagePath){$PackagePath=Join-Path $PSScriptRoot 'winusb-package'}
if(!$StatePath){$StatePath=Join-Path $PSScriptRoot 'state\bluetooth-transport-state.json'}
$pbInstance='USB\VID_8087&PID_0026\5&1AD26142&0&14'
$pbHardware='USB\VID_8087&PID_0026'
$pbOriginalInf='oem111.inf'
$pbInterfaceGuid='{B9235EF6-1A43-4777-BC60-60F637E365FD}'
$pbAudioChild='BTHENUM\{0000110B-0000-1000-8000-00805F9B34FB}_VID&0001004C_PID&200F\7&90018EE&0&9C648B93C784_C00000000'
$pbInfPath=Join-Path $PackagePath 'PodBridgeKeyUsb.inf'
$pbCatPath=Join-Path $PackagePath 'PodBridgeKeyUsb.cat'
$pbStateDirectory=Split-Path -Parent ([IO.Path]::GetFullPath($StatePath))
$pbAdmin=([Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)

function Get-TargetProperty([string]$Key){
    (Get-PnpDeviceProperty -InstanceId $pbInstance -KeyName $Key -ErrorAction SilentlyContinue).Data
}
function Get-CurrentTarget {
    $pbMatches=@(Get-PnpDevice -PresentOnly | Where-Object {$_.InstanceId -like ($pbHardware+'\*')})
    if($pbMatches.Count -ne 1 -or $pbMatches[0].InstanceId -ine $pbInstance){throw 'Exactly the reviewed single Intel USB radio must be present. No device was selected by proximity or friendly name.'}
    $pbIds=@(Get-TargetProperty 'DEVPKEY_Device_HardwareIds')
    if($pbIds -notcontains $pbHardware){throw 'Reviewed hardware ID is absent from the exact instance.'}
    [pscustomobject]@{
        instanceId=$pbMatches[0].InstanceId
        name=$pbMatches[0].FriendlyName
        status=$pbMatches[0].Status.ToString()
        service=[string](Get-TargetProperty 'DEVPKEY_Device_Service')
        inf=[string](Get-TargetProperty 'DEVPKEY_Device_DriverInfPath')
        lowerFilters=@(Get-TargetProperty 'DEVPKEY_Device_LowerFilters' | Where-Object {$_})
        problemCode=Get-TargetProperty 'DEVPKEY_Device_ProblemCode'
        hardwareIds=$pbIds
    }
}
function Save-State($Record){
    New-Item -ItemType Directory -Path $pbStateDirectory -Force | Out-Null
    $pbTemp=$StatePath+'.tmp'
    $Record | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $pbTemp -Encoding UTF8
    Move-Item -LiteralPath $pbTemp -Destination $StatePath -Force
}
function Assert-TemporaryInf([string]$InfName){
    if($InfName -notmatch '^oem\d+\.inf$' -or $InfName -ieq $pbOriginalInf){throw 'Temporary OEM INF identity is invalid.'}
    $pbStagedInf=Join-Path "$env:WINDIR\INF" $InfName
    $pbStagedText=Get-Content -LiteralPath $pbStagedInf -Raw
    if($pbStagedText -notmatch '(?im)^ProviderName="PodBridge local HCI transport"\s*$' -or $pbStagedText -notmatch '(?im)^%DeviceDescription%=KeyUsb_Install,USB\\VID_8087&PID_0026\s*$' -or $pbStagedText -notmatch [regex]::Escape($pbInterfaceGuid)){
        throw 'OEM INF content does not identify the reviewed PodBridge WinUSB metadata package.'
    }
}
function Get-ExactAudioChild {
    # PresentOnly is intentional: an old, non-present devnode is not proof that audio recovered.
    $pbNodes=@(Get-PnpDevice -InstanceId $pbAudioChild -PresentOnly -ErrorAction SilentlyContinue)
    if($pbNodes.Count -eq 0){return $null}
    if($pbNodes.Count -ne 1 -or $pbNodes[0].InstanceId -ine $pbAudioChild){throw 'AirPods A2DP child identity is ambiguous.'}
    $pbProblem=(Get-PnpDeviceProperty -InstanceId $pbAudioChild -KeyName DEVPKEY_Device_ProblemCode -ErrorAction Stop).Data
    [pscustomobject]@{instanceId=$pbNodes[0].InstanceId;present=$true;status=$pbNodes[0].Status.ToString();problemCode=$pbProblem}
}
function Wait-AudioChild([ValidateSet('Present','Disabled','Enabled')][string]$Expected,[int]$Seconds=10){
    $pbDeadline=[DateTime]::UtcNow.AddSeconds($Seconds)
    do{
        $pbNode=Get-ExactAudioChild
        if($pbNode){
            if($Expected -eq 'Present'){return $pbNode}
            if($Expected -eq 'Disabled' -and $pbNode.problemCode -eq 22){return $pbNode}
            if($Expected -eq 'Enabled' -and $pbNode.problemCode -eq 0 -and $pbNode.status -eq 'OK'){return $pbNode}
        }
        Start-Sleep -Milliseconds 350
    }while([DateTime]::UtcNow -lt $pbDeadline)
    throw ('Exact AirPods A2DP child did not become '+$Expected+' within '+$Seconds+' seconds. No ghost device was treated as successful recovery.')
}
function Release-ExactAudioChild($Record){
    if(!$ReleaseAirPodsAudio){return}
    $pbBefore=Get-ExactAudioChild
    $Record.audioChild=[pscustomobject]@{instanceId=$pbAudioChild;before=$pbBefore;wasEnabled=$false;disableAttempted=$false;disabledByThisRun=$false;afterDisable=$null;enableAttempted=$false;afterRestore=$null;restored=$false;restoreError=$null}
    Save-State $Record
    if(!$pbBefore){return}
    if($pbBefore.problemCode -eq 22){return}
    if($pbBefore.problemCode -ne 0 -or $pbBefore.status -ne 'OK'){throw 'Exact AirPods A2DP child was not healthy or intentionally disabled; audio quiescence stopped without changes.'}
    $Record.audioChild.wasEnabled=$true
    $Record.audioChild.disableAttempted=$true
    Save-State $Record
    Disable-PnpDevice -InstanceId $pbAudioChild -Confirm:$false -ErrorAction Stop | Out-Null
    $Record.audioChild.afterDisable=Wait-AudioChild 'Disabled' 8
    $Record.audioChild.disabledByThisRun=$true
    Save-State $Record
}
function Restore-ExactAudioChild($Record){
    if(!$Record.audioChild -or !$Record.audioChild.wasEnabled -or !$Record.audioChild.disableAttempted){return}
    if($Record.audioChild.instanceId -ine $pbAudioChild){throw 'Audio recovery record refers to an unexpected child.'}
    $pbRadio=Get-CurrentTarget
    if($pbRadio.service -ine 'BTHUSB' -or $pbRadio.inf -ine $pbOriginalInf -or $pbRadio.status -ne 'OK' -or $pbRadio.problemCode -ne 0){throw 'Audio child will be restored only after the exact original Intel radio is healthy.'}
    try{
        $pbNode=Wait-AudioChild 'Present' 10
        if($pbNode.problemCode -eq 22){
            $Record.audioChild.enableAttempted=$true; Save-State $Record
            Enable-PnpDevice -InstanceId $pbAudioChild -Confirm:$false -ErrorAction Stop | Out-Null
        }elseif($pbNode.problemCode -ne 0 -or $pbNode.status -ne 'OK'){
            throw ('AirPods A2DP child has unexpected problem code '+$pbNode.problemCode+'; no broad reset was attempted.')
        }
        $Record.audioChild.afterRestore=Wait-AudioChild 'Enabled' 10
        $Record.audioChild.restored=$true; $Record.audioChild.restoreError=$null; Save-State $Record
    }catch{
        $Record.audioChild.restoreError=$_.Exception.Message; Save-State $Record
        throw
    }
}
function Get-NativeApi {
    if(-not ('PodBridgeUsbSwap' -as [type])){
        Add-Type -TypeDefinition @'
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
public static class PodBridgeUsbSwap {
    [StructLayout(LayoutKind.Sequential)] struct DevInfo { public uint Size; public Guid ClassGuid; public uint DevInst; public IntPtr Reserved; }
    public sealed class UpdateResult { public bool Success; public bool RebootRequired; public int Error; }
    [DllImport("newdev.dll", CharSet=CharSet.Unicode, SetLastError=true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool UpdateDriverForPlugAndPlayDevicesW(IntPtr parent, string hardwareId, string infPath, uint flags, [MarshalAs(UnmanagedType.Bool)] out bool reboot);
    [DllImport("setupapi.dll", CharSet=CharSet.Unicode, SetLastError=true)]
    static extern IntPtr SetupDiGetClassDevsW(IntPtr classGuid, string enumerator, IntPtr parent, uint flags);
    [DllImport("setupapi.dll", SetLastError=true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool SetupDiEnumDeviceInfo(IntPtr set, uint index, ref DevInfo info);
    [DllImport("setupapi.dll", CharSet=CharSet.Unicode, SetLastError=true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool SetupDiGetDeviceInstanceIdW(IntPtr set, ref DevInfo info, StringBuilder id, uint size, out uint required);
    [DllImport("setupapi.dll", CharSet=CharSet.Unicode, SetLastError=true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool SetupDiSetDeviceRegistryPropertyW(IntPtr set, ref DevInfo info, uint property, byte[] data, uint length);
    [DllImport("setupapi.dll", SetLastError=true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
    public static UpdateResult Update(string hardwareId, string infPath) {
        bool reboot;
        // A non-null output always receives the restart indication. This helper never reboots.
        bool ok=UpdateDriverForPlugAndPlayDevicesW(IntPtr.Zero,hardwareId,infPath,1,out reboot);
        int error=ok ? 0 : Marshal.GetLastWin32Error();
        return new UpdateResult { Success=ok,RebootRequired=reboot,Error=error };
    }
    public static void SetExactLowerFilters(string instanceId, string[] filters) {
        IntPtr set=SetupDiGetClassDevsW(IntPtr.Zero,"USB",IntPtr.Zero,6);
        if(set==new IntPtr(-1)) throw new Win32Exception(Marshal.GetLastWin32Error());
        try {
            for(uint i=0;;i++) {
                var info=new DevInfo { Size=(uint)Marshal.SizeOf(typeof(DevInfo)) };
                if(!SetupDiEnumDeviceInfo(set,i,ref info)) {
                    int error=Marshal.GetLastWin32Error();
                    if(error==259) break;
                    throw new Win32Exception(error);
                }
                var id=new StringBuilder(1024); uint required;
                if(!SetupDiGetDeviceInstanceIdW(set,ref info,id,(uint)id.Capacity,out required)) throw new Win32Exception(Marshal.GetLastWin32Error());
                if(!String.Equals(id.ToString(),instanceId,StringComparison.OrdinalIgnoreCase)) continue;
                byte[] data=filters==null || filters.Length==0 ? null : Encoding.Unicode.GetBytes(String.Join("\0",filters)+"\0\0");
                // SPDRP_LOWERFILTERS is device-local; no class/global filter keys are opened.
                if(!SetupDiSetDeviceRegistryPropertyW(set,ref info,0x12,data,data==null ? 0u : (uint)data.Length)) throw new Win32Exception(Marshal.GetLastWin32Error());
                return;
            }
            throw new InvalidOperationException("Exact USB instance disappeared before filter update.");
        } finally { SetupDiDestroyDeviceInfoList(set); }
    }
}
'@
    }
}
function Wait-TargetService([string]$Service,[string]$Inf=''){
    $pbDeadline=[DateTime]::UtcNow.AddSeconds(18)
    do{
        try{
            $pbTarget=Get-CurrentTarget
            if($pbTarget.service -ieq $Service -and (!$Inf -or $pbTarget.inf -ieq $Inf) -and $pbTarget.status -eq 'OK' -and (!$pbTarget.problemCode -or $pbTarget.problemCode -eq 0)){return $pbTarget}
        }catch{ }
        Start-Sleep -Milliseconds 500
    }while([DateTime]::UtcNow -lt $pbDeadline)
    throw ('Exact radio did not reach healthy '+$Service+' binding without reboot.')
}
function Restore-Core($Record){
    if($Record.instanceId -ine $pbInstance -or $Record.hardwareId -ine $pbHardware -or $Record.before.inf -ine $pbOriginalInf){throw 'Recovery record does not describe the reviewed original Intel binding.'}
    $pbBackupInf=[IO.Path]::GetFullPath([string]$Record.backupInf)
    $pbBackupRoot=[IO.Path]::GetFullPath([string]$Record.backupDirectory).TrimEnd('\')+'\'
    if(!$pbBackupInf.StartsWith($pbBackupRoot,[StringComparison]::OrdinalIgnoreCase) -or !(Test-Path -LiteralPath $pbBackupInf)){throw 'Exported original Intel INF is missing or outside the recorded backup directory.'}
    if((Get-FileHash -LiteralPath $pbBackupInf -Algorithm SHA256).Hash -ne $Record.backupInfSha256){throw 'Exported original Intel INF hash differs from the recovery record.'}
    $pbCurrent=Get-CurrentTarget
    if($pbCurrent.service -notin @('WINUSB','BTHUSB') -or ($pbCurrent.inf -ine $pbOriginalInf -and $pbCurrent.inf -notmatch '^oem\d+\.inf$')){throw 'Unexpected active radio binding; automatic recovery will not replace an unrelated driver.'}
    if($pbCurrent.inf -ine $pbOriginalInf){
        Assert-TemporaryInf $pbCurrent.inf
        if($Record.temporaryInf -and $Record.temporaryInf -ine $pbCurrent.inf){throw 'Current temporary OEM INF differs from the saved installation record.'}
        if(!$Record.temporaryInf){$Record.temporaryInf=$pbCurrent.inf; Save-State $Record}
    }
    Get-NativeApi
    [PodBridgeUsbSwap]::SetExactLowerFilters($pbInstance,[string[]]@($Record.before.lowerFilters))
    $Record.stage='restoring-original'; Save-State $Record
    $pbResult=[PodBridgeUsbSwap]::Update($pbHardware,$pbBackupInf)
    $Record.restoreNativeResult=$pbResult; Save-State $Record
    if(!$pbResult.Success){throw ('Original Intel driver restoration returned Win32 '+$pbResult.Error+'. No reboot performed.')}
    if($pbResult.RebootRequired){throw 'Original Intel restoration reports reboot required. No reboot performed; retain the backup and collect SetupAPI diagnostics.'}
    $pbRestored=Wait-TargetService 'BTHUSB' $pbOriginalInf
    # The original Intel INF appends ibtusb. Reapply the exact prior ordered list after installation.
    [PodBridgeUsbSwap]::SetExactLowerFilters($pbInstance,[string[]]@($Record.before.lowerFilters))
    $pbReadBack=@(Get-TargetProperty 'DEVPKEY_Device_LowerFilters' | Where-Object {$_})
    if(($pbReadBack -join '|') -ine (@($Record.before.lowerFilters) -join '|')){throw 'Original device-local LowerFilters did not restore exactly.'}
    $Record.afterRestore=$pbRestored
    $Record.stage='restored-radio-audio-pending'; Save-State $Record
    Restore-ExactAudioChild $Record
    $Record.stage='restored'; $Record.restoredAt=(Get-Date).ToString('o'); Save-State $Record
    if($Record.temporaryInf -and $Record.temporaryInf -match '^oem\d+\.inf$' -and $Record.temporaryInf -ine $pbOriginalInf){
        Assert-TemporaryInf $Record.temporaryInf
        # The original binding is active before the unused metadata package is deleted. Never /force.
        $pbRemoval=@(& "$env:WINDIR\System32\pnputil.exe" /delete-driver $Record.temporaryInf 2>&1 | ForEach-Object {$_.ToString()})
        $Record.temporaryPackageRemoval=[pscustomobject]@{exitCode=$LASTEXITCODE;output=$pbRemoval}; Save-State $Record
    }
    return $pbRestored
}

$pbCurrent=Get-CurrentTarget
$pbSecureBoot=(Get-ItemProperty -LiteralPath 'HKLM:\SYSTEM\CurrentControlSet\Control\SecureBoot\State' -ErrorAction SilentlyContinue).UEFISecureBootEnabled
$pbInfText=if(Test-Path -LiteralPath $pbInfPath){Get-Content -LiteralPath $pbInfPath -Raw}else{''}
$pbNarrow=([regex]::Matches($pbInfText,'(?im)^%DeviceDescription%=.*$').Count -eq 1) -and ($pbInfText -match '(?im)^%DeviceDescription%=KeyUsb_Install,USB\\VID_8087&PID_0026\s*$')
$pbIncludes=$pbInfText -match '(?im)^Needs=WINUSB.NT\s*$' -and $pbInfText -match '(?im)^Needs=WINUSB.NT.HW\s*$' -and $pbInfText -match '(?im)^Needs=WINUSB.NT.Services\s*$'
$pbNoCustomKernelDirectives=$pbInfText -notmatch '(?im)^\s*(CopyFiles|AddService|AddFilter|DelReg|CoInstallers32|CopyINF)\s*='
$pbInfHash=if($pbInfText){(Get-FileHash -LiteralPath $pbInfPath -Algorithm SHA256).Hash}else{''}
$pbCatSignature=if(Test-Path -LiteralPath $pbCatPath){Get-AuthenticodeSignature -LiteralPath $pbCatPath}else{$null}
$pbInfSigned=$false; $pbVerifyOutput=@()
$pbTool=Join-Path $env:USERPROFILE '.nuget\packages\microsoft.windows.sdk.cpp\10.0.26100.1\c\bin\10.0.26100.0\x64\signtool.exe'
if($pbCatSignature -and $pbCatSignature.Status -eq 'Valid' -and (Test-Path -LiteralPath $pbTool)){
    # Only metadata is locally signed. The installed kernel image remains Microsoft's inbox WinUSB.
    $pbVerifyOutput=@(& $pbTool verify /pa /c $pbCatPath $pbInfPath 2>&1 | ForEach-Object {$_.ToString()})
    $pbInfSigned=$LASTEXITCODE -eq 0
}
$pbExpectedFilters=@($pbCurrent.lowerFilters)
$pbOriginalReady=$pbCurrent.service -ieq 'BTHUSB' -and $pbCurrent.inf -ieq $pbOriginalInf -and $pbCurrent.status -eq 'OK' -and $pbExpectedFilters.Count -eq 1 -and $pbExpectedFilters[0] -ieq 'ibtusb'
$pbReport=[ordered]@{observedAt=(Get-Date).ToString('o');mode=$Mode;readOnly=($Mode -eq 'Preflight');isElevated=$pbAdmin;secureBootEnabled=($pbSecureBoot -eq 1);device=$pbCurrent;releaseAirPodsAudio=[bool]$ReleaseAirPodsAudio;audioChild=if($ReleaseAirPodsAudio){Get-ExactAudioChild}else{$null};exactInfModel=$pbNarrow;inboxWinUsbIncludes=$pbIncludes;noCustomKernelDirectives=$pbNoCustomKernelDirectives;infSha256=$pbInfHash;catalogStatus=if($pbCatSignature){$pbCatSignature.Status.ToString()}else{'Missing'};infCatalogVerified=$pbInfSigned;signatureOutput=$pbVerifyOutput;interfaceGuid=$pbInterfaceGuid;canInstall=($pbAdmin -and $pbOriginalReady -and $pbNarrow -and $pbIncludes -and $pbNoCustomKernelDirectives -and $pbInfSigned);limits='No Bluetooth link key is read or printed. No Secure Boot, HVCI, BCD, class filter or global policy changes. No reboot is initiated. WinUSB availability does not prove Intel firmware readiness or successful AAP/key export.'}
if($Mode -eq 'Preflight'){$pbReport | ConvertTo-Json -Depth 7;return}
if(!$pbAdmin){throw 'A native x64 elevated PowerShell is required. This script does not self-elevate.'}
if(![Environment]::Is64BitProcess){throw 'Use x64 PowerShell for device installation.'}
Get-NativeApi
if($Mode -eq 'Restore'){
    $pbRecord=Get-Content -LiteralPath $StatePath -Raw | ConvertFrom-Json
    Restore-Core $pbRecord | ConvertTo-Json -Depth 5
    return
}
if(!$pbReport.canInstall){$pbReport | ConvertTo-Json -Depth 7;throw 'Install preflight failed. No driver or filter changes were attempted.'}
if(Test-Path -LiteralPath $StatePath){throw 'A previous state record exists. Review/restore it before starting another swap; recovery records are never overwritten.'}
$pbBackup=Join-Path $pbStateDirectory ('original-intel-'+(Get-Date -Format 'yyyyMMdd-HHmmss'))
New-Item -ItemType Directory -Path $pbBackup -Force | Out-Null
$pbExport=@(& "$env:WINDIR\System32\pnputil.exe" /export-driver $pbOriginalInf $pbBackup 2>&1 | ForEach-Object {$_.ToString()})
if($LASTEXITCODE -ne 0){throw 'Original Intel package export failed. No binding/filter changes were attempted.'}
$pbBackupCandidates=@(Get-ChildItem -LiteralPath $pbBackup -Filter '*.inf' -Recurse -File)
if($pbBackupCandidates.Count -ne 1){throw 'Export did not yield one unambiguous original Intel INF. No binding/filter changes were attempted.'}
$pbRecord=[pscustomobject]@{instanceId=$pbInstance;hardwareId=$pbHardware;createdAt=(Get-Date).ToString('o');stage='backup-ready';before=$pbCurrent;audioChild=$null;backupDirectory=$pbBackup;backupInf=$pbBackupCandidates[0].FullName;backupInfSha256=(Get-FileHash -LiteralPath $pbBackupCandidates[0].FullName -Algorithm SHA256).Hash;exportOutput=$pbExport;temporaryInf=$null;installNativeResult=$null;restoreNativeResult=$null;afterInstall=$null;afterRestore=$null;restoredAt=$null;temporaryPackageRemoval=$null;error=$null;automaticRestoreError=$null}
Save-State $pbRecord
$pbMutationStarted=$false
try{
    if((Get-FileHash -LiteralPath $pbInfPath -Algorithm SHA256).Hash -ne $pbInfHash){throw 'Reviewed INF changed since signature verification.'}
    $pbCurrent=Get-CurrentTarget
    if($pbCurrent.inf -ine $pbOriginalInf -or $pbCurrent.service -ine 'BTHUSB' -or (@($pbCurrent.lowerFilters) -join '|') -ine (@($pbRecord.before.lowerFilters) -join '|')){throw 'Radio binding changed after backup; refusing the swap.'}
    Release-ExactAudioChild $pbRecord
    # Intel ibtusb is specific to the BTHUSB stack. Remove only the saved exact device value.
    $pbMutationStarted=$true
    [PodBridgeUsbSwap]::SetExactLowerFilters($pbInstance,[string[]]@())
    $pbRecord.stage='lower-filter-cleared'; Save-State $pbRecord
    $pbResult=[PodBridgeUsbSwap]::Update($pbHardware,[IO.Path]::GetFullPath($pbInfPath))
    $pbRecord.installNativeResult=$pbResult; Save-State $pbRecord
    $pbAfter=Get-CurrentTarget
    if($pbAfter.inf -ine $pbOriginalInf){Assert-TemporaryInf $pbAfter.inf; $pbRecord.temporaryInf=$pbAfter.inf; Save-State $pbRecord}
    if(!$pbResult.Success){throw ('WinUSB update returned Win32 '+$pbResult.Error+'.')}
    if($pbResult.RebootRequired){throw 'WinUSB update requested a reboot. The no-reboot route is rejected and original restoration will be attempted.'}
    $pbAfter=Wait-TargetService 'WINUSB'
    if($pbAfter.inf -notmatch '^oem\d+\.inf$' -or $pbAfter.inf -ieq $pbOriginalInf){throw 'Temporary WinUSB metadata package identity is not confirmed.'}
    Assert-TemporaryInf $pbAfter.inf
    if(@($pbAfter.lowerFilters).Count -ne 0){throw 'Unexpected device-local lower filter remains on the WinUSB stack.'}
    $pbRecord.temporaryInf=$pbAfter.inf; $pbRecord.afterInstall=$pbAfter; $pbRecord.stage='winusb-active'; Save-State $pbRecord
    [ordered]@{success=$true;device=$pbAfter;statePath=$StatePath;restoreCommand=('& "'+$PSCommandPath+'" -Mode Restore -StatePath "'+$StatePath+'"');rebootPerformed=$false;note='Windows Bluetooth is temporarily unavailable. WinUSB binding is confirmed; userspace HCI/firmware readiness remains to be tested. Restore immediately after the bounded experiment.'} | ConvertTo-Json -Depth 5
}catch{
    $pbFailure=$_.Exception.Message; $pbRecord.error=$pbFailure; Save-State $pbRecord
    if($pbMutationStarted){try{Restore-Core $pbRecord | Out-Null}catch{$pbRecord.automaticRestoreError=$_.Exception.Message; Save-State $pbRecord}}
    else{try{Restore-ExactAudioChild $pbRecord}catch{$pbRecord.automaticRestoreError=$_.Exception.Message; Save-State $pbRecord}}
    throw ('WinUSB swap failed: '+$pbFailure+'. Automatic restore stage='+$pbRecord.stage+'. Restore error='+$pbRecord.automaticRestoreError+'. No reboot performed.')
}
