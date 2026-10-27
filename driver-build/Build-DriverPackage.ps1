[CmdletBinding()]
param()
$ErrorActionPreference='Stop'
$pbRoot=$PSScriptRoot
$pbBinary=Join-Path $pbRoot 'OpenAapTransport\bin\x64\Release'
$pbPackage=Join-Path $pbRoot 'hardware-test'
$pbWdk=Join-Path $pbRoot 'packages\Microsoft.Windows.WDK.x64.10.0.26100.6584\c'
$pbBuildLog=Join-Path $pbRoot 'driver-analyze.log'
if(!(Test-Path -LiteralPath $pbBuildLog) -or (Select-String -LiteralPath $pbBuildLog -Pattern '\bwarning C\d+|\berror C\d+' -Quiet)){throw 'A clean driver analysis log is required.'}
New-Item -ItemType Directory -Path $pbPackage -Force | Out-Null
Copy-Item -LiteralPath (Join-Path $pbBinary 'OpenAapTransport.sys') -Destination $pbPackage -Force
$pbInf=Get-Content -LiteralPath (Join-Path $pbBinary 'OpenAapTransport.inf') -Raw
$pbInf=$pbInf.Replace('OPENAAP\LAB_ONLY_DO_NOT_BIND','BTHENUM\{74ec2172-0bad-4d01-8f77-997b2be0722a}_VID&0001004c_PID&200f')
$pbInf=[regex]::Replace($pbInf,'(?m)^; Safety interlock:.*\r?\n; isolated hardware-test.*\r?\n','; Hardware review package: AirPods 2 AAP service only. No wildcard model binding.'+"`r`n")
$pbInf=[regex]::Replace($pbInf,'(?m)^; SYSTEM and the deterministic.*\r?\n; packaged,.*\r?\n','; Development ACL: SYSTEM and elevated administrators only. Desktop production needs a broker.'+"`r`n")
$pbInf=[regex]::Replace($pbInf,'(?m)^HKR,,Security,.*$','HKR,,Security,0x00000000,"D:P(A;;GA;;;SY)(A;;GA;;;BA)"')
$pbInf=[regex]::Replace($pbInf,'(?m)^ProviderName=.*$','ProviderName="PodBridge development"')
$pbInf=[regex]::Replace($pbInf,'(?m)^ManufacturerName=.*$','ManufacturerName="PodBridge development"')
$pbInf=[regex]::Replace($pbInf,'(?m)^DeviceDescription=.*$','DeviceDescription="PodBridge AirPods 2 AAP development transport"')
$pbInf=[regex]::Replace($pbInf,'(?m)^ServiceDescription=.*$','ServiceDescription="PodBridge AirPods 2 AAP development transport"')
[IO.File]::WriteAllText((Join-Path $pbPackage 'OpenAapTransport.inf'),$pbInf,[Text.Encoding]::Unicode)
& (Join-Path $pbWdk 'tools\10.0.26100.0\x64\infverif.exe') /w (Join-Path $pbPackage 'OpenAapTransport.inf')
if($LASTEXITCODE -ne 0){throw 'InfVerif failed.'}
& (Join-Path $pbWdk 'bin\10.0.26100.0\x86\Inf2Cat.exe') ('/driver:'+ $pbPackage) /os:10_X64 /verbose
if($LASTEXITCODE -ne 0){throw 'Inf2Cat failed.'}
$pbFiles=@('OpenAapTransport.sys','OpenAapTransport.inf','openaaptransport.cat') | ForEach-Object {
    $pbFile=Join-Path $pbPackage $_
    [ordered]@{name=$_;bytes=(Get-Item -LiteralPath $pbFile).Length;sha256=(Get-FileHash -LiteralPath $pbFile -Algorithm SHA256).Hash;signature=(Get-AuthenticodeSignature -LiteralPath $pbFile).Status.ToString()}
}
[ordered]@{createdAt=(Get-Date).ToString('o');stage='unsigned-hardware-review';abi='1.2';psm='0x1001';hardwareId='BTHENUM\{74ec2172-0bad-4d01-8f77-997b2be0722a}_VID&0001004c_PID&200f';acl='SYSTEM and elevated administrators';compilerAndAnalysisWarnings=0;installed=$false;hardwareValidated=$false;files=$pbFiles} | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $pbPackage 'package-manifest.json') -Encoding UTF8
Write-Output 'Review package created. No driver installed, loaded, signed, or trusted.'
