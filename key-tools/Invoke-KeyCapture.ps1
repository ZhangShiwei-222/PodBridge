[CmdletBinding()]
param()
$ErrorActionPreference='Stop'
$pbRoot=$PSScriptRoot
$pbPackage=Join-Path $pbRoot 'winusb-package'
$pbPrivate=Join-Path $pbRoot 'private'
$pbResult=Join-Path $pbRoot '..\qa\user-mode-key-capture.json'
$pbStatePath=Join-Path $pbRoot ('state\bluetooth-transport-'+(Get-Date -Format 'yyyyMMdd-HHmmss')+'.json')
$pbCertThumb='F1D9BEF54BA0569E835F309A54FD2F234CFE2088'
$pbCertHash='3C20E65406A5EFF4A08B91C8617F139CBBA86A09FD7D9F31365780FD178F2535'
$pbStatus=[ordered]@{startedAt=(Get-Date).ToString('o');stage='preflight';recoveryStatePath=$pbStatePath;keyRetrieved=$false;driverRestored=$false;rebootPerformed=$false;secureBootBefore=$null;secureBootAfter=$null;extractExitCode=$null;error=$null;restoreError=$null;metadataCertificateRemoved=$false}
function Save-Progress { $pbStatus | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $pbResult -Encoding UTF8 }
if(-not ([Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)){throw 'Elevated native x64 PowerShell required.'}
$pbManifest=Get-Content -LiteralPath (Join-Path $pbPackage 'metadata-manifest.json') -Raw | ConvertFrom-Json
if($pbManifest.certificateThumbprint -ne $pbCertThumb -or (Get-FileHash -LiteralPath (Join-Path $pbPackage 'PodBridgeKeyUsb.cer') -Algorithm SHA256).Hash -ne $pbCertHash){throw 'Only the reviewed local WinUSB metadata certificate is allowed.'}
if((Get-FileHash -LiteralPath (Join-Path $pbPackage 'PodBridgeKeyUsb.inf') -Algorithm SHA256).Hash -ne $pbManifest.infSha256 -or (Get-FileHash -LiteralPath (Join-Path $pbPackage 'PodBridgeKeyUsb.cat') -Algorithm SHA256).Hash -ne $pbManifest.catSha256){throw 'Metadata package hash mismatch.'}
$pbBondPath=Join-Path $pbPrivate 'pairing-link-key.json'
$pbBond=Get-Content -LiteralPath $pbBondPath -Raw | ConvertFrom-Json
if($pbBond.deviceAddress -ne '9C:64:8B:93:C7:84' -or $pbBond.adapterAddress -ne '34:7D:F6:15:13:0E' -or $pbBond.linkKey.Length -ne 32){throw 'Existing bond does not describe the reviewed exact radio and AirPods.'}
$pbOutput=Join-Path $pbPrivate 'proximity-keys.json'
if(Test-Path -LiteralPath $pbOutput){throw 'A key output already exists. Refusing an unnecessary radio experiment.'}
$pbRootCert='Cert:\LocalMachine\Root\'+$pbCertThumb
$pbPublisher='Cert:\LocalMachine\TrustedPublisher\'+$pbCertThumb
$pbRootExisted=Test-Path -LiteralPath $pbRootCert
$pbPublisherExisted=Test-Path -LiteralPath $pbPublisher
$pbSwapAttempted=$false
$pbStatus.secureBootBefore=(Get-ItemProperty -LiteralPath 'HKLM:\SYSTEM\CurrentControlSet\Control\SecureBoot\State').UEFISecureBootEnabled
Save-Progress
try{
    if(!$pbRootExisted){Import-Certificate -FilePath (Join-Path $pbPackage 'PodBridgeKeyUsb.cer') -CertStoreLocation Cert:\LocalMachine\Root | Out-Null}
    if(!$pbPublisherExisted){Import-Certificate -FilePath (Join-Path $pbPackage 'PodBridgeKeyUsb.cer') -CertStoreLocation Cert:\LocalMachine\TrustedPublisher | Out-Null}
    $pbStatus.stage='temporarily-switching-radio';Save-Progress
    $pbSwapAttempted=$true
    & (Join-Path $pbRoot 'Swap-BluetoothTransport.ps1') -Mode Install -ReleaseAirPodsAudio -StatePath $pbStatePath | Set-Content -LiteralPath (Join-Path $pbRoot '..\qa\winusb-swap-install.json') -Encoding UTF8
    $pbStatus.stage='extracting-proximity-keys';Save-Progress
    $pbPython=Join-Path $pbRoot '.venv\Scripts\python.exe'
    $pbArguments=@((Join-Path $pbRoot 'extract_proximity_keys.py'),'--transport','usb:8087:0026','--device-address','9C:64:8B:93:C7:84','--link-key-file',$pbBondPath,'--output',$pbOutput,'--l2cap-mode','basic')
    $pbChild=Start-Process -FilePath $pbPython -ArgumentList $pbArguments -PassThru -WindowStyle Hidden -RedirectStandardOutput (Join-Path $pbPrivate 'extractor-status.log') -RedirectStandardError (Join-Path $pbPrivate 'extractor-error.log')
    $null=$pbChild.Handle
    if(!$pbChild.WaitForExit(120000)){
        $pbChild.Kill();$pbChild.WaitForExit(5000) | Out-Null
        throw 'Bounded key extraction timed out; the exact Python child was terminated before restoring the radio.'
    }
    $pbStatus.extractExitCode=$pbChild.ExitCode
    $pbStatus.keyRetrieved=$pbChild.ExitCode -eq 0 -and (Test-Path -LiteralPath $pbOutput)
    if(!$pbStatus.keyRetrieved){throw 'Key extraction did not return both proximity keys. See the local sanitized extractor log.'}
}catch{$pbStatus.error=$_.Exception.Message}
finally{
    if($pbSwapAttempted -and (Test-Path -LiteralPath $pbStatePath)){
        try{
            $pbSaved=Get-Content -LiteralPath $pbStatePath -Raw | ConvertFrom-Json
            if($pbSaved.stage -ne 'restored'){
                $pbStatus.stage='restoring-intel-radio';Save-Progress
                & (Join-Path $pbRoot 'Swap-BluetoothTransport.ps1') -Mode Restore -StatePath $pbStatePath | Set-Content -LiteralPath (Join-Path $pbRoot '..\qa\winusb-swap-restore.json') -Encoding UTF8
            }
            $pbSaved=Get-Content -LiteralPath $pbStatePath -Raw | ConvertFrom-Json
            $pbStatus.driverRestored=$pbSaved.stage -eq 'restored'
        }catch{$pbStatus.restoreError=$_.Exception.Message}
    }
    if(!$pbSwapAttempted -or $pbStatus.driverRestored -or !(Test-Path -LiteralPath $pbStatePath)){
        if(!$pbRootExisted -and (Test-Path -LiteralPath $pbRootCert)){Remove-Item -LiteralPath $pbRootCert -Force}
        if(!$pbPublisherExisted -and (Test-Path -LiteralPath $pbPublisher)){Remove-Item -LiteralPath $pbPublisher -Force}
        $pbStatus.metadataCertificateRemoved=$true
    }
    $pbStatus.secureBootAfter=(Get-ItemProperty -LiteralPath 'HKLM:\SYSTEM\CurrentControlSet\Control\SecureBoot\State').UEFISecureBootEnabled
    $pbStatus.stage=if($pbStatus.restoreError){'recovery-required'}elseif($pbStatus.keyRetrieved -and $pbStatus.driverRestored){'complete'}else{'stopped-restored'}
    Save-Progress
}
if($pbStatus.restoreError -or !$pbStatus.keyRetrieved){exit 1}
