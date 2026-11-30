# SPDX-License-Identifier: MIT
# Updates only the owned identity package, without unregistering it or changing UserChoice.
param(
 [Parameter(Mandatory=$true)][string]$InstallDirectory,
 [Parameter(Mandatory=$true)][string]$PackagePath,
 [Parameter(Mandatory=$true)][string]$ReportPath
)
$ErrorActionPreference='Stop'
$env:TEMP='E:\Codex\Temp';$env:TMP=$env:TEMP
function EPath([string]$Path) {
 $value=[IO.Path]::GetFullPath($Path)
 if(![IO.Path]::GetPathRoot($value).Equals('E:\',[StringComparison]::OrdinalIgnoreCase)){throw 'Identity update inputs, backups and reports must stay on E:.'}
 $ancestor=$value
 while($ancestor){if((Test-Path -LiteralPath $ancestor) -and ((Get-Item -LiteralPath $ancestor -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)){throw 'Identity update paths cannot pass through reparse points.'};$ancestor=Split-Path -Parent $ancestor}
 return $value
}
$install=(EPath $InstallDirectory).TrimEnd('\');$source=EPath $PackagePath;$reportFile=EPath $ReportPath
if($install.Length -le 3){throw 'Use the dedicated installed application directory.'}
if(Test-Path -LiteralPath $reportFile){throw 'Choose a new ReportPath; existing audit evidence will not be overwritten.'}
$target=Join-Path $install 'Unfolva.Shell.personal.msix'
$script=Join-Path $install 'integration\register-personal-identity.ps1'
$record=[ordered]@{install=$install;source=$source;changed=$false;success=$false;defaultsPreserved=$false}
$name='IDEORIN.Unfolva.ShellPersonal';$oldVersion=$null;$backup=$null
function Defaults {
 @(foreach($extension in @('.zip','.7z','.rar')){
  $key=Get-ItemProperty -LiteralPath "HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts\$extension\UserChoice" -ErrorAction SilentlyContinue
  [ordered]@{extension=$extension;progId=$key.ProgId}
 })
}
try {
 $owner=Get-ItemProperty -LiteralPath 'HKCU:\Software\IDEORIN\Unfolva'
 if($owner.IdentityOwner -ne $install -or $owner.IdentityKind -ne 'PersonalUnsigned'){throw 'The personal identity is not owned by this installation.'}
 if(!(Test-Path -LiteralPath $target -PathType Leaf) -or !(Test-Path -LiteralPath $script -PathType Leaf)){throw 'Installed personal identity package or registration script is missing.'}
 $null=EPath $target;$null=EPath $script
 $packages=@(Get-AppxPackage -Name $name -ErrorAction Stop)
 if($packages.Count -ne 1){throw 'Exactly one existing personal identity is required for an in-place update.'}
 $oldVersion=[version]$packages[0].Version
 Add-Type -AssemblyName System.IO.Compression.FileSystem
 $zip=[IO.Compression.ZipFile]::OpenRead($source)
 try {
  $entry=$zip.GetEntry('AppxManifest.xml');if(!$entry){throw 'Update manifest is missing.'}
  $reader=[IO.StreamReader]::new($entry.Open());try{[xml]$manifest=$reader.ReadToEnd()}finally{$reader.Dispose()}
 } finally {$zip.Dispose()}
 if($manifest.Package.Identity.Name -ne $name -or $manifest.Package.Identity.Publisher -ne 'CN=IDEORIN, OID.2.25.311729368913984317654407730594956997722=1'){throw 'Personal identity name or publisher does not match.'}
 $newVersion=[version]$manifest.Package.Identity.Version
 if($newVersion -le $oldVersion){throw 'The update must have a higher identity version; no downgrade or same-version replacement.'}
 if((Get-AuthenticodeSignature -LiteralPath $source).Status -ne 'NotSigned'){throw 'Expected the dedicated unsigned personal test identity.'}
 $active=@(Get-CimInstance Win32_Process -Filter "name='Ideorin.Archiver.exe' OR name='Ideorin.Archiver.Worker.exe'" | Where-Object {$_.ExecutablePath -and $_.ExecutablePath.StartsWith($install+'\',[StringComparison]::OrdinalIgnoreCase)})
 if($active.Count){throw '请先退出此安装目录的启匣及其任务。更新尚未开始，未终止任何进程。'}
 $record.oldVersion=$oldVersion.ToString();$record.newVersion=$newVersion.ToString();$record.defaultsBefore=Defaults
 $backupDirectory=Join-Path $env:TEMP ('Unfolva-IdentityBackup-'+[guid]::NewGuid().ToString('N'))
 New-Item -ItemType Directory -Path $backupDirectory | Out-Null
 $backup=Join-Path $backupDirectory 'Unfolva.Shell.personal.msix'
 $staged=Join-Path $install ('Unfolva.Shell.personal.msix.update-'+[guid]::NewGuid().ToString('N')+'.tmp')
 [IO.File]::Copy($source,$staged,$false)
 [IO.File]::Replace($staged,$target,$backup)
 $record.changed=$true;$record.backup=$backup
 $identity=[Security.Principal.WindowsIdentity]::GetCurrent()
 try {
  $principal=[Security.Principal.WindowsPrincipal]::new($identity)
  $record.alreadyElevated=$principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
  $registrationArguments=@('-Action','Install','-InstallDirectory',$install)
  if($record.alreadyElevated){$registrationArguments=@('-Action','ElevatedInstall','-InstallDirectory',$install,'-ExpectedUserSid',$identity.User.Value)}
  & "$env:WINDIR\System32\WindowsPowerShell\v1.0\powershell.exe" -NoLogo -NoProfile -NonInteractive -WindowStyle Hidden -ExecutionPolicy Bypass -File $script @registrationArguments
 } finally {$identity.Dispose()}
 if($LASTEXITCODE){throw 'Windows did not confirm the in-place identity update.'}
 $registered=@(Get-AppxPackage -Name $name -ErrorAction Stop)
 if($registered.Count -ne 1 -or [version]$registered[0].Version -ne $newVersion){throw 'Updated identity version could not be verified.'}
 $record.defaultsAfter=Defaults
 $record.defaultsPreserved=($record.defaultsBefore|ConvertTo-Json -Compress) -ceq ($record.defaultsAfter|ConvertTo-Json -Compress)
 $record.packageSha256=(Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash
 $record.success=$record.defaultsPreserved
 if(!$record.defaultsPreserved){throw 'Identity updated, but one or more default choices changed. No protected default data was written; use Windows Settings to confirm.'}
} catch {
 $record.error=$_.Exception.Message
 if($record.changed -and $backup -and (Test-Path -LiteralPath $backup)){
  $current=@(Get-AppxPackage -Name $name -ErrorAction SilentlyContinue)
  if($current.Count -eq 1 -and [version]$current[0].Version -eq $oldVersion){
   $failed=Join-Path (Split-Path -Parent $backup) 'unregistered-update.msix'
   [IO.File]::Replace($backup,$target,$failed);$record.fileRestored=$true
  }
 }
} finally {
 New-Item -ItemType Directory -Path (Split-Path -Parent $reportFile) -Force | Out-Null
 $record|ConvertTo-Json -Depth 6|Set-Content -LiteralPath $reportFile -Encoding utf8
}
$record|ConvertTo-Json -Depth 6
if(!$record.success){exit 1}
