# SPDX-License-Identifier: MIT
param([Parameter(Mandatory=$true)][string]$PayloadDirectory,[string]$Makensis='E:\Codex\Programs\LocalMedia-NSIS\makensis.exe',[switch]$ReadOnlyTransportProbe)
$ErrorActionPreference='Stop'
$root=Split-Path -Parent $PSScriptRoot
$payload=[IO.Path]::GetFullPath($PayloadDirectory)
if(![IO.Path]::GetPathRoot($payload).Equals('E:\',[StringComparison]::OrdinalIgnoreCase)){throw 'Helper output must remain on E:.'}
$package=Join-Path $payload 'Unfolva.Shell.personal.msix'
if(!(Test-Path -LiteralPath $package)){throw 'Personal identity package missing.'}
$output=Join-Path $payload $(if($ReadOnlyTransportProbe){'integration\Unfolva.IdentityTransportProbe.exe'}else{'integration\Unfolva.IdentitySetup.exe'})
$hash=(Get-FileHash -LiteralPath $package -Algorithm SHA256).Hash
$env:TEMP='E:\Codex\Temp';$env:TMP=$env:TEMP
$script=Join-Path $root 'scripts\register-personal-identity.ps1'
# Keep privileged script bytes in the helper and its child process environment.
# No elevated PowerShell script is extracted to a user-writable temporary path.
$scriptBytes=[Text.Encoding]::UTF8.GetBytes([IO.File]::ReadAllText($script))
$scriptBase64=[Convert]::ToBase64String($scriptBytes)
$chunks=@(for($offset=0;$offset -lt $scriptBase64.Length;$offset+=512){$scriptBase64.Substring($offset,[Math]::Min(512,$scriptBase64.Length-$offset))})
if(!$chunks.Count -or $chunks.Count -gt 128){throw 'Embedded identity script exceeds the bounded transport size.'}
$wrapper='$s=-join(0..$env:UFC|%{[Environment]::GetEnvironmentVariable("UFS$_")});&([scriptblock]::Create([text.encoding]::UTF8.GetString([convert]::FromBase64String($s)))) -Action $env:UFA -InstallDirectory $env:UFI -ExpectedUserSid $env:UFU -ExpectedPackageSha256 $env:UFH'
$wrapperBase64=[Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($wrapper))
if($wrapperBase64.Length+256 -ge 1024){throw 'Encoded helper command exceeds the conservative NSIS string bound.'}
$work=Join-Path $env:TEMP ('Unfolva-IdentityHelper-Build-'+[guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work|Out-Null
$include=Join-Path $work 'identity-script.nsh'
$lines=[Collections.Generic.List[string]]::new()
$lines.Add('!define IDENTITY_WRAPPER "'+$wrapperBase64+'"')
$lines.Add('!macro UnfolvaEmbeddedIdentityEnvironment')
$lines.Add(' !insertmacro UnfolvaIdentityEnv "UFC" "'+($chunks.Count-1)+'"')
for($index=0;$index -lt $chunks.Count;$index++){$lines.Add(' !insertmacro UnfolvaIdentityEnv "UFS'+$index+'" "'+$chunks[$index]+'"')}
$lines.Add('!macroend')
[IO.File]::WriteAllLines($include,$lines,[Text.UTF8Encoding]::new($true))
Push-Location (Join-Path $root 'installer')
try{
 $compilerArgs=@('/INPUTCHARSET','UTF8','/V2',"/DOUTPUT_FILE=$output","/DPACKAGE_HASH=$hash","/DEMBEDDED_SCRIPT_INCLUDE=$include","/DICON_FILE=$(Join-Path $root 'assets\unfolva-icons\unfolva.ico')")
 if($ReadOnlyTransportProbe){$compilerArgs+='/DTRANSPORT_READONLY_PROBE'}
 & $Makensis @compilerArgs IdentitySetup.nsi
 if($LASTEXITCODE){throw 'Native identity helper compilation failed.'}
 $metadata=[ordered]@{schemaVersion=1;readOnlyProbe=[bool]$ReadOnlyTransportProbe;transport='Embedded UTF-8 script through private process environment; no temporary script file';scriptFileSha256=(Get-FileHash -LiteralPath $script).Hash;chunkCount=$chunks.Count;chunkCharacters=512;wrapperBase64=$wrapperBase64;conservativeCommandCharacters=$wrapperBase64.Length+256;packageSha256=$hash;helperSha256=(Get-FileHash -LiteralPath $output).Hash}
 $metadataFile=if($ReadOnlyTransportProbe){'integration\identity-transport-probe.json'}else{'integration\identity-transport.json'}
 $metadata|ConvertTo-Json -Depth 4|Set-Content -LiteralPath (Join-Path $payload $metadataFile) -Encoding utf8
 [pscustomobject]@{file=$output;packageSha256=$hash;scriptSha256=$metadata.scriptFileSha256;transport=$metadata.transport;sha256=$metadata.helperSha256}
}finally{Pop-Location}
