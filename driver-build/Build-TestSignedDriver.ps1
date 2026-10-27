[CmdletBinding()]
param()
$ErrorActionPreference='Stop'
$pbPackage=Join-Path $PSScriptRoot 'test-signed'
$pbUnsigned=Join-Path $PSScriptRoot 'hardware-test'
$pbSourceManifest=Get-Content -LiteralPath (Join-Path $pbUnsigned 'package-manifest.json') -Raw | ConvertFrom-Json
foreach($pbFile in $pbSourceManifest.files){if((Get-FileHash -LiteralPath (Join-Path $pbUnsigned $pbFile.name) -Algorithm SHA256).Hash -ne $pbFile.sha256){throw 'Unsigned source package hash mismatch.'}}
New-Item -ItemType Directory -Path $pbPackage -Force | Out-Null
Copy-Item -LiteralPath (Join-Path $pbUnsigned 'OpenAapTransport.inf'),(Join-Path $pbUnsigned 'OpenAapTransport.sys') -Destination $pbPackage -Force
$pbSignTool=Join-Path $env:USERPROFILE '.nuget\packages\microsoft.windows.sdk.cpp\10.0.26100.1\c\bin\10.0.26100.0\x64\signtool.exe'
$pbInf2Cat=Join-Path $PSScriptRoot 'packages\Microsoft.Windows.WDK.x64.10.0.26100.6584\c\bin\10.0.26100.0\x86\Inf2Cat.exe'
$pbCert=$null
try{
    $pbCert=New-SelfSignedCertificate -Type CodeSigningCert -Subject 'CN=PodBridge AirPods2 Laboratory Driver' -CertStoreLocation Cert:\CurrentUser\My -KeyAlgorithm RSA -KeyLength 3072 -HashAlgorithm SHA256 -NotAfter (Get-Date).AddMonths(6) -KeyExportPolicy NonExportable
    Export-Certificate -Cert $pbCert -FilePath (Join-Path $pbPackage 'PodBridge-Test.cer') | Out-Null
    & $pbSignTool sign /fd SHA256 /s My /sha1 $pbCert.Thumbprint (Join-Path $pbPackage 'OpenAapTransport.sys')
    if($LASTEXITCODE -ne 0){throw 'SYS test signing failed.'}
    & $pbInf2Cat ('/driver:'+$pbPackage) /os:10_X64 /verbose
    if($LASTEXITCODE -ne 0){throw 'Signed SYS catalog generation failed.'}
    & $pbSignTool sign /fd SHA256 /s My /sha1 $pbCert.Thumbprint (Join-Path $pbPackage 'openaaptransport.cat')
    if($LASTEXITCODE -ne 0){throw 'CAT test signing failed.'}
    $pbFiles=@('OpenAapTransport.sys','OpenAapTransport.inf','openaaptransport.cat') | ForEach-Object {[ordered]@{name=$_;bytes=(Get-Item -LiteralPath (Join-Path $pbPackage $_)).Length;sha256=(Get-FileHash -LiteralPath (Join-Path $pbPackage $_) -Algorithm SHA256).Hash}}
    [ordered]@{stage='test-signed-not-yet-trusted';createdAt=(Get-Date).ToString('o');certificateThumbprint=$pbCert.Thumbprint;certificateSha256=(Get-FileHash -LiteralPath (Join-Path $pbPackage 'PodBridge-Test.cer') -Algorithm SHA256).Hash;abi='1.2';hardwareId=$pbSourceManifest.hardwareId;files=$pbFiles;installed=$false;hardwareValidated=$false} | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $pbPackage 'package-manifest.json') -Encoding UTF8
    Get-AuthenticodeSignature -LiteralPath (Join-Path $pbPackage 'OpenAapTransport.sys'),(Join-Path $pbPackage 'openaaptransport.cat') | Select-Object Path,Status,@{n='Thumbprint';e={$_.SignerCertificate.Thumbprint}}
    Write-Output 'A test-signed package and public certificate were created. No Root trust, boot-policy changes, or driver installation.'
}finally{
    if($pbCert){Remove-Item -LiteralPath ('Cert:\CurrentUser\My\'+$pbCert.Thumbprint) -DeleteKey -Force}
}
