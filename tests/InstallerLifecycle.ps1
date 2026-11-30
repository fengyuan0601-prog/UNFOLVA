param(
 [Parameter(Mandatory=$true)][string]$Setup,
 [Parameter(Mandatory=$true)][string]$PayloadDirectory,
 [string]$LegacySetup,
 [string]$Report=(Join-Path (Split-Path -Parent $PSScriptRoot) 'docs\test-results\installer-lifecycle.json')
)
# Explicit integration test: briefly creates product HKCU registrations and then
# removes only this run's registrations. Do not run alongside installer/UI tests.
$ErrorActionPreference='Stop'
$env:TEMP='E:\Codex\Temp';$env:TMP=$env:TEMP
$install='E:\Codex\Programs\Unfolva-Lifecycle-'+[guid]::NewGuid().ToString('N')
$hive=[Microsoft.Win32.RegistryKey]::OpenBaseKey([Microsoft.Win32.RegistryHive]::CurrentUser,[Microsoft.Win32.RegistryView]::Registry64)
$base='Software\IDEORIN\Unfolva'
$cls='Software\Classes\CLSID\{9CA1CB78-282D-4E44-A06B-4CD96342D6EA}'
$keys=@($base,$cls,'Software\Classes\*\shell\Unfolva','Software\Classes\Directory\shell\Unfolva','Software\Classes\Applications\Ideorin.Archiver.exe','Software\Classes\Unfolva.Archive','Software\Microsoft\Windows\CurrentVersion\Uninstall\Unfolva')
function Value($path,$name){$key=$hive.OpenSubKey($path);try{if($key){return $key.GetValue($name)}}finally{if($key){$key.Dispose()}}}
foreach($path in $keys){$key=$hive.OpenSubKey($path);if($key){$key.Dispose();$hive.Dispose();throw "An existing product registration must be preserved; test stopped: $path"}}
if(Value 'Software\RegisteredApplications' 'UNFOLVA'){$hive.Dispose();throw 'Existing RegisteredApplications value must be preserved'}
$rows=[Collections.Generic.List[object]]::new()
function AssertResult($name,[bool]$condition,$detail){$rows.Add([pscustomobject]@{name=$name;passed=$condition;detail=$detail});if(!$condition){throw "Installer assertion failed: $name"}}
function RunSetup($arguments){$p=Start-Process -FilePath $Setup -ArgumentList $arguments -WindowStyle Hidden -Wait -PassThru;return $p.ExitCode}
$fakeOwner=Join-Path $env:TEMP ('Unfolva-OtherOwner-'+[guid]::NewGuid().ToString('N'))
$shortcutDirectory=Join-Path ([Environment]::GetFolderPath('Programs')) '启匣 UNFOLVA'
$foreignShortcut=Join-Path $shortcutDirectory '启匣.lnk'
$errorText=$null
try {
 if($LegacySetup){
  $p=Start-Process -FilePath $LegacySetup -ArgumentList @('/S',"/D=$install") -WindowStyle Hidden -Wait -PassThru
  AssertResult 'Install actual 0.1 predecessor' ($p.ExitCode -eq 0 -and (Value $base 'InstallDir') -eq $install) $p.ExitCode
  $legacyFiles=@(Get-ChildItem -LiteralPath $install -Recurse -File|ForEach-Object{[IO.Path]::GetRelativePath($install,$_.FullName)})
  [IO.File]::WriteAllText((Join-Path $install 'foreign-preserve.txt'),'foreign sentinel')
 }
 $code=RunSetup @('/S','/MENU=1','/OPENWITH=1',"/D=$install")
 AssertResult 'Install candidate with selected integrations' ($code -eq 0 -and (Value $base 'Version') -eq '1.0.0-rc.1') $code
 if(!$LegacySetup){[IO.File]::WriteAllText((Join-Path $install 'foreign-preserve.txt'),'foreign sentinel')}
 if($LegacySetup){
  $newFiles=@(Get-Content -LiteralPath (Join-Path $install 'unfolva-owned-files.txt'))+@('Uninstall.exe')
  $stale=@($legacyFiles|Where-Object{$_ -notin $newFiles -and (Test-Path -LiteralPath (Join-Path $install $_))})
  AssertResult 'Old payload including WinUI files fully removed' ($stale.Count -eq 0) $stale
 }
 $main=Join-Path $install 'Ideorin.Archiver.exe';$hash=(Get-FileHash -LiteralPath $main).Hash
 $held=[IO.File]::Open($main,[IO.FileMode]::Open,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None)
 try{$code=RunSetup @('/S',"/D=$install")}finally{$held.Dispose()}
 AssertResult 'Locked installed executable blocks upgrade before replacement' ($code -ne 0 -and (Get-FileHash -LiteralPath $main).Hash -eq $hash) $code
 $code=RunSetup @('/S',"/D=$install-other")
 AssertResult 'Explicit path switch rejected without duplicate directory' ($code -ne 0 -and !(Test-Path -LiteralPath "$install-other")) $code
 $code=RunSetup @('/S','/MODERN=1',"/D=$install")
 AssertResult 'Unsigned modern identity refuses before changing installed files' ($code -ne 0 -and (Get-FileHash -LiteralPath $main).Hash -eq $hash -and !(Value $base 'IdentityOwner')) $code
 # Simulate settings changed after installation: installer metadata is stale,
 # current registrations are authoritative, including an empty extension set.
 $key=$hive.OpenSubKey($base,$true);$key.SetValue('Menu','0');$key.SetValue('OpenWith','0');$key.Dispose()
 foreach($path in @('Software\Classes\Applications\Ideorin.Archiver.exe\SupportedTypes',"$base\Capabilities\FileAssociations")){$key=$hive.OpenSubKey($path,$true);foreach($name in $key.GetValueNames()){$key.DeleteValue($name)};$key.Dispose()}
 $code=RunSetup @('/S',"/D=$install")
 AssertResult 'In-place upgrade inherits actual menu and open-with choices despite stale metadata' ($code -eq 0 -and (Value $base 'Menu') -eq '1' -and (Value $base 'OpenWith') -eq '1') $code
 $key=$hive.OpenSubKey('Software\Classes\Applications\Ideorin.Archiver.exe\SupportedTypes');$emptyExtensions=$key -and $key.ValueCount -eq 0;if($key){$key.Dispose()}
 AssertResult 'Explicit empty extension selection remains empty' $emptyExtensions $null
 AssertResult 'Foreign file retained through upgrades' ([IO.File]::ReadAllText((Join-Path $install 'foreign-preserve.txt')) -eq 'foreign sentinel') $null
 $mismatches=@();$payloadFiles=@(Get-ChildItem -LiteralPath $PayloadDirectory -Recurse -File)
 foreach($file in $payloadFiles){$relative=[IO.Path]::GetRelativePath($PayloadDirectory,$file.FullName);$installed=Join-Path $install $relative;if(!(Test-Path -LiteralPath $installed) -or (Get-FileHash -LiteralPath $installed).Hash -ne (Get-FileHash -LiteralPath $file.FullName).Hash){$mismatches+=$relative}}
 AssertResult 'Every installed payload file matches packaged source hash' ($mismatches.Count -eq 0) @{files=$payloadFiles.Count;mismatches=$mismatches}
 $key=$hive.OpenSubKey($cls,$true);$key.SetValue('UnfolvaOwner',$fakeOwner);$key.Dispose()
 $shell=New-Object -ComObject WScript.Shell;$link=$shell.CreateShortcut($foreignShortcut);$link.TargetPath=(Join-Path $fakeOwner 'other.exe');$link.Save();[void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($link);[void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($shell)
 $p=Start-Process -FilePath (Join-Path $install 'Uninstall.exe') -ArgumentList @('/S',"_?=$install") -WindowStyle Hidden -Wait -PassThru
 AssertResult 'Uninstaller succeeds' ($p.ExitCode -eq 0) $p.ExitCode
 # _?= runs in place so the uninstaller itself remains mapped until exit.
 Remove-Item -LiteralPath (Join-Path $install 'Uninstall.exe')
 AssertResult 'Another owner registry entry preserved' ((Value $cls 'UnfolvaOwner') -eq $fakeOwner) $null
 $shell=New-Object -ComObject WScript.Shell;$link=$shell.CreateShortcut($foreignShortcut)
 try{AssertResult 'Shortcut now pointing at another copy preserved' ($link.TargetPath -eq (Join-Path $fakeOwner 'other.exe')) $null}finally{[void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($link);[void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($shell)}
 $hive.DeleteSubKeyTree($cls,$false);Remove-Item -LiteralPath $foreignShortcut
 if(!(Get-ChildItem -LiteralPath $shortcutDirectory -Force)){Remove-Item -LiteralPath $shortcutDirectory}
 $left=@(Get-ChildItem -LiteralPath $install -Force|Select-Object -ExpandProperty Name)
 AssertResult 'Uninstall leaves only original foreign file' ($left.Count -eq 1 -and $left[0] -eq 'foreign-preserve.txt') $left
 $remaining=@();foreach($path in $keys){$key=$hive.OpenSubKey($path);if($key){$remaining+=$path;$key.Dispose()}}
 AssertResult 'Owned registration including ProgID and capabilities removed' ($remaining.Count -eq 0 -and !(Value 'Software\RegisteredApplications' 'UNFOLVA')) $remaining
} catch {$errorText=$_.Exception.Message;throw}
finally {
 @{runAt=[DateTimeOffset]::Now;environment=[Environment]::OSVersion.VersionString;setup=$Setup;setupSha256=(Get-FileHash -LiteralPath $Setup).Hash;legacySetup=$LegacySetup;install=$install;error=$errorText;results=$rows}|ConvertTo-Json -Depth 7|Set-Content -LiteralPath $Report -Encoding UTF8
 $hive.Dispose()
 $rows|Select-Object name,passed
}
