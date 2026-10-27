[CmdletBinding()]
param(
    [ValidateSet('Plan','Read','ApplyMicrophone','ApplyDoubleTap')][string]$Mode='Plan',
    [ValidateSet('auto','left','right')][string]$Microphone='auto',
    [ValidateSet('siri','play-pause','next','previous','off')][string]$TapLeft='next',
    [ValidateSet('siri','play-pause','next','previous','off')][string]$TapRight='next',
    [switch]$FirstTapIsLeft,
    [switch]$ConfirmTapCalibration,
    [switch]$ConfirmBluetoothInterruption,
    [string]$ResultPath='',
    [string]$AudioPreparationPath=''
)
$ErrorActionPreference='Stop'
$pbRoot=[IO.Path]::GetFullPath($PSScriptRoot)
$pbProject=[IO.Directory]::GetParent($pbRoot).FullName
$pbPackage=Join-Path $pbRoot 'winusb-package'
$pbBondPath=Join-Path $pbRoot 'private\pairing-link-key.json'
$pbPython=Join-Path $pbRoot '.venv\Scripts\python.exe'
$pbProtocolScript=Join-Path $pbRoot 'configure_aap.py'
$pbSwapScript=Join-Path $pbRoot 'Swap-BluetoothTransport.ps1'
$pbStateRoot=Join-Path $pbRoot 'state'
$pbInstance='USB\VID_8087&PID_0026\5&1AD26142&0&14'
$pbHardware='USB\VID_8087&PID_0026'
$pbOriginalInf='oem111.inf'
$pbTargetAddress='9C:64:8B:93:C7:84'
$pbAdapterAddress='34:7D:F6:15:13:0E'
$pbCertThumb='F1D9BEF54BA0569E835F309A54FD2F234CFE2088'
# Pin all reviewed public metadata independently of its mutable manifest.
$pbMetadataHashes=[ordered]@{
    'PodBridgeKeyUsb.cer'='3C20E65406A5EFF4A08B91C8617F139CBBA86A09FD7D9F31365780FD178F2535'
    'PodBridgeKeyUsb.inf'='1B02290A49467C18714DA41477F563170F19660884571D5C2CFF409E7B9F851A'
    'PodBridgeKeyUsb.cat'='50A0F55B43DA8E06C2AE7ADF6B157ACA04B9A91FF8D8823D57F20CD9E502CE1F'
}
$pbPlan=[ordered]@{
    mode=$Mode;microphone=if($Mode -eq 'ApplyMicrophone'){$Microphone}else{$null}
    deviceAddress=$pbTargetAddress;adapterAddress=$pbAdapterAddress;transport='usb:8087:0026'
    temporaryBluetoothInterruption=$Mode -ne 'Plan';restartRequired=$false;secureBootChange=$false
    doubleTapWritesAvailable=$true;doubleTapCalibrationRequired=$true;driverChangesPerformed=$false;resultFileWritten=$false
    requirements=@('Caller obtains UAC elevation before Read/ApplyMicrophone. This script never self-elevates.',
        'Explicit ConfirmBluetoothInterruption is required. No pairing or new key extraction is performed.',
        'A fresh successful normal audio-disconnect receipt and a stopped competing manager are required.',
        'The caller must not kill this PowerShell owner while restoration is pending.')
    dependencyFilesPresent=[ordered]@{
        python=Test-Path -LiteralPath $pbPython -PathType Leaf
        protocolScript=Test-Path -LiteralPath $pbProtocolScript -PathType Leaf
        swapScript=Test-Path -LiteralPath $pbSwapScript -PathType Leaf
        existingBond=Test-Path -LiteralPath $pbBondPath -PathType Leaf
    }
}
if($Mode -eq 'Plan'){$pbPlan | ConvertTo-Json -Depth 5;return}
# The C# caller uses Verb=runas. UAC cancellation never starts this script.
# These preconditions perform no filesystem, certificate, radio, or policy mutation.
if(!$ConfirmBluetoothInterruption){throw 'Read/ApplyMicrophone requires explicit Bluetooth interruption confirmation.'}
if($Mode -eq 'ApplyDoubleTap' -and !$ConfirmTapCalibration){throw 'Legacy double-tap writes require explicit calibration confirmation.'}
$pbAdmin=([Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if(!$pbAdmin -or ![Environment]::Is64BitProcess){throw 'Elevated native x64 PowerShell is required; no changes were performed.'}

function ConvertTo-PbNativeArgument([AllowEmptyString()][string]$Value){
    # Windows CRT quoting, not PowerShell shell interpolation. No command text is evaluated.
    $pbBuilder=[Text.StringBuilder]::new()
    $null=$pbBuilder.Append('"')
    $pbSlashes=0
    foreach($pbCharacter in $Value.ToCharArray()){
        if($pbCharacter -eq '\'){$pbSlashes++;continue}
        if($pbCharacter -eq '"'){
            $null=$pbBuilder.Append(('\' * (2*$pbSlashes+1)))
            $null=$pbBuilder.Append('"')
        }else{
            if($pbSlashes){$null=$pbBuilder.Append(('\' * $pbSlashes))}
            $null=$pbBuilder.Append($pbCharacter)
        }
        $pbSlashes=0
    }
    if($pbSlashes){$null=$pbBuilder.Append(('\' * (2*$pbSlashes)))}
    $null=$pbBuilder.Append('"')
    $pbBuilder.ToString()
}
function Assert-PbNoReparseAncestor([string]$Path){
    $pbDirectory=[IO.Path]::GetDirectoryName($Path)
    while($pbDirectory){
        if(Test-Path -LiteralPath $pbDirectory){
            $pbItem=Get-Item -LiteralPath $pbDirectory -Force
            if(!$pbItem.PSIsContainer -or ($pbItem.Attributes -band [IO.FileAttributes]::ReparsePoint)){
                throw 'Output/state ancestors must be ordinary local directories.'
            }
        }
        $pbParent=[IO.Directory]::GetParent($pbDirectory)
        $pbDirectory=if($pbParent){$pbParent.FullName}else{''}
    }
}
function Resolve-PbResultPath([string]$Value){
    if(!$Value){$Value=Join-Path $pbStateRoot ('aap-result-'+[Guid]::NewGuid().ToString('N')+'.json')}
    if(![IO.Path]::IsPathRooted($Value) -or $Value -notmatch '^[A-Za-z]:\\' -or $Value -match '[\r\n"]' -or $Value -match '(^|[\\/])\.{1,2}([\\/]|$)'){
        throw 'ResultPath must be an absolute ordinary local JSON path without traversal.'
    }
    $pbFull=[IO.Path]::GetFullPath($Value)
    $pbAllowed=@((Join-Path $pbProject 'qa'),$pbStateRoot,(Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'PodBridge'))
    $pbInside=$false
    foreach($pbAllowedRoot in $pbAllowed){
        if($pbFull.StartsWith([IO.Path]::GetFullPath($pbAllowedRoot).TrimEnd('\')+'\',[StringComparison]::OrdinalIgnoreCase)){$pbInside=$true}
    }
    if(!$pbInside -or [IO.Path]::GetExtension($pbFull) -ine '.json'){throw 'ResultPath must be a new .json file under PodBridge qa, key-tools/state, or current-user PodBridge data.'}
    Assert-PbNoReparseAncestor $pbFull
    if(Test-Path -LiteralPath $pbFull){throw 'Refusing to overwrite an existing result.'}
    if(Test-Path -LiteralPath ($pbFull+'.protocol.json')){throw 'Refusing to overwrite an existing protocol result.'}
    $pbFull
}
function Assert-PbMetadata {
    foreach($pbName in $pbMetadataHashes.Keys){
        $pbPath=Join-Path $pbPackage $pbName
        if(!(Test-Path -LiteralPath $pbPath -PathType Leaf) -or (Get-FileHash -LiteralPath $pbPath -Algorithm SHA256).Hash -ine $pbMetadataHashes[$pbName]){
            throw 'Reviewed metadata package hash verification failed.'
        }
    }
}
function Get-PbOriginalRadio {
    $pbMatches=@(Get-PnpDevice -PresentOnly | Where-Object {$_.InstanceId -like ($pbHardware+'\*')})
    if($pbMatches.Count -ne 1 -or $pbMatches[0].InstanceId -ine $pbInstance){throw 'Exactly the reviewed Intel radio must be present.'}
    $pbProperty=@{}
    foreach($pbKey in @('HardwareIds','Service','DriverInfPath','LowerFilters','ProblemCode')){
        $pbProperty[$pbKey]=(Get-PnpDeviceProperty -InstanceId $pbInstance -KeyName ('DEVPKEY_Device_'+$pbKey) -ErrorAction Stop).Data
    }
    $pbFilters=@($pbProperty.LowerFilters | Where-Object {$_})
    if(@($pbProperty.HardwareIds) -notcontains $pbHardware -or $pbProperty.Service -ine 'BTHUSB' -or $pbProperty.DriverInfPath -ine $pbOriginalInf -or
        $pbMatches[0].Status.ToString() -ne 'OK' -or $pbProperty.ProblemCode -ne 0 -or $pbFilters.Count -ne 1 -or $pbFilters[0] -ine 'ibtusb'){
        throw 'The exact original Intel driver and ordered ibtusb filter must be healthy.'
    }
    [pscustomobject]@{instanceId=$pbInstance;hardwareId=$pbHardware;service=[string]$pbProperty.Service;inf=[string]$pbProperty.DriverInfPath;lowerFilters=$pbFilters;problemCode=$pbProperty.ProblemCode;status=$pbMatches[0].Status.ToString()}
}
function Assert-PbPriorRecovery {
    if(!(Test-Path -LiteralPath $pbStateRoot)){return}
    foreach($pbFile in Get-ChildItem -LiteralPath $pbStateRoot -Filter '*.json' -File -Recurse){
        try{$pbRecord=Get-Content -LiteralPath $pbFile.FullName -Raw | ConvertFrom-Json}catch{throw 'A prior transport state is unreadable; review recovery before another transaction.'}
        if($pbRecord.instanceId -ieq $pbInstance -and $pbRecord.hardwareId -ieq $pbHardware -and $pbRecord.stage -ne 'restored'){
            if(Test-PbReviewedUninstalledFailure $pbFile.FullName){continue}
            throw ('An earlier exact-radio swap is not restored: '+$pbFile.FullName)
        }
        if($pbRecord.transactionKind -eq 'PodBridge-AAP-configuration' -and
            ($pbRecord.recoveryRequired -ne $false -or $pbRecord.stage -notin @('complete','stopped-restored','preflight-stopped'))){
            if(Test-PbReviewedUninstalledFailure $pbFile.FullName){continue}
            throw ('An earlier AAP transaction is not safely closed: '+$pbFile.FullName)
        }
    }
}
function Test-PbReviewedUninstalledFailure([string]$Path) {
    # One historical failure was a redundant rebind of the *unchanged* Intel
    # driver, vetoed by open A2DP handles. Its reboot flag is retained verbatim.
    # This narrow review is NOT an override for installed/unknown/new failures.
    $pbReviewedDirectory=Join-Path $pbStateRoot 'aap-transaction-73b610c63b4f4ec3aa64036829f09616'
    $pbReviewedHashes=@{
        'bluetooth-configuration.json'='2B8D1CD42D00BDE507AAFE9C0050899778ECB5C80BB2327AFB71E5208A2EBDD2'
        'transaction.json'='DE2E1EB4D06BCA83308523990302AA1A740117E81F8B7DEC34B2A276E5DA96C1'
    }
    if([IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($Path)) -ine $pbReviewedDirectory -or !$pbReviewedHashes.ContainsKey([IO.Path]::GetFileName($Path))){return $false}
    foreach($pbName in $pbReviewedHashes.Keys){
        $pbReviewedPath=Join-Path $pbReviewedDirectory $pbName
        Assert-PbNoReparseAncestor $pbReviewedPath
        if((Get-Item -LiteralPath $pbReviewedPath).Attributes -band [IO.FileAttributes]::ReparsePoint){return $false}
        if((Get-FileHash -LiteralPath $pbReviewedPath -Algorithm SHA256).Hash -ine $pbReviewedHashes[$pbName]){return $false}
    }
    $pbOldSwap=[IO.File]::ReadAllText((Join-Path $pbReviewedDirectory 'bluetooth-configuration.json')) | ConvertFrom-Json
    $pbOldJob=[IO.File]::ReadAllText((Join-Path $pbReviewedDirectory 'transaction.json')) | ConvertFrom-Json
    if($null -ne $pbOldSwap.installNativeResult -or $pbOldSwap.temporaryInf -or $pbOldJob.driverWasTemporarilyChanged -ne $false -or
        $null -ne $pbOldJob.protocol -or $pbOldJob.processClosed -ne $true){return $false}
    $pbLive=Get-PbOriginalRadio
    $pbOriginalHash=(Get-FileHash -LiteralPath (Join-Path $env:WINDIR 'INF\oem111.inf') -Algorithm SHA256).Hash
    if($pbOriginalHash -ine $pbOldSwap.backupInfSha256 -or $pbOriginalHash -ine $pbOldJob.rollbackBackupInfSha256){return $false}
    $pbExactAudio='BTHENUM\{0000110B-0000-1000-8000-00805F9B34FB}_VID&0001004C_PID&200F\7&90018EE&0&9C648B93C784_C00000000'
    $pbAudio=Get-PnpDevice -InstanceId $pbExactAudio -PresentOnly -ErrorAction Stop
    $pbAudioCode=(Get-PnpDeviceProperty -InstanceId $pbExactAudio -KeyName DEVPKEY_Device_ProblemCode -ErrorAction Stop).Data
    if($pbAudio.Status -ne 'OK' -or $pbAudioCode -ne 0 -or (Read-PbSecureBoot) -ne 1){return $false}
    foreach($pbStore in @('Root','TrustedPublisher')){if(Test-Path -LiteralPath ('Cert:\LocalMachine\'+$pbStore+'\'+$pbCertThumb)){return $false}}
    $script:pbPriorRecoveryReview=[ordered]@{
        reviewedAt=(Get-Date).ToString('o');originalRadio=$pbLive;originalInfSha256=$pbOriginalHash
        historicalDirectory=$pbReviewedDirectory;historicalHashes=$pbReviewedHashes
        previousRebootFlagRetained=$true;previousAttemptSucceeded=$false;winUsbWasNeverInstalled=$true
        currentOriginalDriverAndAudioHealthy=$true;metadataCertificatesAbsent=$true
        reason='Changed preparation: competing manager stopped and normal audio disconnect required before retry. Historical failure files are unchanged.'
    }
    return $true
}
function Test-PbTransportNeverInstalled($Record) {
    return $Record.stage -eq 'backup-ready' -and $null -eq $Record.installNativeResult -and $null -eq $Record.restoreNativeResult -and !$Record.temporaryInf
}
function Read-PbAudioPreparation {
    if(!$AudioPreparationPath -or ![IO.Path]::IsPathRooted($AudioPreparationPath)){throw 'A fresh normal audio-disconnect receipt is required before transport changes.'}
    Assert-PbNoReparseAncestor $AudioPreparationPath
    $pbPreparationFile=Get-Item -LiteralPath $AudioPreparationPath -ErrorAction Stop
    if($pbPreparationFile.Length -gt 32768 -or $pbPreparationFile.Attributes -band [IO.FileAttributes]::ReparsePoint){throw 'Audio preparation receipt is invalid.'}
    $pbPreparation=[IO.File]::ReadAllText($pbPreparationFile.FullName) | ConvertFrom-Json
    $pbPreparationAge=([DateTimeOffset]::Now-[DateTimeOffset]::Parse($pbPreparation.ObservedAt)).TotalSeconds
    if($pbPreparation.Success -ne $true -or $pbPreparation.AudioInactive -ne $true -or $pbPreparation.MatchedEndpoints -lt 1 -or $pbPreparationAge -lt 0 -or $pbPreparationAge -gt 180){throw 'Normal audio preparation did not succeed recently; no transport change was attempted.'}
    $pbOldManagers=@(Get-Process AirPodsDesktop -ErrorAction SilentlyContinue | Where-Object {$_.Path -ieq 'D:\software\AirPodsDesktop\AirPodsDesktop.exe'})
    if($pbOldManagers.Count){throw 'The competing old earphone manager is still running.'}
    [ordered]@{path=[string]$pbPreparationFile.FullName;sha256=(Get-FileHash -LiteralPath $pbPreparationFile.FullName -Algorithm SHA256).Hash;observedAt=[string]$pbPreparation.ObservedAt;audioInactive=$true;oldManagerStopped=$true}
}
function Read-PbSecureBoot {
    $pbValue=(Get-ItemProperty -LiteralPath 'HKLM:\SYSTEM\CurrentControlSet\Control\SecureBoot\State' -ErrorAction Stop).UEFISecureBootEnabled
    if($pbValue -notin @(0,1)){throw 'Secure Boot state could not be verified.'}
    [int]$pbValue
}
function Write-PbProgress {
    $pbStatus.updatedAt=(Get-Date).ToString('o')
    $pbBytes=[Text.UTF8Encoding]::new($false).GetBytes(($pbStatus | ConvertTo-Json -Depth 12)+[Environment]::NewLine)
    foreach($pbStream in @($pbResultStream,$pbJournalStream)){
        if($null -eq $pbStream){continue}
        $pbStream.Position=0;$pbStream.SetLength(0);$pbStream.Write($pbBytes,0,$pbBytes.Length);$pbStream.Flush($true)
    }
}
function Stop-PbOwnedChild {
    if($null -eq $pbChild){$pbStatus.processClosed=$true;return}
    # Only the Process object/handle this transaction started is used.
    # Never enumerate/kill all Python processes or terminate the PowerShell owner.
    try{
        if(!$pbChild.HasExited){$pbChild.Kill();$null=$pbChild.WaitForExit(8000)}
        $pbStatus.processClosed=$pbChild.HasExited
        if($pbStatus.processClosed){$pbStatus.protocolExitCode=$pbChild.ExitCode}
    }catch{$pbStatus.processClosed=$false;$pbStatus.processCloseError='Exact Python child termination was not confirmed.'}
}
function Read-PbProtocolResult {
    try{$pbValue=Get-Content -LiteralPath $pbProtocolPath -Raw | ConvertFrom-Json}catch{throw 'The protocol result was missing or invalid; no configuration success is assumed.'}
    if($pbValue.version -ne 1 -or $pbValue.noKeysExported -ne $true -or $pbValue.noPairingAttempted -ne $true){throw 'Protocol result schema or no-key/no-pairing invariant failed.'}
    $pbClean=[ordered]@{
        version=1;success=$pbValue.success -eq $true;operation=if($Mode -eq 'Read'){'read-only'}elseif($Mode -eq 'ApplyDoubleTap'){'set-double-tap'}else{'set-microphone'}
        writeAttempted=$pbValue.writeAttempted -eq $true;writeSent=$pbValue.writeSent -eq $true;confirmed=$pbValue.confirmed -eq $true
        microphone=if($Mode -eq 'ApplyMicrophone'){$Microphone}else{$null}
        before=[ordered]@{};after=[ordered]@{};doubleTapSideMappingVerified=$false;persistenceAfterWindowsReconnectVerified=$false
        noKeysExported=$true;noPairingAttempted=$true
        cleanup=[ordered]@{channelClosed=$pbValue.cleanup.channelClosed -eq $true;classicLinkClosed=$pbValue.cleanup.classicLinkClosed -eq $true;transportClosed=$pbValue.cleanup.transportClosed -eq $true;errors=@()}
        receivedPacketTypes=[ordered]@{}
        receivedControlIds=[ordered]@{}
        ownershipClaimSent=$pbValue.ownershipClaimSent -eq $true
        ownershipReleaseSent=$pbValue.ownershipReleaseSent -eq $true
        microphoneConfirmed=$pbValue.microphoneConfirmed -eq $true
        doubleTapSlotsConfirmed=$pbValue.doubleTapSlotsConfirmed -eq $true
        microphoneWriteSent=$pbValue.microphoneWriteSent -eq $true
        doubleTapWriteSent=$pbValue.doubleTapWriteSent -eq $true
        tapLeft=if($Mode -eq 'ApplyDoubleTap'){$TapLeft}else{$null}
        tapRight=if($Mode -eq 'ApplyDoubleTap'){$TapRight}else{$null}
        firstTapIsRight=if($Mode -eq 'ApplyDoubleTap'){!$FirstTapIsLeft}else{$null}
    }
    foreach($pbPhase in @('before','after')){
        foreach($pbName in @('microphone','basicDoubleTap','doubleTapSlots','earDetection')){
            $pbValues=@($pbValue.$pbPhase.$pbName)
            if($pbValues.Count -eq 1 -and $null -eq $pbValues[0]){continue}
            if($pbValues.Count -ne 4 -or @($pbValues | Where-Object {($_ -isnot [int] -and $_ -isnot [long]) -or $_ -lt 0 -or $_ -gt 255}).Count){throw 'Protocol result contains invalid public configuration fields.'}
            $pbClean[$pbPhase][$pbName]=[int[]]$pbValues
        }
    }
    foreach($pbIssue in @($pbValue.cleanup.errors)){
        if($null -eq $pbIssue){continue}
        if([string]$pbIssue.stage -match '^[A-Za-z0-9_.-]{1,100}$' -and [string]$pbIssue.kind -match '^[A-Za-z0-9_.-]{1,100}$'){
            $pbClean.cleanup.errors+=@([ordered]@{stage=[string]$pbIssue.stage;kind=[string]$pbIssue.kind})
        }
    }
    if($pbValue.receivedPacketTypes){
        foreach($pbProperty in @($pbValue.receivedPacketTypes.PSObject.Properties | Select-Object -First 32)){
            if($pbProperty.Name -match '^([0-9a-f]{4}:[0-9]{1,4}|other)$' -and $pbProperty.Value -is [int] -and $pbProperty.Value -ge 0 -and $pbProperty.Value -le 10000){
                $pbClean.receivedPacketTypes[$pbProperty.Name]=[int]$pbProperty.Value
            }
        }
    }
    if($pbValue.receivedControlIds){
        foreach($pbProperty in @($pbValue.receivedControlIds.PSObject.Properties | Select-Object -First 256)){
            if($pbProperty.Name -match '^[0-9a-f]{2}$' -and $pbProperty.Value -is [int] -and $pbProperty.Value -ge 0 -and $pbProperty.Value -le 10000){$pbClean.receivedControlIds[$pbProperty.Name]=[int]$pbProperty.Value}
        }
    }
    if($pbValue.errorKind -and [string]$pbValue.errorKind -match '^[A-Za-z0-9_.-]{1,100}$'){$pbClean.errorKind=[string]$pbValue.errorKind}
    [pscustomobject]$pbClean
}

$pbMutex=$null;$pbLockHeld=$false;$pbResultStream=$null;$pbJournalStream=$null;$pbChild=$null
$pbRootAdded=$false;$pbPublisherAdded=$false;$pbSwapAttempted=$false;$pbStatus=$null
try {
    $pbMutex=[Threading.Mutex]::new($false,'Global\PodBridge.BluetoothTransport.v1')
    try{$pbLockHeld=$pbMutex.WaitOne(0)}catch [Threading.AbandonedMutexException]{$pbLockHeld=$true}
    if(!$pbLockHeld){throw 'Another PodBridge Bluetooth transport transaction is active.'}
    # Check recovery under the machine-wide lock, before creating this run's state.
    Assert-PbPriorRecovery
    $pbAudioPreparation=Read-PbAudioPreparation
    $ResultPath=Resolve-PbResultPath $ResultPath
    Assert-PbMetadata
    foreach($pbFile in @($pbPython,$pbProtocolScript,$pbSwapScript,(Join-Path $pbRoot 'extract_proximity_keys.py'))){if(!(Test-Path -LiteralPath $pbFile -PathType Leaf)){throw 'A reviewed local runtime/script dependency is missing.'}}
    try{$pbBond=Get-Content -LiteralPath $pbBondPath -Raw | ConvertFrom-Json}catch{throw 'The existing reviewed bond could not be read; its contents are not displayed.'}
    if($pbBond.deviceAddress -ine $pbTargetAddress -or $pbBond.adapterAddress -ine $pbAdapterAddress -or [string]$pbBond.linkKey -notmatch '^[0-9a-fA-F]{32}$'){
        throw 'The existing bond does not describe the exact reviewed radio and AirPods.'
    }
    Remove-Variable pbBond
    $pbBefore=Get-PbOriginalRadio
    $pbSecureBefore=Read-PbSecureBoot
    $pbRunId=[Guid]::NewGuid().ToString('N')
    $pbRunDirectory=Join-Path $pbStateRoot ('aap-transaction-'+$pbRunId)
    $pbJournalPath=Join-Path $pbRunDirectory 'transaction.json'
    $pbStatePath=Join-Path $pbRunDirectory 'bluetooth-configuration.json'
    $pbProtocolPath=$ResultPath+'.protocol.json'
    Assert-PbNoReparseAncestor $pbJournalPath
    if(Test-Path -LiteralPath $pbRunDirectory){throw 'A transaction directory already exists; refusing reuse.'}
    $null=New-Item -ItemType Directory -Path $pbRunDirectory
    $null=New-Item -ItemType Directory -Path ([IO.Path]::GetDirectoryName($ResultPath)) -Force
    # CreateNew streams reserve ownership: no existing result/journal is replaced.
    $pbResultStream=[IO.File]::Open($ResultPath,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::Read)
    $pbJournalStream=[IO.File]::Open($pbJournalPath,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::Read)
    $pbRootCert='Cert:\LocalMachine\Root\'+$pbCertThumb
    $pbPublisherCert='Cert:\LocalMachine\TrustedPublisher\'+$pbCertThumb
    $pbRootExisted=Test-Path -LiteralPath $pbRootCert
    $pbPublisherExisted=Test-Path -LiteralPath $pbPublisherCert
    $pbStatus=[ordered]@{
        transactionKind='PodBridge-AAP-configuration';version=1;runId=$pbRunId;startedAt=(Get-Date).ToString('o');updatedAt=$null;finishedAt=$null
        mode=$Mode;microphone=if($Mode -eq 'ApplyMicrophone'){$Microphone}else{$null};stage='preflight';resultPath=$ResultPath
        tapLeft=if($Mode -eq 'ApplyDoubleTap'){$TapLeft}else{$null};tapRight=if($Mode -eq 'ApplyDoubleTap'){$TapRight}else{$null};firstTapIsRight=if($Mode -eq 'ApplyDoubleTap'){!$FirstTapIsLeft}else{$null}
        recoveryStatePath=$pbStatePath;transactionJournalPath=$pbJournalPath;protocolResultPath=$pbProtocolPath
        deviceAddress=$pbTargetAddress;adapterAddress=$pbAdapterAddress;before=$pbBefore;afterRestore=$null
        success=$false;readCompleted=$false;configurationConfirmed=$false;protocolConfirmed=$false;protocolSessionSucceeded=$false;protocolExitCode=$null;protocol=$null
        driverChangeAttempted=$false;safeToResumeBluetooth=$false;driverSwapAttempted=$false;driverWasTemporarilyChanged=$false;driverRestored=$false;originalDriverVerified=$false;temporaryPackageCleanupComplete=$false
        rollbackBackup=$null;rollbackBackupInf=$null;rollbackBackupInfSha256=$null;reviewedScriptHashes=[ordered]@{}
        processId=$null;processClosed=$true;processCloseError=$null;childOutputSuppressed=$true
        secureBootBefore=$pbSecureBefore;secureBootAfter=$null;secureBootUnchanged=$false;rebootRequested=$false;rebootPerformed=$false
        metadataCertificateInitiallyInRoot=$pbRootExisted;metadataCertificateInitiallyInPublisher=$pbPublisherExisted
        metadataCertificatesAdded=@();metadataCertificatesRemoved=@();metadataCertificateRemoved=$false;metadataCertificateCleanupComplete=$false
        recoveryRequired=$true;error=$null;errorKind=$null;restoreError=$null;cleanupError=$null
        noKeysExported=$true;noPairingAttempted=$true;privateFilesModified=$false
        priorRecoveryReview=$script:pbPriorRecoveryReview
        audioPreparation=$pbAudioPreparation
    }
    try {
        Write-PbProgress
        foreach($pbFile in @($pbProtocolScript,$pbSwapScript,(Join-Path $pbRoot 'extract_proximity_keys.py'))){$pbStatus.reviewedScriptHashes[[IO.Path]::GetFileName($pbFile)]=(Get-FileHash -LiteralPath $pbFile -Algorithm SHA256).Hash}
        # Export/hash the original Intel package before importing metadata trust
        # or invoking the existing transport-swap helper.
        $pbBackup=Join-Path $pbRunDirectory 'original-intel-preflight'
        $null=New-Item -ItemType Directory -Path $pbBackup
        $pbExport=@(& (Join-Path $env:WINDIR 'System32\pnputil.exe') /export-driver $pbOriginalInf $pbBackup 2>&1 | ForEach-Object {$_.ToString()})
        if($LASTEXITCODE -ne 0){throw 'Original Intel package export failed before transport changes.'}
        $pbBackupCandidates=@(Get-ChildItem -LiteralPath $pbBackup -Filter '*.inf' -File -Recurse)
        if($pbBackupCandidates.Count -ne 1){throw 'Original package export did not yield exactly one rollback INF.'}
        $pbOriginalHash=(Get-FileHash -LiteralPath (Join-Path $env:WINDIR ('INF\'+$pbOriginalInf)) -Algorithm SHA256).Hash
        $pbBackupHash=(Get-FileHash -LiteralPath $pbBackupCandidates[0].FullName -Algorithm SHA256).Hash
        if($pbBackupHash -ine $pbOriginalHash){throw 'Exported original Intel INF does not match the active original package.'}
        $pbStatus.rollbackBackup=$pbBackup;$pbStatus.rollbackBackupInf=$pbBackupCandidates[0].FullName;$pbStatus.rollbackBackupInfSha256=$pbBackupHash
        $pbStatus.stage='rollback-exported';Write-PbProgress
        Assert-PbMetadata
        if(!$pbRootExisted){$null=Import-Certificate -FilePath (Join-Path $pbPackage 'PodBridgeKeyUsb.cer') -CertStoreLocation Cert:\LocalMachine\Root;$pbRootAdded=$true;$pbStatus.metadataCertificatesAdded+=@('LocalMachine/Root');Write-PbProgress}
        if(!$pbPublisherExisted){$null=Import-Certificate -FilePath (Join-Path $pbPackage 'PodBridgeKeyUsb.cer') -CertStoreLocation Cert:\LocalMachine\TrustedPublisher;$pbPublisherAdded=$true;$pbStatus.metadataCertificatesAdded+=@('LocalMachine/TrustedPublisher');Write-PbProgress}
        foreach($pbFile in @($pbProtocolScript,$pbSwapScript,(Join-Path $pbRoot 'extract_proximity_keys.py'))){if((Get-FileHash -LiteralPath $pbFile -Algorithm SHA256).Hash -ine $pbStatus.reviewedScriptHashes[[IO.Path]::GetFileName($pbFile)]){throw 'A reviewed local script changed during preflight.'}}
        $pbStatus.stage='temporarily-switching-radio';$pbStatus.driverChangeAttempted=$true;$pbStatus.driverSwapAttempted=$true;$pbSwapAttempted=$true;Write-PbProgress
        & $pbSwapScript -Mode Install -ReleaseAirPodsAudio -StatePath $pbStatePath | Out-Null
        $pbSwapRecord=Get-Content -LiteralPath $pbStatePath -Raw | ConvertFrom-Json
        if($pbSwapRecord.stage -ne 'winusb-active'){throw 'Temporary WinUSB activation was not confirmed.'}
        $pbStatus.driverWasTemporarilyChanged=$true
        $pbStatus.stage='configuring-aap';Write-PbProgress
        $pbArgs=@($pbProtocolScript,'--transport','usb:8087:0026','--device-address',$pbTargetAddress,'--link-key-file',$pbBondPath,'--output',$pbProtocolPath)
        if($Mode -eq 'ApplyMicrophone'){$pbArgs+=@('--microphone',$Microphone,'--apply','--claim-ownership')}
        if($Mode -eq 'ApplyDoubleTap'){
            $pbFirst=if($FirstTapIsLeft){$TapLeft}else{$TapRight}
            $pbSecond=if($FirstTapIsLeft){$TapRight}else{$TapLeft}
            $pbArgs+=@('--tap-first',$pbFirst,'--tap-second',$pbSecond,'--allow-tap-calibration','--apply','--claim-ownership')
        }
        $pbStart=[Diagnostics.ProcessStartInfo]::new()
        $pbStart.FileName=$pbPython;$pbStart.WorkingDirectory=$pbRoot
        $pbStart.Arguments=($pbArgs | ForEach-Object {ConvertTo-PbNativeArgument $_}) -join ' '
        $pbStart.UseShellExecute=$false;$pbStart.CreateNoWindow=$true;$pbStart.RedirectStandardOutput=$true;$pbStart.RedirectStandardError=$true
        $pbChild=[Diagnostics.Process]::new();$pbChild.StartInfo=$pbStart
        if(!$pbChild.Start()){throw 'The exact reviewed Python child did not start.'}
        $null=$pbChild.Handle;$pbStatus.processId=$pbChild.Id;$pbStatus.processClosed=$false;Write-PbProgress
        # Drain without retaining arbitrary subprocess output, even on failure.
        # Only the allowlisted public protocol JSON is exposed to the caller.
        $pbDrainOut=$pbChild.StandardOutput.BaseStream.CopyToAsync([IO.Stream]::Null)
        $pbDrainError=$pbChild.StandardError.BaseStream.CopyToAsync([IO.Stream]::Null)
        if(!$pbChild.WaitForExit(120000)){throw 'Bounded AAP operation timed out; finally will close its exact child before restoration.'}
        $pbStatus.processClosed=$true;$pbStatus.protocolExitCode=$pbChild.ExitCode
        $pbStatus.protocol=Read-PbProtocolResult
        $pbStatus.protocolSessionSucceeded=$pbChild.ExitCode -eq 0 -and $pbStatus.protocol.success -eq $true -and $pbStatus.protocol.cleanup.transportClosed
        $pbStatus.readCompleted=$Mode -eq 'Read' -and $pbStatus.protocolSessionSucceeded -and !$pbStatus.protocol.writeAttempted -and !$pbStatus.protocol.writeSent
        $pbStatus.configurationConfirmed=$Mode -in @('ApplyMicrophone','ApplyDoubleTap') -and $pbStatus.protocolSessionSucceeded -and $pbStatus.protocol.confirmed -eq $true
        $pbStatus.protocolConfirmed=$pbStatus.configurationConfirmed
        if(($Mode -eq 'Read' -and !$pbStatus.readCompleted) -or ($Mode -ne 'Read' -and !$pbStatus.configurationConfirmed)){
            throw 'The requested AAP operation was not confirmed; a write may have been sent even when confirmation failed.'
        }
    } catch {$pbStatus.errorKind=$_.Exception.GetType().Name;$pbStatus.error=$_.Exception.Message}
    finally {
        # Never restore while the exact child might still own USB.
        Stop-PbOwnedChild
        if($pbStatus.processClosed){
            try {
                $pbStatus.stage='restoring-intel-radio';Write-PbProgress
                if($pbSwapAttempted -and (Test-Path -LiteralPath $pbStatePath)){
                    $pbSaved=Get-Content -LiteralPath $pbStatePath -Raw | ConvertFrom-Json
                    if(Test-PbTransportNeverInstalled $pbSaved){
                        # Release can fail before any binding/filter mutation. Verify
                        # the untouched original devices instead of rebinding the
                        # already-active Intel INF and provoking a restart request.
                        $null=Get-PbOriginalRadio
                        $pbExactAudio='BTHENUM\{0000110B-0000-1000-8000-00805F9B34FB}_VID&0001004C_PID&200F\7&90018EE&0&9C648B93C784_C00000000'
                        $pbAudioNow=Get-PnpDevice -InstanceId $pbExactAudio -PresentOnly
                        $pbAudioCode=(Get-PnpDeviceProperty -InstanceId $pbExactAudio -KeyName DEVPKEY_Device_ProblemCode).Data
                        if($pbAudioNow.Status -ne 'OK' -or $pbAudioCode -ne 0){throw 'Original audio health is not verified after the stopped release.'}
                        $pbSaved.stage='restored';$pbSaved.restoredAt=(Get-Date).ToString('o')
                        $pbSaved | Add-Member -NotePropertyName noDriverRebindRequired -NotePropertyValue $true -Force
                        $pbSaved | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath ($pbStatePath+'.verified.tmp') -Encoding UTF8
                        Move-Item -LiteralPath ($pbStatePath+'.verified.tmp') -Destination $pbStatePath -Force
                    }elseif($pbSaved.stage -ne 'restored'){& $pbSwapScript -Mode Restore -StatePath $pbStatePath | Out-Null}
                    $pbSaved=Get-Content -LiteralPath $pbStatePath -Raw | ConvertFrom-Json
                    if($pbSaved.stage -ne 'restored'){throw 'The swap helper did not confirm exact driver/filter/audio recovery.'}
                    $pbStatus.rebootRequested=$pbSaved.installNativeResult.RebootRequired -eq $true -or $pbSaved.restoreNativeResult.RebootRequired -eq $true
                    $pbStatus.temporaryPackageCleanupComplete=!$pbSaved.temporaryInf -or !(Test-Path -LiteralPath (Join-Path $env:WINDIR ('INF\'+$pbSaved.temporaryInf)))
                }else{$pbStatus.temporaryPackageCleanupComplete=$true}
                $pbStatus.afterRestore=Get-PbOriginalRadio
                $pbStatus.originalDriverVerified=$true;$pbStatus.driverRestored=$true
            }catch{$pbStatus.restoreError=$_.Exception.Message}
        }else{$pbStatus.restoreError='Python USB ownership is not closed; recovery state and metadata trust were retained.'}
        # Preserve pre-existing trust. Remove only entries this run imported,
        # after original driver/filter health has been verified.
        if($pbStatus.driverRestored -and $pbStatus.processClosed){
            try{
                if($pbRootAdded){if(Test-Path -LiteralPath $pbRootCert){Remove-Item -LiteralPath $pbRootCert -Force};if(Test-Path -LiteralPath $pbRootCert){throw 'This-run root metadata certificate remains.'};$pbStatus.metadataCertificatesRemoved+=@('LocalMachine/Root')}
                if($pbPublisherAdded){if(Test-Path -LiteralPath $pbPublisherCert){Remove-Item -LiteralPath $pbPublisherCert -Force};if(Test-Path -LiteralPath $pbPublisherCert){throw 'This-run publisher metadata certificate remains.'};$pbStatus.metadataCertificatesRemoved+=@('LocalMachine/TrustedPublisher')}
                $pbStatus.metadataCertificateCleanupComplete=$true;$pbStatus.metadataCertificateRemoved=$true
            }catch{$pbStatus.cleanupError=$_.Exception.Message}
        }
        try{$pbStatus.secureBootAfter=Read-PbSecureBoot;$pbStatus.secureBootUnchanged=$pbStatus.secureBootAfter -eq $pbStatus.secureBootBefore}catch{$pbStatus.cleanupError='Secure Boot final readback could not be verified.'}
        $pbStatus.recoveryRequired=!$pbStatus.processClosed -or !$pbStatus.driverRestored -or !$pbStatus.metadataCertificateCleanupComplete -or !$pbStatus.temporaryPackageCleanupComplete -or !$pbStatus.secureBootUnchanged -or $pbStatus.rebootRequested
        $pbStatus.safeToResumeBluetooth=(!$pbSwapAttempted) -or ($pbStatus.driverRestored -and $pbStatus.processClosed)
        $pbStatus.success=(!$pbStatus.recoveryRequired) -and (($Mode -eq 'Read' -and $pbStatus.readCompleted) -or ($Mode -in @('ApplyMicrophone','ApplyDoubleTap') -and $pbStatus.configurationConfirmed))
        $pbStatus.stage=if($pbStatus.recoveryRequired){'recovery-required'}elseif($pbStatus.success){'complete'}elseif($pbSwapAttempted){'stopped-restored'}else{'preflight-stopped'}
        $pbStatus.finishedAt=(Get-Date).ToString('o')
        Write-PbProgress
    }
 } catch {
    # A failure before the transaction status exists cannot have imported trust
    # or called Install. Leave an explicit result when the validated caller path permits it.
    if($null -eq $pbStatus -and !$pbSwapAttempted){
        try {
            $pbEarlyResult=Resolve-PbResultPath $ResultPath
            $pbOriginalHealthy=$false
            try { $null=Get-PbOriginalRadio; $pbOriginalHealthy=$true } catch { }
            $pbEarly=[ordered]@{success=$false;stage='preflight-stopped';driverChangeAttempted=$false;safeToResumeBluetooth=$pbOriginalHealthy;driverRestored=$pbOriginalHealthy;configurationConfirmed=$false;error='AAP preflight did not complete; no transport change or configuration write was attempted.';noKeysExported=$true;noPairingAttempted=$true;rebootPerformed=$false}
            $null=New-Item -ItemType Directory -Path ([IO.Path]::GetDirectoryName($pbEarlyResult)) -Force
            $pbEarlyBytes=[Text.UTF8Encoding]::new($false).GetBytes(($pbEarly | ConvertTo-Json -Depth 4))
            $pbEarlyStream=[IO.File]::Open($pbEarlyResult,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::Read)
            try { $pbEarlyStream.Write($pbEarlyBytes,0,$pbEarlyBytes.Length); $pbEarlyStream.Flush($true) } finally { $pbEarlyStream.Dispose() }
        } catch { }
    }
    throw
} finally {
    if($null -ne $pbChild){$pbChild.Dispose()}
    if($null -ne $pbResultStream){$pbResultStream.Dispose()}
    if($null -ne $pbJournalStream){$pbJournalStream.Dispose()}
    if($pbLockHeld){$pbMutex.ReleaseMutex()}
    if($null -ne $pbMutex){$pbMutex.Dispose()}
}
if($null -eq $pbStatus -or !$pbStatus.success){exit 1}
