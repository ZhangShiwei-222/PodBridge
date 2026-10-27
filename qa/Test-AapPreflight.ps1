$ErrorActionPreference='Stop'
$pbProject=[IO.Directory]::GetParent($PSScriptRoot).FullName
$pbRoot=Join-Path $pbProject 'key-tools'
$pbStateRoot=Join-Path $pbRoot 'state'
$pbInstance='USB\VID_8087&PID_0026\5&1AD26142&0&14'
$pbHardware='USB\VID_8087&PID_0026'
$pbOriginalInf='oem111.inf'
$pbCertThumb='F1D9BEF54BA0569E835F309A54FD2F234CFE2088'
$pbErrors=$null;$pbTokens=$null
$pbAst=[Management.Automation.Language.Parser]::ParseFile((Join-Path $pbRoot 'Invoke-AapConfiguration.ps1'),[ref]$pbTokens,[ref]$pbErrors)
if($pbErrors.Count){throw 'PowerShell parse failed.'}
foreach($pbFunction in $pbAst.FindAll({param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst]},$false)){
    . ([scriptblock]::Create($pbFunction.Extent.Text))
}
$pbChecks=0
function Assert-PbCase([bool]$Value,[string]$Name){if(!$Value){throw $Name};$script:pbChecks++}
Assert-PbCase (Test-PbTransportNeverInstalled ([pscustomobject]@{stage='backup-ready';installNativeResult=$null;restoreNativeResult=$null;temporaryInf=$null})) 'Untouched backup is recognized'
Assert-PbCase (!(Test-PbTransportNeverInstalled ([pscustomobject]@{stage='backup-ready';installNativeResult=$null;restoreNativeResult=@{RebootRequired=$true};temporaryInf=$null}))) 'Prior native restore cannot be relabeled untouched'
Assert-PbCase (!(Test-PbTransportNeverInstalled ([pscustomobject]@{stage='winusb-active';installNativeResult=@{Success=$true};restoreNativeResult=$null;temporaryInf='oem999.inf'}))) 'Installed transport requires actual recovery'
Assert-PbCase (!(Test-PbReviewedUninstalledFailure (Join-Path $pbStateRoot 'unknown/transaction.json')) ) 'Unknown failure never bypasses recovery'
# Actual reviewed files are checked read-only: both hashes, unchanged original
# INF, live radio/filter/audio health, Secure Boot and absent temporary trust.
Assert-PbCase (Test-PbReviewedUninstalledFailure (Join-Path $pbStateRoot 'aap-transaction-73b610c63b4f4ec3aa64036829f09616/transaction.json')) 'Reviewed historical failure and current original stack match'
Assert-PbCase ($script:pbPriorRecoveryReview.previousRebootFlagRetained -and !$script:pbPriorRecoveryReview.previousAttemptSucceeded) 'Historical reboot flag and failure retained'
[pscustomobject]@{passed=$pbChecks;driverChanges=$false;configurationWrites=$false} | ConvertTo-Json -Compress
