[CmdletBinding()]
param([ValidateSet('Trust','EnableBoot','Restore')][string]$Mode='Trust')
$ErrorActionPreference='Stop'
$pbAdmin=([Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if(!$pbAdmin){throw 'Run this script in an elevated PowerShell. It does not self-elevate or reboot.'}
$pbPackage=Join-Path $PSScriptRoot 'test-signed'
$pbStatePath=Join-Path $PSScriptRoot '..\qa\test-mode-state.json'
$pbResultPath=Join-Path $PSScriptRoot '..\qa\test-mode-result.json'
$pbThumbprint='370619054DA4350ECA65913EA1D0C7E7791691CE'
$pbCertHash='A486DFF10BC0209AC3A97D5FBEA1C14DEA6A91AB15E24AA05D5E7FC6A63CDBA4'
$pbManifest=Get-Content -LiteralPath (Join-Path $pbPackage 'package-manifest.json') -Raw | ConvertFrom-Json
$pbCertPath=Join-Path $pbPackage 'PodBridge-Test.cer'
if($pbManifest.certificateThumbprint -ne $pbThumbprint -or (Get-FileHash -LiteralPath $pbCertPath -Algorithm SHA256).Hash -ne $pbCertHash){throw 'This helper only authorizes the reviewed PodBridge laboratory certificate.'}
foreach($pbFile in $pbManifest.files){if((Get-FileHash -LiteralPath (Join-Path $pbPackage $pbFile.name) -Algorithm SHA256).Hash -ne $pbFile.sha256){throw 'Test-signed package hash mismatch.'}}
$pbRootPath='Cert:\LocalMachine\Root\'+$pbThumbprint
$pbPublisherPath='Cert:\LocalMachine\TrustedPublisher\'+$pbThumbprint
$pbBcd="$env:WINDIR\System32\bcdedit.exe"
. (Join-Path $PSScriptRoot 'Get-CodeIntegrityState.ps1')
if(Test-Path -LiteralPath $pbStatePath){$pbState=Get-Content -LiteralPath $pbStatePath -Raw | ConvertFrom-Json}
else{
    $pbBcdBefore=(& $pbBcd /enum '{current}' 2>&1 | Out-String)
    if($LASTEXITCODE -ne 0){throw 'Unable to read the current boot configuration.'}
    $pbState=[pscustomobject]@{certificateThumbprint=$pbThumbprint;createdAt=(Get-Date).ToString('o');rootExisted=(Test-Path -LiteralPath $pbRootPath);publisherExisted=(Test-Path -LiteralPath $pbPublisherPath);bootBefore=$pbBcdBefore;testSigningWasConfigured=($pbBcdBefore -match '(?im)^testsigning\s+Yes\s*$');testSigningEntryExisted=($pbBcdBefore -match '(?im)^testsigning\s+');trustPrepared=$false;bootChanged=$false;restored=$false}
    $pbState | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $pbStatePath -Encoding UTF8
}
if($pbState.certificateThumbprint -ne $pbThumbprint){throw 'Existing state describes another certificate.'}
try{
    if($Mode -eq 'Trust'){
        if(!(Test-Path -LiteralPath $pbRootPath)){Import-Certificate -FilePath $pbCertPath -CertStoreLocation Cert:\LocalMachine\Root | Out-Null}
        if(!(Test-Path -LiteralPath $pbPublisherPath)){Import-Certificate -FilePath $pbCertPath -CertStoreLocation Cert:\LocalMachine\TrustedPublisher | Out-Null}
        $pbTool=Join-Path $env:USERPROFILE '.nuget\packages\microsoft.windows.sdk.cpp\10.0.26100.1\c\bin\10.0.26100.0\x64\signtool.exe'
        foreach($pbName in @('OpenAapTransport.sys','OpenAapTransport.inf')){
            & $pbTool verify /pa /c (Join-Path $pbPackage 'openaaptransport.cat') (Join-Path $pbPackage $pbName)
            if($LASTEXITCODE -ne 0){throw ('Test catalog authentication failed: '+$pbName)}
        }
        & $pbTool verify /pa (Join-Path $pbPackage 'OpenAapTransport.sys')
        if($LASTEXITCODE -ne 0){throw 'Embedded SYS test signature authentication failed.'}
        $pbState.trustPrepared=$true
    }
    elseif($Mode -eq 'EnableBoot'){
        if(!$pbState.trustPrepared){throw 'Prepare the reviewed test certificate first.'}
        if(Confirm-SecureBootUEFI){throw 'Secure Boot remains enabled. Disable it manually in UEFI before this stage.'}
        $pbVolume=Get-BitLockerVolume -MountPoint $env:SystemDrive
        if($pbVolume.ProtectionStatus.ToString() -ne 'Off' -or $pbVolume.VolumeStatus.ToString() -ne 'FullyDecrypted'){throw 'Encryption state changed since preflight. Resolve recovery-key/protection handling before changing boot settings.'}
        & $pbBcd /set '{current}' testsigning on
        if($LASTEXITCODE -ne 0){throw 'TESTSIGNING configuration failed. No driver installation attempted.'}
        $pbState.bootChanged=$true
    }
    else{
        $pbDeployment=Join-Path $PSScriptRoot '..\qa\driver-deployment.json'
        if(Test-Path -LiteralPath $pbDeployment){
            $pbDeployed=Get-Content -LiteralPath $pbDeployment -Raw | ConvertFrom-Json
            if($pbDeployed.installedInf -and !$pbDeployed.rollbackAt){throw 'Uninstall the recorded driver before restoring trust and boot settings.'}
        }
        if($pbState.bootChanged){
            if($pbState.testSigningWasConfigured){& $pbBcd /set '{current}' testsigning on}
            elseif($pbState.testSigningEntryExisted){& $pbBcd /set '{current}' testsigning off}
            else{& $pbBcd /deletevalue '{current}' testsigning}
            if($LASTEXITCODE -ne 0){throw 'Original TESTSIGNING configuration could not be restored.'}
        }
        if(!$pbState.rootExisted -and (Test-Path -LiteralPath $pbRootPath)){Remove-Item -LiteralPath $pbRootPath -Force}
        if(!$pbState.publisherExisted -and (Test-Path -LiteralPath $pbPublisherPath)){Remove-Item -LiteralPath $pbPublisherPath -Force}
        $pbState.restored=$true
    }
    $pbState | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $pbStatePath -Encoding UTF8
    [ordered]@{mode=$Mode;completedAt=(Get-Date).ToString('o');success=$true;certificateThumbprint=$pbThumbprint;secureBoot=(Confirm-SecureBootUEFI);codeIntegrity=Get-PodBridgeCodeIntegrity;trustPrepared=$pbState.trustPrepared;bootConfigurationChanged=$pbState.bootChanged;driverInstalledByThisScript=$false;rebootPerformed=$false;nextStep=if($Mode -eq 'Trust'){'Disable Secure Boot manually in UEFI, then run EnableBoot and restart Windows.'}elseif($Mode -eq 'EnableBoot'){'Restart Windows and confirm runtime test signing before installing the driver.'}else{'Restart after boot restoration; re-enable Secure Boot manually in UEFI.'}} | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $pbResultPath -Encoding UTF8
}catch{
    $pbState | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $pbStatePath -Encoding UTF8
    [ordered]@{mode=$Mode;observedAt=(Get-Date).ToString('o');success=$false;error=$_.Exception.Message} | ConvertTo-Json | Set-Content -LiteralPath $pbResultPath -Encoding UTF8
    throw
}
