# SPDX-License-Identifier: MIT
# Explicitly authorized installed-user lifecycle; never alters UserChoice.
param([Parameter(Mandatory=$true)][string]$Setup,[Parameter(Mandatory=$true)][string]$PayloadDirectory,[Parameter(Mandatory=$true)][string]$AuditDirectory,[switch]$AuthorizeInstalledLifecycle)
$ErrorActionPreference='Stop'
if(!$AuthorizeInstalledLifecycle){throw 'This test requires explicit installed-user lifecycle authorization.'}
$install='E:\Codex\Programs\UNFOLVA'
$base='HKCU:\Software\IDEORIN\Unfolva'
$env:TEMP='E:\Codex\Temp';$env:TMP=$env:TEMP
foreach($path in @($Setup,$PayloadDirectory,$AuditDirectory)){if(![IO.Path]::GetPathRoot([IO.Path]::GetFullPath($path)).Equals('E:\',[StringComparison]::OrdinalIgnoreCase)){throw 'Inputs, reports and backups must stay on E:.'}}
if((Get-ItemProperty -LiteralPath $base).InstallDir -ne $install){throw 'Unexpected installed product owner.'}
$active=@(Get-CimInstance Win32_Process -Filter "name='Ideorin.Archiver.exe' OR name='Ideorin.Archiver.Worker.exe'"|Where-Object {$_.ExecutablePath -and $_.ExecutablePath.StartsWith($install+'\',[StringComparison]::OrdinalIgnoreCase)})
if($active.Count){throw 'Installed app or worker is active. No process was stopped.'}
$owned=@(Get-Content -LiteralPath (Join-Path $install 'unfolva-owned-files.txt'))+@('Uninstall.exe')
$foreign=@(Get-ChildItem -LiteralPath $install -File -Recurse|Where-Object {[IO.Path]::GetRelativePath($install,$_.FullName) -notin $owned})
if($foreign.Count){throw ('Existing foreign files must be preserved and reviewed before this test: '+($foreign.Name -join ', '))}
$sid=[Security.Principal.WindowsIdentity]::GetCurrent().User.Value
$settings=Join-Path 'E:\CHATGPT\Ideorin.Archiver\UserData' ($sid+'\settings.json')
$settingsHash=if(Test-Path -LiteralPath $settings){(Get-FileHash -LiteralPath $settings).Hash}else{$null}
$rows=[Collections.Generic.List[object]]::new()
function Check([string]$name,[bool]$passed,$detail){$rows.Add([pscustomobject]@{name=$name;passed=$passed;detail=$detail});if(!$passed){throw ('Failed: '+$name)}}
function Install { $p=Start-Process -FilePath $Setup -ArgumentList '/S','/MENU=1','/OPENWITH=1','/MODERN=0' -WindowStyle Hidden -PassThru -Wait; return $p.ExitCode }
function PayloadMatches {
 $files=@(Get-ChildItem -LiteralPath $PayloadDirectory -File -Recurse)
 foreach($file in $files){$target=Join-Path $install ([IO.Path]::GetRelativePath($PayloadDirectory,$file.FullName));if(!(Test-Path -LiteralPath $target) -or (Get-FileHash -LiteralPath $target).Hash -ne (Get-FileHash -LiteralPath $file.FullName).Hash){return $false}}
 return $true
}
$failure=$null
$sentinel=Join-Path $install ('.unfolva-acceptance-'+[guid]::NewGuid().ToString('N')+'.txt')
try{
 Check 'Actual in-place upgrade completes with matching payload' ((Install) -eq 0 -and (PayloadMatches)) $null
 $identityBeforeUninstall=@(Get-AppxPackage -Name 'IDEORIN.Unfolva.ShellPersonal'|ForEach-Object PackageFullName)
 [IO.File]::WriteAllText($sentinel,'unfolva-owned-test-sentinel')
 $uninstall=Start-Process -FilePath (Join-Path $install 'Uninstall.exe') -ArgumentList '/S' -WindowStyle Hidden -PassThru -Wait
 $until=(Get-Date).AddSeconds(30)
 do{Start-Sleep -Milliseconds 200;$remaining=Get-ItemProperty -LiteralPath $base -ErrorAction SilentlyContinue}while(($remaining.InstallDir -or (Test-Path -LiteralPath (Join-Path $install 'Ideorin.Archiver.exe'))) -and (Get-Date) -lt $until)
 $registered=Get-ItemProperty -LiteralPath 'HKCU:\Software\RegisteredApplications' -ErrorAction SilentlyContinue
 Check 'Uninstall removes owned application and registry registrations' (!$remaining.InstallDir -and !(Test-Path -LiteralPath (Join-Path $install 'Ideorin.Archiver.exe')) -and !(Test-Path -LiteralPath 'HKCU:\Software\Classes\Unfolva.Archive') -and !$registered.'启匣 UNFOLVA') @{launcherExit=$uninstall.ExitCode}
 Check 'Uninstall leaves no personal identity registration' (@(Get-AppxPackage -Name 'IDEORIN.Unfolva.ShellPersonal').Count -eq 0) @{registeredBefore=$identityBeforeUninstall;removalExercised=($identityBeforeUninstall.Count -gt 0)}
 Check 'Uninstall preserves a foreign file' ((Test-Path -LiteralPath $sentinel) -and [IO.File]::ReadAllText($sentinel) -eq 'unfolva-owned-test-sentinel') $null
 Move-Item -LiteralPath $sentinel -Destination (Join-Path $AuditDirectory 'uninstall-preserved-sentinel.txt')
 $left=@(Get-ChildItem -LiteralPath $install -Force -ErrorAction SilentlyContinue)
 Check 'Normal uninstaller cleans its own executable and directories' ($left.Count -eq 0) @($left.Name)
 Check 'Fresh reinstall completes with matching payload' ((Install) -eq 0 -and (PayloadMatches)) $null
 $exe=Join-Path $install 'Ideorin.Archiver.exe';$before=(Get-FileHash -LiteralPath $exe).Hash
 $held=[IO.File]::Open($exe,[IO.FileMode]::Open,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None)
 try{$blocked=Install}finally{$held.Dispose()}
 Check 'Locked executable rejects upgrade before changing program bytes' ($blocked -ne 0 -and (Get-FileHash -LiteralPath $exe).Hash -eq $before) $blocked
 [IO.File]::WriteAllText($sentinel,'unfolva-owned-test-sentinel')
 Check 'Repeat upgrade preserves foreign files and matches every payload file' ((Install) -eq 0 -and (PayloadMatches) -and [IO.File]::ReadAllText($sentinel) -eq 'unfolva-owned-test-sentinel') $null
 Move-Item -LiteralPath $sentinel -Destination (Join-Path $AuditDirectory 'upgrade-preserved-sentinel.txt')
 $after=if(Test-Path -LiteralPath $settings){(Get-FileHash -LiteralPath $settings).Hash}else{$null}
 Check 'User preferences survive uninstall, reinstall and upgrades unchanged' ($settingsHash -eq $after) $null
}catch{$failure=$_.Exception.Message}
finally{
 if($failure){try{$recovery=Install;$rows.Add([pscustomobject]@{name='Recovery installer attempted';passed=($recovery -eq 0);detail=$recovery})}catch{$rows.Add([pscustomobject]@{name='Recovery installer attempted';passed=$false;detail=$_.Exception.Message})}}
 [pscustomobject]@{recordedAt=(Get-Date).ToString('o');setup=$Setup;setupSha256=(Get-FileHash -LiteralPath $Setup).Hash;payload=$PayloadDirectory;results=@($rows);error=$failure;passed=(!$failure);scope='Actual installed-user program upgrade, uninstall, reinstall and file ownership. Menu re-registration and Windows default confirmation follow separately.'}|ConvertTo-Json -Depth 7|Set-Content -LiteralPath (Join-Path $AuditDirectory 'installed-lifecycle.json') -Encoding utf8
}
if($failure){throw $failure}
Get-Content -LiteralPath (Join-Path $AuditDirectory 'installed-lifecycle.json') -Raw
