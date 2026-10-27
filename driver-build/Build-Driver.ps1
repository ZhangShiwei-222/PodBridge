[CmdletBinding()]
param([ValidateSet('Build','Analyze')][string]$Mode='Build')
$ErrorActionPreference='Stop'
$pbBuildRoot=$PSScriptRoot
$pbMsbuild='D:\dev\VS\MSBuild\Current\Bin\amd64\MSBuild.exe'
$pbSpectre=Join-Path $pbBuildRoot 'integration\SpectreX64\Contents\VC\Tools\MSVC\14.40.33807\lib\spectre\x64'
$pbArgs=@((Join-Path $pbBuildRoot 'OpenAapTransport\OpenAapTransport.vcxproj'),'/t:Rebuild','/p:Configuration=Release','/p:Platform=x64',('/p:VCTargetsPath='+$pbBuildRoot+'\vc-targets\'),('/p:VC_LibraryPath_VC_Desktop_CurrentPlatform_spectre='+$pbSpectre),('/p:VC_LibraryPath_VC_OneCore_CurrentPlatform_spectre='+$pbSpectre),'/p:SignMode=Off','/p:EnableTestSign=false','/v:minimal','/nologo',('/flp:logfile='+$pbBuildRoot+'\driver-'+$Mode.ToLower()+'.log;encoding=UTF-8;verbosity=normal'))
if($Mode -eq 'Analyze') { $pbArgs+='/p:RunCodeAnalysis=true' }
& $pbMsbuild @pbArgs
if($LASTEXITCODE -ne 0) { throw ('Driver build failed, exit '+$LASTEXITCODE) }
$pbLog=Join-Path $pbBuildRoot ('driver-'+$Mode.ToLower()+'.log')
if(Select-String -LiteralPath $pbLog -Pattern '\bwarning C\d+' -Quiet){throw 'Driver compiler/static analysis reported warnings. Inspect the build log before packaging.'}
$pbSys=Join-Path $pbBuildRoot 'OpenAapTransport\bin\x64\Release\OpenAapTransport.sys'
$pbSignature=Get-AuthenticodeSignature -LiteralPath $pbSys
if($pbSignature.Status -ne 'NotSigned'){throw 'Expected an unsigned offline artifact; signing is a separate deployment stage.'}
Get-FileHash -LiteralPath $pbSys -Algorithm SHA256
