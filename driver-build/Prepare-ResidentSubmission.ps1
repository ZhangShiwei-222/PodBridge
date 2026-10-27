[CmdletBinding()]
param([string]$OutputDirectory='')
$ErrorActionPreference='Stop'
if(!$OutputDirectory){$OutputDirectory=Join-Path $PSScriptRoot ('resident-submission\'+(Get-Date -Format yyyyMMdd-HHmmssfff))}
$output=[IO.Path]::GetFullPath($OutputDirectory)
if(Test-Path -LiteralPath $output){throw 'Output directory must be new. Existing submissions are never overwritten.'}
$package=Join-Path $PSScriptRoot 'hardware-test'
$manifest=Get-Content -LiteralPath (Join-Path $package 'package-manifest.json') -Raw|ConvertFrom-Json
if($manifest.stage -ne 'unsigned-hardware-review' -or $manifest.abi -ne '1.2' -or $manifest.hardwareValidated){throw 'Expected the explicit unsigned, unvalidated review package.'}
foreach($item in $manifest.files){
    if($item.name -notin @('OpenAapTransport.sys','OpenAapTransport.inf','openaaptransport.cat')){throw 'Unexpected package file.'}
    if((Get-FileHash -LiteralPath (Join-Path $package $item.name) -Algorithm SHA256).Hash -ne $item.sha256){throw 'Package hash mismatch.'}
}
if(@($manifest.files).Count -ne 3 -or @($manifest.files.name|Select-Object -Unique).Count -ne 3){throw 'Incomplete package manifest.'}
$pdb=Join-Path $PSScriptRoot 'OpenAapTransport\bin\x64\Release\OpenAapTransport.pdb'
if(!(Test-Path -LiteralPath $pdb)){throw 'Symbols missing.'}
$stage=Join-Path $output 'input'; New-Item -ItemType Directory -Path $stage -Force|Out-Null
foreach($item in $manifest.files){Copy-Item -LiteralPath (Join-Path $package $item.name) -Destination $stage}
Copy-Item -LiteralPath $pdb -Destination $stage
$names=@('OpenAapTransport.inf','OpenAapTransport.sys','OpenAapTransport.pdb','openaaptransport.cat')
$ddf=@('.OPTION EXPLICIT','.Set Cabinet=on','.Set Compress=on','.Set CompressionType=MSZIP',
    '.Set CabinetNameTemplate=PodBridgeAap.cab',('.Set DiskDirectory1="'+$output+'"'),'.Set DestinationDir=PodBridgeAap')
foreach($name in $names){$ddf+='"'+(Join-Path $stage $name)+'" "'+$name+'"'}
$ddfPath=Join-Path $output 'PodBridgeAap.ddf'; [IO.File]::WriteAllLines($ddfPath,$ddf,[Text.Encoding]::ASCII)
& "$env:WINDIR\System32\makecab.exe" /F $ddfPath | Out-Null
if($LASTEXITCODE -ne 0){throw 'CAB generation failed.'}
$cab=Join-Path $output 'PodBridgeAap.cab'
$verify=Join-Path $output 'verify'; New-Item -ItemType Directory -Path $verify|Out-Null
& "$env:WINDIR\System32\expand.exe" '-F:*' $cab $verify | Out-Null
if($LASTEXITCODE -ne 0){throw 'CAB extraction verification failed.'}
$extracted=@(Get-ChildItem -LiteralPath $verify -Recurse -File)
if($extracted.Count -ne $names.Count){throw 'Unexpected CAB content count.'}
foreach($name in $names){
    $file=@($extracted|Where-Object {$_.Name -ceq $name})
    if($file.Count -ne 1 -or (Get-FileHash -LiteralPath $file[0].FullName -Algorithm SHA256).Hash -ne (Get-FileHash -LiteralPath (Join-Path $stage $name) -Algorithm SHA256).Hash){throw 'CAB content mismatch.'}
}
$result=[ordered]@{createdAt=(Get-Date).ToString('o');artifact=$cab;cabSha256=(Get-FileHash -LiteralPath $cab -Algorithm SHA256).Hash;files=$names;extractedHashesVerified=$true;kernelDriverBuilt=$true;kernelDriverHardwareValidated=$false;cabSigned=$false;microsoftSigned=$false;readyToUpload=$false;missing=@('EV signature on the CAB and Hardware Developer Program submission identity','Microsoft returned signature and package policy verification','Resident broker and AAP/audio coexistence validation');systemChanges=$false;noKeysIncluded=$true}
[IO.File]::WriteAllText((Join-Path $output 'submission-status.json'),($result|ConvertTo-Json -Depth 5))
$result|ConvertTo-Json -Depth 5
