#requires -Version 7.0
# SPDX-License-Identifier: MIT
# Real filesystem checks in dedicated E: fixtures; no install/registry registration.
$ErrorActionPreference='Stop'
$project=Split-Path -Parent $PSScriptRoot
$testRoot=Join-Path 'E:\Codex\Temp' ('Unfolva-UpgradeTest-'+[guid]::NewGuid().ToString('N'))
$runner=Join-Path $testRoot 'runner'
New-Item -ItemType Directory -Path $runner | Out-Null
Copy-Item -LiteralPath (Join-Path $project 'installer\InstallerSupport.ps1') -Destination $runner
@('app.bin','sub\data.bin','new.bin') | Set-Content -LiteralPath (Join-Path $runner 'new-owned.txt')
$ps=Join-Path $env:WINDIR 'System32\WindowsPowerShell\v1.0\powershell.exe'
function Fixture([string]$name) {
 $folder=Join-Path $testRoot $name
 New-Item -ItemType Directory -Path $folder,(Join-Path $folder 'sub')|Out-Null
 foreach($pair in @(@('app.bin','old-app'),@('sub\data.bin','old-data'),@('foreign.txt','user-keep'),@('Uninstall.exe','uninstaller-fixture'))){[IO.File]::WriteAllText((Join-Path $folder $pair[0]),$pair[1])}
 $state=Join-Path $testRoot ($name+'.json')
 @{previous=$folder;owned=@('app.bin','sub\data.bin')}|ConvertTo-Json|Set-Content -LiteralPath $state
 return @{folder=$folder;state=$state}
}
function Run([string]$action,$fixture,[string]$label) {
 & $ps -NoProfile -NonInteractive -WindowStyle Hidden -ExecutionPolicy Bypass -File (Join-Path $runner 'InstallerSupport.ps1') -Action $action -InstallDirectory $fixture.folder -StateFile $fixture.state *> (Join-Path $testRoot ($label+'.log'))
 return $LASTEXITCODE
}
$results=[Collections.Generic.List[object]]::new()
$case=Fixture 'normal'
if((Run 'PrepareUpgrade' $case 'prepare') -ne 0){throw 'Normal prepare failed.'}
$removed=!(Test-Path -LiteralPath (Join-Path $case.folder 'app.bin')) -and !(Test-Path -LiteralPath (Join-Path $case.folder 'sub\data.bin'))
$preserved=([IO.File]::ReadAllText((Join-Path $case.folder 'foreign.txt')) -eq 'user-keep') -and (Test-Path -LiteralPath (Join-Path $case.folder 'Uninstall.exe'))
$results.Add(@{name='Owned files backed up; foreign file and uninstaller retained';passed=($removed -and $preserved)})
[IO.File]::WriteAllText((Join-Path $case.folder 'app.bin'),'partial-new')
[IO.File]::WriteAllText((Join-Path $case.folder 'new.bin'),'new-only')
if((Run 'RollbackUpgrade' $case 'rollback') -ne 0){throw 'Normal rollback failed.'}
$restored=([IO.File]::ReadAllText((Join-Path $case.folder 'app.bin')) -eq 'old-app') -and ([IO.File]::ReadAllText((Join-Path $case.folder 'sub\data.bin')) -eq 'old-data') -and !(Test-Path -LiteralPath (Join-Path $case.folder 'new.bin')) -and ([IO.File]::ReadAllText((Join-Path $case.folder 'foreign.txt')) -eq 'user-keep')
$results.Add(@{name='Partial new files removed; old bytes restored; foreign file retained';passed=$restored})
$case=Fixture 'traversal'
$outside=Join-Path $testRoot 'outside.txt';[IO.File]::WriteAllText($outside,'outside-keep')
@{previous=$case.folder;owned=@('..\outside.txt')}|ConvertTo-Json|Set-Content -LiteralPath $case.state
$rejected=(Run 'PrepareUpgrade' $case 'traversal') -ne 0
$results.Add(@{name='Traversal rejected before changing installed or outside files';passed=($rejected -and [IO.File]::ReadAllText($outside) -eq 'outside-keep' -and [IO.File]::ReadAllText((Join-Path $case.folder 'app.bin')) -eq 'old-app')})
$case=Fixture 'tampered'
if((Run 'PrepareUpgrade' $case 'prepare-tampered') -ne 0){throw 'Tamper fixture prepare failed.'}
$state=Get-Content -LiteralPath $case.state -Raw|ConvertFrom-Json
[IO.File]::WriteAllText((Join-Path $case.folder 'app.bin'),'current-keep')
[IO.File]::WriteAllText((Join-Path $state.backupDirectory 'app.bin'),'changed-backup')
$rejected=(Run 'RollbackUpgrade' $case 'tampered') -ne 0
$results.Add(@{name='Changed backup rejected before deleting current files';passed=($rejected -and [IO.File]::ReadAllText((Join-Path $case.folder 'app.bin')) -eq 'current-keep')})
$case=Fixture 'missing-metadata'
if((Run 'PrepareUpgrade' $case 'prepare-missing') -ne 0){throw 'Missing metadata fixture prepare failed.'}
$state=Get-Content -LiteralPath $case.state -Raw|ConvertFrom-Json
$state.PSObject.Properties.Remove('backupFiles')
$state|ConvertTo-Json -Depth 6|Set-Content -LiteralPath $case.state
[IO.File]::WriteAllText((Join-Path $case.folder 'app.bin'),'current-keep')
$rejected=(Run 'RollbackUpgrade' $case 'missing-metadata') -ne 0
$results.Add(@{name='Missing backup metadata rejected before deleting current files';passed=($rejected -and [IO.File]::ReadAllText((Join-Path $case.folder 'app.bin')) -eq 'current-keep')})
$case=Fixture 'committed'
if((Run 'PrepareUpgrade' $case 'prepare-committed') -ne 0){throw 'Cleanup fixture prepare failed.'}
$state=Get-Content -LiteralPath $case.state -Raw|ConvertFrom-Json
[IO.File]::WriteAllText((Join-Path $case.folder 'app.bin'),'new-app')
$cleaned=(Run 'CleanupUpgrade' $case 'cleanup-committed') -eq 0 -and !(Test-Path -LiteralPath $state.backupDirectory)
$retried=(Run 'CleanupUpgrade' $case 'cleanup-retry') -eq 0
$results.Add(@{name='Committed upgrade removes only temporary rollback files and cleanup is repeatable';passed=($cleaned -and $retried -and [IO.File]::ReadAllText((Join-Path $case.folder 'app.bin')) -eq 'new-app' -and (Test-Path -LiteralPath (Join-Path $case.folder 'foreign.txt')))})
$case=Fixture 'foreign-backup'
if((Run 'PrepareUpgrade' $case 'prepare-foreign-backup') -ne 0){throw 'Foreign backup fixture prepare failed.'}
$state=Get-Content -LiteralPath $case.state -Raw|ConvertFrom-Json
$sentinel=Join-Path $state.backupDirectory 'foreign-keep.txt'
[IO.File]::WriteAllText($sentinel,'foreign-keep')
$cleaned=(Run 'CleanupUpgrade' $case 'cleanup-foreign-backup') -eq 0
$results.Add(@{name='Cleanup preserves unowned files in backup';passed=($cleaned -and [IO.File]::ReadAllText($sentinel) -eq 'foreign-keep' -and !(Test-Path -LiteralPath (Join-Path $state.backupDirectory 'app.bin')))})
$report=[ordered]@{recordedAt=(Get-Date).ToString('o');fixture=$testRoot;installerSupportSha256=(Get-FileHash -LiteralPath (Join-Path $runner 'InstallerSupport.ps1')).Hash;results=@($results);passed=(@($results|Where-Object{!$_.passed}).Count -eq 0);scope='Synthetic real-file upgrade/rollback and boundary checks; no Windows identity/default registration or installed-user lifecycle run'}
$report|ConvertTo-Json -Depth 6|Set-Content -LiteralPath (Join-Path $testRoot 'result.json') -Encoding utf8
$report|ConvertTo-Json -Depth 6
if(!$report.passed){throw 'Upgrade checks failed.'}
exit 0
