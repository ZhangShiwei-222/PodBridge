[CmdletBinding()]
param([Parameter(Mandatory=$true)][string]$DeviceAddress,[Parameter(Mandatory=$true)][string]$PrivateDirectory)
$ErrorActionPreference='Stop'
$pbDevice=($DeviceAddress -replace '[:-]','').ToLowerInvariant()
if($pbDevice -notmatch '^[0-9a-f]{12}$'){throw 'Invalid exact device address.'}
$pbResultPath=Join-Path $PrivateDirectory 'pairing-export-status.json'
$pbStatus=[ordered]@{success=$false;observedAt=(Get-Date).ToString('o');keyBytes=0;error=$null}
try{
    if([Security.Principal.WindowsIdentity]::GetCurrent().User.Value -ne 'S-1-5-18'){throw 'This bounded registry helper requires SYSTEM.'}
    $pbRoot=[Microsoft.Win32.Registry]::LocalMachine.OpenSubKey('SYSTEM\CurrentControlSet\Services\BTHPORT\Parameters\Keys')
    if(!$pbRoot){throw 'Bluetooth pairing-key store is unavailable.'}
    try{
        $pbFound=@()
        foreach($pbAdapterName in $pbRoot.GetSubKeyNames()){
            if($pbAdapterName -notmatch '^[0-9a-fA-F]{12}$'){continue}
            $pbAdapter=$pbRoot.OpenSubKey($pbAdapterName)
            try{
                if($pbAdapter.GetValueNames() -notcontains $pbDevice){continue}
                $pbKey=$pbAdapter.GetValue($pbDevice,$null,[Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)
                if($pbKey -isnot [byte[]] -or $pbKey.Length -ne 16){throw 'Selected classic link key is not exactly 16 bytes.'}
                $pbFound+=,[ordered]@{adapterAddress=($pbAdapterName.ToUpper() -replace '(..)(?=.)','$1:');deviceAddress=($pbDevice.ToUpper() -replace '(..)(?=.)','$1:');linkKey=([BitConverter]::ToString($pbKey) -replace '-','');linkKeyType=$null}
                [Array]::Clear($pbKey,0,$pbKey.Length)
            }finally{$pbAdapter.Dispose()}
        }
        if($pbFound.Count -ne 1){throw ('Expected one exact existing Windows classic link key; found '+$pbFound.Count+'. No pairing changes were made.')}
        $pbFound[0] | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $PrivateDirectory 'pairing-link-key.json') -Encoding UTF8
        $pbStatus.success=$true;$pbStatus.keyBytes=16
    }finally{$pbRoot.Dispose()}
}catch{$pbStatus.error=$_.Exception.Message}
$pbStatus | ConvertTo-Json | Set-Content -LiteralPath $pbResultPath -Encoding UTF8
if(!$pbStatus.success){exit 1}
