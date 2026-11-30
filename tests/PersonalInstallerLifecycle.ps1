param([Parameter(Mandatory=$true)][string]$Setup,[Parameter(Mandatory=$true)][string]$Payload,[Parameter(Mandatory=$true)][string]$Report)
$ErrorActionPreference='Stop'
$env:TEMP='E:\Codex\Temp';$env:TMP=$env:TEMP
$env:DOTNET_ROOT='E:\Codex\Programs\dotnet';$env:DOTNET_ROOT_X64=$env:DOTNET_ROOT
$base='HKCU:\Software\IDEORIN\Unfolva';$appName='IDEORIN.Unfolva.ShellPersonal'
$install='E:\Codex\Programs\Unfolva-PersonalLifecycle-'+[guid]::NewGuid().ToString('N')
if(Test-Path -LiteralPath $base){throw 'Existing product registry found; refusing to modify it.'}
if(@(Get-AppxPackage -Name $appName).Count){throw 'Existing personal identity found; refusing to modify it.'}
if(Get-CimInstance Win32_Process | Where-Object {$_.ExecutablePath -like '*Unfolva*Setup*.exe'}){throw 'Another UNFOLVA installer is open; refusing to overlap.'}
$rows=[Collections.Generic.List[object]]::new()
function Check([string]$Name,[bool]$Condition,$Detail){$rows.Add([pscustomobject]@{name=$Name;passed=$Condition;detail=$Detail});if(!$Condition){throw "Failed: $Name"}}
$errorText=$null
try {
 $p=Start-Process -FilePath $Setup -ArgumentList @('/S','/MENU=1','/OPENWITH=1','/MODERN=1',"/D=$install") -WindowStyle Hidden -PassThru -Wait
 Check 'Install with unsigned Windows 11 identity' ($p.ExitCode -eq 0) $p.ExitCode
 $identity=@(Get-AppxPackage -Name $appName);$owner=Get-ItemPropertyValue -LiteralPath $base -Name IdentityOwner
 Check 'Personal identity is registered without a signature for the test directory' ($identity.Count -eq 1 -and [string]$identity[0].SignatureKind -eq 'None' -and $owner -eq $install) $identity[0].PackageFullName
 $registered=Get-ItemPropertyValue -LiteralPath 'HKCU:\Software\RegisteredApplications' -Name '启匣 UNFOLVA'
 Check 'Windows default-app candidate registration uses the displayed name' ($registered -eq 'Software\IDEORIN\Unfolva\Capabilities') $registered
 foreach($ext in @('.zip','.7z','.rar')){
  $key=Get-Item -LiteralPath ("HKCU:\Software\Classes\$ext\OpenWithProgids")
  Check "Open With candidate $ext" ($key.GetValueNames() -contains 'Unfolva.Archive') $null
 }
 $files=@(Get-ChildItem -LiteralPath $Payload -File -Recurse);$mismatch=@()
 foreach($file in $files){$dest=Join-Path $install ([IO.Path]::GetRelativePath($Payload,$file.FullName));if(!(Test-Path -LiteralPath $dest) -or (Get-FileHash -LiteralPath $dest).Hash -ne (Get-FileHash -LiteralPath $file.FullName).Hash){$mismatch+=$file.FullName}}
 Check 'Installed payload hashes match' ($mismatch.Count -eq 0) @{files=$files.Count;mismatches=$mismatch}
 $status=& (Join-Path $env:WINDIR 'System32\WindowsPowerShell\v1.0\powershell.exe') -NoProfile -ExecutionPolicy Bypass -File (Join-Path $install 'integration\register-personal-identity.ps1') -Action Status -InstallDirectory $install
 Check 'Settings identity status succeeds' ($LASTEXITCODE -eq 0 -and $status -match '已登记') $status
 [IO.File]::WriteAllText((Join-Path $install 'foreign-preserve.txt'),'test sentinel')
 $p=Start-Process -FilePath (Join-Path $install 'Uninstall.exe') -ArgumentList @('/S',"_?=$install") -WindowStyle Hidden -PassThru -Wait
 Check 'Uninstaller succeeds' ($p.ExitCode -eq 0) $p.ExitCode
 Check 'Personal identity removed' (@(Get-AppxPackage -Name $appName).Count -eq 0) $null
 Check 'Product registration removed' (!(Test-Path -LiteralPath $base)) $null
 foreach($ext in @('.zip','.7z','.rar')){
  $key=Get-Item -LiteralPath ("HKCU:\Software\Classes\$ext\OpenWithProgids") -ErrorAction SilentlyContinue
  Check "Owned Open With candidate removed $ext" (!$key -or $key.GetValueNames() -notcontains 'Unfolva.Archive') $null
 }
 $left=@(Get-ChildItem -LiteralPath $install -Force | Select-Object -ExpandProperty Name)
 # In-place _?= execution leaves the mapped uninstaller by design; preserve it.
 Check 'Uninstall preserves foreign file and only the in-place uninstaller remains' ($left.Count -eq 2 -and 'foreign-preserve.txt' -in $left -and 'Uninstall.exe' -in $left) $left
}catch{$errorText=$_.Exception.Message;throw}
finally{
 @{recordedAt=[DateTimeOffset]::Now;setup=$Setup;setupSha256=(Get-FileHash -LiteralPath $Setup).Hash;payload=$Payload;testInstall=$install;error=$errorText;results=@($rows)}|ConvertTo-Json -Depth 8|Set-Content -LiteralPath $Report -Encoding UTF8
}
