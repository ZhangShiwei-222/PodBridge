[CmdletBinding()]
param([Parameter(Mandatory=$true)][string]$DeviceAddress,[Parameter(Mandatory=$true)][string]$PrivateDirectory)
$ErrorActionPreference='Stop'
if(-not ([Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)){throw 'An elevated process is required.'}
$pbTaskName='PodBridge-ReadPairKey-'+[Guid]::NewGuid().ToString('N')
$pbHelper=Join-Path $PSScriptRoot 'Export-PairingKey-System.ps1'
$pbArguments='-NoProfile -ExecutionPolicy Bypass -File "'+$pbHelper+'" -DeviceAddress "'+$DeviceAddress+'" -PrivateDirectory "'+$PrivateDirectory+'"'
$pbAction=New-ScheduledTaskAction -Execute "$env:WINDIR\System32\WindowsPowerShell\v1.0\powershell.exe" -Argument $pbArguments
$pbPrincipal=New-ScheduledTaskPrincipal -UserId 'SYSTEM' -LogonType ServiceAccount -RunLevel Highest
try{
    Register-ScheduledTask -TaskName $pbTaskName -Action $pbAction -Principal $pbPrincipal | Out-Null
    Start-ScheduledTask -TaskName $pbTaskName
    $pbDeadline=(Get-Date).AddSeconds(20)
    $pbStatusPath=Join-Path $PrivateDirectory 'pairing-export-status.json'
    do{
        Start-Sleep -Milliseconds 300
        if(Test-Path -LiteralPath $pbStatusPath){break}
    }while((Get-Date) -lt $pbDeadline)
    if(!(Test-Path -LiteralPath $pbStatusPath)){throw 'The one-shot SYSTEM registry reader did not finish within 20 seconds.'}
    $pbStatus=Get-Content -LiteralPath $pbStatusPath -Raw | ConvertFrom-Json
    if(!$pbStatus.success){throw $pbStatus.error}
}finally{
    Stop-ScheduledTask -TaskName $pbTaskName -ErrorAction SilentlyContinue
    Unregister-ScheduledTask -TaskName $pbTaskName -Confirm:$false -ErrorAction SilentlyContinue
}
