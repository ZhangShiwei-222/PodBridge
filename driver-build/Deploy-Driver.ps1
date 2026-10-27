[CmdletBinding()]
param(
    [ValidateSet('Preflight','Install','Rollback')][string]$Mode='Preflight',
    [ValidateSet('Production','Test')][string]$SigningMode='Production',
    [string]$PackagePath='',
    [string]$StatePath=''
)
$ErrorActionPreference='Stop'
if(!$PackagePath){$PackagePath=Join-Path $PSScriptRoot 'hardware-test'}
if(!$StatePath){$StatePath=Join-Path $PSScriptRoot '..\qa\driver-deployment.json'}
$pbHardware='BTHENUM\{74ec2172-0bad-4d01-8f77-997b2be0722a}_VID&0001004c_PID&200f'
$pbIdentity=[Security.Principal.WindowsIdentity]::GetCurrent()
$pbAdmin=([Security.Principal.WindowsPrincipal]::new($pbIdentity)).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
$pbSecureBoot=Get-ItemPropertyValue -LiteralPath 'HKLM:\SYSTEM\CurrentControlSet\Control\SecureBoot\State' -Name UEFISecureBootEnabled -ErrorAction SilentlyContinue
function Read-DeviceProperty([string]$InstanceId,[string]$Key){
    (Get-PnpDeviceProperty -InstanceId $InstanceId -KeyName $Key -ErrorAction SilentlyContinue).Data
}
$pbTargets=@(Get-PnpDevice -PresentOnly | Where-Object {$_.InstanceId -like ($pbHardware+'\*')} | Where-Object {
    @(Read-DeviceProperty $_.InstanceId 'DEVPKEY_Device_HardwareIds') -contains $pbHardware
})
$pbDevices=@($pbTargets | ForEach-Object { [ordered]@{instanceId=$_.InstanceId;name=$_.FriendlyName;status=$_.Status;containerId=(Read-DeviceProperty $_.InstanceId 'DEVPKEY_Device_ContainerId').ToString();service=Read-DeviceProperty $_.InstanceId 'DEVPKEY_Device_Service';inf=Read-DeviceProperty $_.InstanceId 'DEVPKEY_Device_DriverInfPath'} })
if($Mode -eq 'Rollback'){
    if(!$pbAdmin){throw 'Rollback requires an elevated PowerShell.'}
    $pbSaved=Get-Content -LiteralPath $StatePath -Raw | ConvertFrom-Json
    if(!$pbSaved.installedInf -or $pbSaved.installedInf -notmatch '^oem\d+\.inf$' -or $pbSaved.service -ne 'OpenAapTransport'){throw 'No exact PodBridge installation record exists.'}
    $pbCurrent=Get-PnpDevice -InstanceId $pbSaved.instanceId
    if((Read-DeviceProperty $pbCurrent.InstanceId 'DEVPKEY_Device_Service') -ne 'OpenAapTransport' -or (Read-DeviceProperty $pbCurrent.InstanceId 'DEVPKEY_Device_DriverInfPath') -ne $pbSaved.installedInf){throw 'Current device binding differs from the saved PodBridge record; refusing broad removal.'}
    & "$env:WINDIR\System32\pnputil.exe" /delete-driver $pbSaved.installedInf /uninstall
    if($LASTEXITCODE -notin @(0,3010)){throw 'Package removal failed; record retained.'}
    $pbSaved | Add-Member -NotePropertyName rollbackAt -NotePropertyValue (Get-Date).ToString('o') -Force
    $pbSaved | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $StatePath -Encoding UTF8
    Write-Output 'Only the recorded OpenAapTransport package was removed. No Bluetooth unpairing or security-policy changes.'
    return
}
$pbSignatureTool=Join-Path $env:USERPROFILE '.nuget\packages\microsoft.windows.sdk.cpp\10.0.26100.1\c\bin\10.0.26100.0\x64\signtool.exe'
$pbSys=Join-Path $PackagePath 'OpenAapTransport.sys'
$pbInf=Join-Path $PackagePath 'OpenAapTransport.inf'
$pbCat=Join-Path $PackagePath 'openaaptransport.cat'
$pbManifest=Get-Content -LiteralPath (Join-Path $PackagePath 'package-manifest.json') -Raw | ConvertFrom-Json
$pbHashOk=$true
foreach($pbFile in $pbManifest.files){
    if($pbFile.name -notin @('OpenAapTransport.sys','OpenAapTransport.inf','openaaptransport.cat')){throw 'Unexpected manifest entry.'}
    if((Get-FileHash -LiteralPath (Join-Path $PackagePath $pbFile.name) -Algorithm SHA256).Hash -ne $pbFile.sha256){$pbHashOk=$false}
}
if(@($pbManifest.files).Count -ne 3 -or @($pbManifest.files.name | Select-Object -Unique).Count -ne 3){throw 'Manifest does not describe all three package files.'}
$pbKernelSignature=$false
$pbSignatureOutput=@()
$pbCi=$null
if($SigningMode -eq 'Test'){
    . (Join-Path $PSScriptRoot 'Get-CodeIntegrityState.ps1')
    $pbCi=Get-PodBridgeCodeIntegrity
}
if(Test-Path -LiteralPath $pbSignatureTool){
    $pbVerificationPolicy=if($SigningMode -eq 'Test'){'/pa'}else{'/kp'}
    $pbSigSys=@(& $pbSignatureTool verify $pbVerificationPolicy /c $pbCat $pbSys 2>&1 | ForEach-Object {$_.ToString()})
    $pbSigSysExit=$LASTEXITCODE
    $pbSigInf=@(& $pbSignatureTool verify $pbVerificationPolicy /c $pbCat $pbInf 2>&1 | ForEach-Object {$_.ToString()})
    $pbKernelSignature=$pbSigSysExit -eq 0 -and $LASTEXITCODE -eq 0
    $pbSignatureOutput=$pbSigSys+$pbSigInf
    if($SigningMode -eq 'Test'){
        $pbEmbedded=Get-AuthenticodeSignature -LiteralPath $pbSys
        $pbCertificateMatches=$pbManifest.certificateThumbprint -eq '370619054DA4350ECA65913EA1D0C7E7791691CE' -and $pbEmbedded.Status -eq 'Valid' -and $pbEmbedded.SignerCertificate.Thumbprint -eq $pbManifest.certificateThumbprint
        $pbKernelSignature=$pbKernelSignature -and $pbCertificateMatches -and $pbCi.testSigningActive -and ($pbSecureBoot -eq 0)
    }
}
$pbInfText=Get-Content -LiteralPath $pbInf -Raw
$pbExpectedModelLine='%DeviceDescription%=OpenAapTransport_Install,'+$pbHardware
$pbInfNarrow=([regex]::Matches($pbInfText,'(?im)^%DeviceDescription%=.*$').Count -eq 1) -and ($pbInfText -split '\r?\n' -contains $pbExpectedModelLine)
$pbAclOk=$pbInfText.Contains('HKR,,Security,0x00000000,"D:P(A;;GA;;;SY)(A;;GA;;;BA)"')
$pbCanInstall=$pbAdmin -and $pbHashOk -and $pbKernelSignature -and $pbInfNarrow -and $pbAclOk -and $pbDevices.Count -eq 1 -and [string]::IsNullOrEmpty($pbDevices[0].service)
$pbReport=[ordered]@{observedAt=(Get-Date).ToString('o');mode=$Mode;signingMode=$SigningMode;codeIntegrity=$pbCi;readOnly=($Mode -eq 'Preflight');isElevated=$pbAdmin;secureBootEnabled=($pbSecureBoot -eq 1);packageHashesMatch=$pbHashOk;exactAirPods2Inf=$pbInfNarrow;administratorOnlyAcl=$pbAclOk;kernelSignatureVerified=$pbKernelSignature;signatureOutput=$pbSignatureOutput;devices=$pbDevices;canInstall=$pbCanInstall;limits='No certificate trust, TESTSIGNING, Secure Boot, Bluetooth pairing or firmware changes are performed. A valid signature does not prove hardware correctness.'}
if($Mode -eq 'Preflight'){$pbReport | ConvertTo-Json -Depth 7;return}
if(!$pbCanInstall){$pbReport | ConvertTo-Json -Depth 7;throw 'Install blocked: require elevation, matching hashes, kernel-trusted SYS/INF catalog, exact model allowlist, and exactly one unbound AAP service.'}
if(Test-Path -LiteralPath $StatePath){throw 'Deployment record already exists. Inspect it before another installation.'}
New-Item -ItemType Directory -Path (Split-Path -Parent ([IO.Path]::GetFullPath($StatePath))) -Force | Out-Null
$pbRecord=[ordered]@{before=$pbDevices[0];service='OpenAapTransport';instanceId=$pbDevices[0].instanceId;installedInf=$null;startedAt=(Get-Date).ToString('o');packageManifest=$pbManifest}
$pbRecord | ConvertTo-Json -Depth 7 | Set-Content -LiteralPath $StatePath -Encoding UTF8
& "$env:WINDIR\System32\pnputil.exe" /add-driver $pbInf /install
$pbInstallExit=$LASTEXITCODE
$pbInstalledInf=Read-DeviceProperty $pbDevices[0].instanceId 'DEVPKEY_Device_DriverInfPath'
$pbInstalledService=Read-DeviceProperty $pbDevices[0].instanceId 'DEVPKEY_Device_Service'
if($pbInstalledService -eq 'OpenAapTransport' -and $pbInstalledInf -match '^oem\d+\.inf$'){$pbRecord.installedInf=$pbInstalledInf}
$pbRecord.exitCode=$pbInstallExit
$pbRecord | ConvertTo-Json -Depth 7 | Set-Content -LiteralPath $StatePath -Encoding UTF8
if($pbInstallExit -notin @(0,3010) -or !$pbRecord.installedInf){throw 'PnP installation is not confirmed. Inspect the saved record and SetupAPI log before further actions.'}
Write-Output ('Bound OpenAapTransport: '+$pbRecord.installedInf+'. Real AAP battery, close/cancel and suspend/resume tests still required. Lab client must run elevated for the administrator ACL.')
