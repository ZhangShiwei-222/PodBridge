[CmdletBinding()]
param([string]$OutputPath='')
$ErrorActionPreference='Stop'
if(!$OutputPath){$OutputPath=Join-Path $PSScriptRoot '..\qa\admin-boot-preflight.json'}
$pbReport=[ordered]@{observedAt=(Get-Date).ToString('o');readOnly=$true;isElevated=$false;secureBoot=$null;bitLocker=$null;bootConfiguration=$null;errors=@()}
try {
    $pbReport.isElevated=([Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
    if(!$pbReport.isElevated){throw 'An elevated process is required for trustworthy boot/encryption preflight.'}
    try{$pbReport.secureBoot=Confirm-SecureBootUEFI}catch{$pbReport.errors+=('SecureBoot: '+$_.Exception.Message)}
    try{
        $pbVolume=Get-BitLockerVolume -MountPoint $env:SystemDrive
        $pbReport.bitLocker=[ordered]@{mountPoint=$pbVolume.MountPoint;protectionStatus=$pbVolume.ProtectionStatus.ToString();volumeStatus=$pbVolume.VolumeStatus.ToString();encryptionPercentage=$pbVolume.EncryptionPercentage;keyProtectorTypes=@($pbVolume.KeyProtector | ForEach-Object {$_.KeyProtectorType.ToString()})}
    }catch{$pbReport.errors+=('BitLocker: '+$_.Exception.Message)}
    $pbReport.bootConfiguration=(& "$env:WINDIR\System32\bcdedit.exe" /enum '{current}' 2>&1 | Out-String)
    if($LASTEXITCODE -ne 0){$pbReport.errors+='BCD read failed.'}
}catch{$pbReport.errors+=$_.Exception.Message}
New-Item -ItemType Directory -Path (Split-Path -Parent ([IO.Path]::GetFullPath($OutputPath))) -Force | Out-Null
$pbReport | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $OutputPath -Encoding UTF8
if($pbReport.errors.Count){exit 1}
