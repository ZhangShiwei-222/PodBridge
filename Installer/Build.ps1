$ErrorActionPreference='Stop'
$base=Split-Path -Parent $PSScriptRoot
$version=([xml](Get-Content -Raw (Join-Path $base 'PodBridge.csproj'))).SelectSingleNode("//Version").InnerText
$exe=Join-Path $base "dist\PodBridge-$version-win-x64.exe"
$out=Join-Path $base "dist\PodBridge-$version-Setup-x64.exe"
$hash=(Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash
$data=Join-Path $base 'dist\Payload.cs'
('internal static class Payload { internal const string Hash="'+$hash+'"; }') | Set-Content -Encoding ascii $data
& "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /target:winexe /platform:x64 /codepage:65001 /optimize+ "/win32icon:$base\Assets\PodBridge.ico" "/resource:$exe,PodBridge.exe" "/out:$out" "$PSScriptRoot\Setup.cs" $data
if($LASTEXITCODE -ne 0){throw "Installer compilation failed"}
