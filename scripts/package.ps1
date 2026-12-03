param(
 [string]$Makensis='E:\Codex\Programs\LocalMedia-NSIS\makensis.exe',
 [Parameter(Mandatory=$true)][string]$PayloadDirectory,
 [string]$OutputFile
)
$ErrorActionPreference='Stop'
$projectRoot=Split-Path -Parent $PSScriptRoot
$env:TEMP='E:\Codex\Temp';$env:TMP=$env:TEMP
$payload=[IO.Path]::GetFullPath($PayloadDirectory).TrimEnd('\')
if(!$OutputFile){$OutputFile=Join-Path $projectRoot 'artifacts\Unfolva-1.0.0-Personal-win-x64-Setup.exe'}
$OutputFile=[IO.Path]::GetFullPath($OutputFile)
foreach($path in @($payload,$OutputFile)){if(![IO.Path]::GetPathRoot($path).Equals('E:\',[StringComparison]::OrdinalIgnoreCase)){throw 'All packaging inputs and outputs must be on E:.'}}
foreach($name in @('Ideorin.Archiver.exe','Ideorin.Archiver.Worker.exe','Ideorin.Archiver.runtimeconfig.json','Unfolva.Shell.dll','build-info.json')){if(!(Test-Path -LiteralPath (Join-Path $payload $name))){throw "Missing payload file: $name"}}
$build=Get-Content -LiteralPath (Join-Path $payload 'build-info.json') -Raw|ConvertFrom-Json
if($build.version -ne '1.0.0' -or $build.isFormalRelease){throw 'Expected non-public 1.0.0 payload metadata.'}
$candidateBuild = ($build.PSObject.Properties.Name -contains 'releaseChannel') -and $build.releaseChannel -eq 'candidate'
if($candidateBuild -and $build.revision -ne 'R26'){throw 'Unrecognized candidate revision.'}
$releaseLabel = if($candidateBuild){'R26 个人候选版'}else{'个人版'}
if($build.PSObject.Properties.Name -contains 'packagingRevision'){
 $knownPackaging = $build.packagingRevision -eq 'installer-fix1' -or
  ($build.packagingRevision -eq 'r27-closeout' -and $build.revision -eq 'R27' -and !$candidateBuild) -or
  ($build.packagingRevision -eq 'r28-maintenance' -and $build.revision -eq 'R28' -and !$candidateBuild) -or
  ($build.packagingRevision -eq 'r29-maintenance' -and $build.revision -eq 'R29' -and !$candidateBuild) -or
  ($build.packagingRevision -in @('r30-audit-fixes','r30-seal-recovery') -and $build.revision -eq 'R30' -and !$candidateBuild) -or
  ($build.packagingRevision -in @('r30-v1.0','r30-v1.0-shell-startup','r30-v1.0-closeout') -and $build.displayVersion -eq '1.0' -and $build.revision -eq 'R30' -and !$candidateBuild)
 if(!$knownPackaging -or (!$candidateBuild -and $build.releaseChannel -ne 'personal-unsigned')){throw 'Unrecognized packaging revision.'}
 if($candidateBuild){$releaseLabel='R26 修订1 个人候选版'}
 if($build.revision -eq 'R30'){$releaseLabel='R30 审计修订版'}
 if($build.packagingRevision -eq 'r30-seal-recovery'){$releaseLabel='R30 个人封版候选'}
 if($build.packagingRevision -in @('r30-v1.0','r30-v1.0-shell-startup','r30-v1.0-closeout')){$releaseLabel='个人版'}
}
$runtime=Get-Content -LiteralPath (Join-Path $payload 'Ideorin.Archiver.runtimeconfig.json') -Raw|ConvertFrom-Json
$requireDesktop=if($runtime.runtimeOptions.frameworks -or $runtime.runtimeOptions.framework){1}else{0}
$identityPath=Join-Path $payload 'Unfolva.Shell.identity.msix'
$modernAvailable=0
if(Test-Path -LiteralPath $identityPath){
 $identitySignature=Get-AuthenticodeSignature -LiteralPath $identityPath
 if($identitySignature.Status -eq 'Valid' -and $identitySignature.SignerCertificate.Subject -eq 'CN=IDEORIN'){$modernAvailable=1}
}
if(Test-Path -LiteralPath (Join-Path $payload 'Unfolva.Shell.personal.msix')){
 if(!(Test-Path -LiteralPath (Join-Path $payload 'Unfolva.MenuHost.exe'))){throw 'Personal menu identity host missing.'}
 if(!(Test-Path -LiteralPath (Join-Path $payload 'integration\register-personal-identity.ps1'))){throw 'Personal identity registration script missing.'}
 if(!(Test-Path -LiteralPath (Join-Path $payload 'integration\Unfolva.IdentitySetup.exe'))){throw 'Native personal identity registration helper missing.'}
 $transport=Get-Content -LiteralPath (Join-Path $payload 'integration\identity-transport.json') -Raw|ConvertFrom-Json
 if(Test-Path -LiteralPath (Join-Path $payload 'integration\Unfolva.IdentityTransportProbe.exe')){throw 'Read-only probe binaries are not release payload components; build into a fresh output directory.'}
 if($transport.readOnlyProbe -ne $false -or $transport.helperSha256 -ne (Get-FileHash -LiteralPath (Join-Path $payload 'integration\Unfolva.IdentitySetup.exe')).Hash -or $transport.scriptFileSha256 -ne (Get-FileHash -LiteralPath (Join-Path $payload 'integration\register-personal-identity.ps1')).Hash -or $transport.packageSha256 -ne (Get-FileHash -LiteralPath (Join-Path $payload 'Unfolva.Shell.personal.msix')).Hash){throw 'Personal helper transport, script or package does not match the payload.'}
 if((Get-AuthenticodeSignature -LiteralPath (Join-Path $payload 'Unfolva.Shell.personal.msix')).Status -ne 'NotSigned'){throw 'Personal identity must be an unsigned test package.'}
 $modernAvailable=2
}
$packageWork=Join-Path $env:TEMP ('Unfolva-Package-'+[guid]::NewGuid().ToString('N'));New-Item -ItemType Directory -Path $packageWork|Out-Null
$powershell5Report=Join-Path $packageWork 'powershell5-contract.json'
$powershell5Scripts=@((Join-Path $projectRoot 'installer\InstallerSupport.ps1'))+@(Get-ChildItem -LiteralPath $payload -Recurse -File -Filter '*.ps1'|ForEach-Object FullName)
& (Join-Path $PSScriptRoot 'verify-powershell5.ps1') -ScriptPath $powershell5Scripts -WorkRoot $env:TEMP -ReportFile $powershell5Report | Out-Null
$entries=@(Get-ChildItem -LiteralPath $payload -Recurse -Force)
if($entries | Where-Object {$_.Attributes -band [IO.FileAttributes]::ReparsePoint}){throw 'Payload must not contain reparse points.'}
$owned=@($entries|Where-Object{!$_.PSIsContainer}|ForEach-Object{[IO.Path]::GetRelativePath($payload,$_.FullName)})+@('InstallerSupport.ps1','unfolva-owned-files.txt','.unfolva-install.ini')
$owned=@($owned|Sort-Object -Unique)
[IO.File]::WriteAllLines((Join-Path $packageWork 'owned-files.txt'),$owned,[Text.UTF8Encoding]::new($true))
$lines=[Collections.Generic.List[string]]::new();$lines.Add('; Exact package inventory; never recursively remove directories.')
function Escape([string]$text){return $text.Replace('$','$$').Replace('"','$\"')}
foreach($relative in $owned){
 $escaped=Escape $relative
 $lines.Add('${If} ${FileExists} "$INSTDIR\'+$escaped+'"')
 $lines.Add('  ClearErrors');$lines.Add('  Delete "$INSTDIR\'+$escaped+'"')
 $lines.Add('  ${If} ${Errors}');$lines.Add('    StrCpy $DeleteFailed "1"');$lines.Add('    DetailPrint "无法删除：$INSTDIR\'+$escaped+'"');$lines.Add('  ${EndIf}');$lines.Add('${EndIf}')
}
foreach($dir in $entries|Where-Object{$_.PSIsContainer}|Sort-Object{$_.FullName.Length} -Descending){$lines.Add('RMDir "$INSTDIR\'+(Escape ([IO.Path]::GetRelativePath($payload,$dir.FullName)))+'"')}
$lines|Set-Content -LiteralPath (Join-Path $packageWork 'uninstall-files.nsh') -Encoding utf8
New-Item -ItemType Directory -Force -Path (Split-Path -Parent $OutputFile)|Out-Null
Push-Location (Join-Path $projectRoot 'installer')
try {
 & $Makensis /INPUTCHARSET UTF8 /V2 "/DPAYLOAD_DIR=$payload" "/DOUTPUT_FILE=$OutputFile" "/DPACKAGE_WORK=$packageWork" "/DREQUIRE_DESKTOP_RUNTIME=$requireDesktop" "/DMODERN_MENU_AVAILABLE=$modernAvailable" "/DRELEASE_LABEL=$releaseLabel" "/DCANDIDATE_BUILD=$([int]$candidateBuild)" Unfolva.nsi
 if($LASTEXITCODE){throw 'Installer compilation failed.'}
 if(!(Test-Path -LiteralPath $OutputFile)){throw 'Compiler did not produce the requested installer.'}
 [pscustomobject]@{installer=$OutputFile;sha256=(Get-FileHash -LiteralPath $OutputFile -Algorithm SHA256).Hash;payload=$payload;fileCount=$owned.Count;requiresDesktopRuntime=($requireDesktop -eq 1);modernMenuMode=$modernAvailable;work=$packageWork;powershell5Report=$powershell5Report;powershell5ReportSha256=(Get-FileHash -LiteralPath $powershell5Report).Hash}
} finally {Pop-Location}
