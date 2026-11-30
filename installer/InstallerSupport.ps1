param(
 [Parameter(Mandatory=$true)][ValidateSet('PreflightInstall','PrepareUpgrade','RollbackUpgrade','CleanupUpgrade','PreflightRemove','VerifyUpgrade','Register','Remove','RemoveIdentity')][string]$Action,
 [Parameter(Mandatory=$true)][string]$InstallDirectory,
 [string]$StateFile, [string]$ResultFile,
 [int]$Menu=0, [int]$OpenWith=0, [int]$Modern=0, [int]$RequireDesktopRuntime=1
)
$ErrorActionPreference='Stop'
$env:TEMP='E:\Codex\Temp'; $env:TMP=$env:TEMP
$install=[IO.Path]::GetFullPath($InstallDirectory).TrimEnd('\')
$base='Software\IDEORIN\Unfolva'
$cap="$base\Capabilities"
$cls='Software\Classes\CLSID\{9CA1CB78-282D-4E44-A06B-4CD96342D6EA}'
$app='Software\Classes\Applications\Ideorin.Archiver.exe'
$prog='Software\Classes\Unfolva.Archive'
$extensions=@('.zip','.7z','.rar','.tar','.gz','.tgz','.bz2','.tbz','.tbz2','.xz','.txz','.zst','.zstd','.tzst','.001','.r00')
$registeredName='启匣 UNFOLVA'
$modernMenuPending=$null
$installerDiagnosticRoot='E:\CHATGPT\Ideorin.Archiver\InstallerLogs'
$menus=@('Software\Classes\*\shell\Unfolva','Software\Classes\Directory\shell\Unfolva')
$hive=[Microsoft.Win32.RegistryKey]::OpenBaseKey([Microsoft.Win32.RegistryHive]::CurrentUser,[Microsoft.Win32.RegistryView]::Registry64)
function Value($path,$name='') { $key=$hive.OpenSubKey($path); try { if($key){return $key.GetValue($name)} } finally {if($key){$key.Dispose()}} }
function EqualPath($a,$b) { try { return $a -and [IO.Path]::GetFullPath([string]$a).TrimEnd('\').Equals([IO.Path]::GetFullPath([string]$b).TrimEnd('\'),[StringComparison]::OrdinalIgnoreCase) } catch {return $false} }
function Owned($path) {
 $owner=Value $path 'UnfolvaOwner'; if($owner){return EqualPath $owner $install}
 if($path -eq $cls){return EqualPath (Value "$path\InprocServer32") "$install\Unfolva.Shell.dll"}
 if($path -eq $app -or $path -eq $prog){return (Value "$path\shell\open\command") -eq ('"'+$install+'\Ideorin.Archiver.exe" "%1"')}
 if($path -eq $cap){return EqualPath (Value $path 'ApplicationIcon') "$install\unfolva.ico"}
 if($menus -contains $path){return EqualPath (Value $path 'Icon') "$install\unfolva.ico"}
 return $false
}
function Put($path,$name,$value) { $key=$hive.CreateSubKey($path); try {$key.SetValue($name,$value)} finally {$key.Dispose()} }
function NotifyShellAssociations {
 if(!('UnfolvaInstallerShell' -as [type])){
  Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class UnfolvaInstallerShell {
 [DllImport("shell32.dll")]
 public static extern void SHChangeNotify(uint eventId, uint flags, IntPtr item1, IntPtr item2);
}
'@
 }
 # SHCNE_ASSOCCHANGED | SHCNF_IDLIST; FLUSHNOWAIT starts delivery before
 # the short-lived installer helper exits, without waiting on every shell client.
 [UnfolvaInstallerShell]::SHChangeNotify(0x08000000,0x3000,[IntPtr]::Zero,[IntPtr]::Zero)
}
function FileSha256([string]$path) {
 $stream=[IO.File]::OpenRead($path);$algorithm=[Security.Cryptography.SHA256]::Create()
 try {return [BitConverter]::ToString($algorithm.ComputeHash($stream)).Replace('-','')}
 finally {$algorithm.Dispose();$stream.Dispose()}
}
function Available($path) { $key=$hive.OpenSubKey($path); if($key){$key.Dispose(); if(!(Owned $path)){throw "Windows 集成项属于另一安装，已保留：$path"}} }
function RuntimeAvailable {
 $roots=@((Join-Path (Split-Path -Parent $install) 'dotnet'),$env:DOTNET_ROOT_X64,$env:DOTNET_ROOT)
 $machine=[Microsoft.Win32.RegistryKey]::OpenBaseKey([Microsoft.Win32.RegistryHive]::LocalMachine,[Microsoft.Win32.RegistryView]::Registry64)
 try {$key=$machine.OpenSubKey('SOFTWARE\dotnet\Setup\InstalledVersions\x64'); if($key){$roots+= $key.GetValue('InstallLocation');$key.Dispose()}} finally {$machine.Dispose()}
 foreach($root in $roots){
  if(!$root -or !(Test-Path -LiteralPath (Join-Path $root 'dotnet.exe'))){continue}
  $file=[IO.File]::OpenRead((Join-Path $root 'dotnet.exe'));$reader=[IO.BinaryReader]::new($file)
  try{$file.Position=0x3c;$pe=$reader.ReadInt32();$file.Position=$pe+4;$x64=$reader.ReadUInt16() -eq 0x8664}finally{$reader.Dispose()}
  if(!$x64){continue}
  $desktop=Join-Path $root 'shared\Microsoft.WindowsDesktop.App';$core=Join-Path $root 'shared\Microsoft.NETCore.App'
  if((Test-Path -LiteralPath $desktop) -and (Test-Path -LiteralPath $core)){
   $d=@(Get-ChildItem -LiteralPath $desktop -Directory|Where-Object{$_.Name -match '^10\.[0-9]+\.[0-9]+$' -and (Test-Path -LiteralPath (Join-Path $_.FullName 'PresentationFramework.dll'))})
   $c=@(Get-ChildItem -LiteralPath $core -Directory|Where-Object{$_.Name -match '^10\.[0-9]+\.[0-9]+$' -and (Test-Path -LiteralPath (Join-Path $_.FullName 'coreclr.dll'))})
   if($d.Count -and $c.Count){return $true}
  }
 }
 return $false
}
function ExplorerShellUsers([string]$path) {
 # A diagnostic only: never shut down, restart, or inject into a shell process.
 # Match both the Windows executable and the exact loaded component path;
 # a process named explorer alone is not enough to offer Explorer recovery.
 if(!(EqualPath $path (Join-Path $install 'Unfolva.Shell.dll'))){return}
 $explorer=Join-Path ([Environment]::GetFolderPath('Windows')) 'explorer.exe'
 try {$processes=@(Get-Process -Name explorer -ErrorAction Stop)} catch {return}
 foreach($process in $processes){
  try {
   if(!(EqualPath $process.MainModule.FileName $explorer)){continue}
   foreach($module in $process.Modules){
    if(EqualPath $module.FileName $path){$process.Id;break}
   }
  } catch {
   # Unreadable/vanished processes leave the original generic failure intact.
  } finally {$process.Dispose()}
 }
}
function FileUseMessage([string]$path) {
 $explorerUsers=@(ExplorerShellUsers $path)
 if($explorerUsers.Count){
  return "Windows 资源管理器仍在使用启匣右键菜单组件。请先保存并完成资源管理器中的文件操作，再在任务管理器中选中「Windows 资源管理器」并点击「重新启动」，然后重试升级或卸载。桌面和任务栏会短暂刷新，文件夹窗口可能关闭。本次检查未修改文件，也未结束任何进程。`r`n占用进程 PID：$($explorerUsers -join ', ')`r`n文件：$path"
 }
 return "文件正被使用或不可写，请关闭启匣及其任务后重试。未终止任何进程：$path"
}
function CheckTree {
 $ancestor=$install;while($ancestor){if((Test-Path -LiteralPath $ancestor) -and ((Get-Item -LiteralPath $ancestor -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)){throw '安装路径不能经过目录联接点或符号链接。'};$ancestor=Split-Path -Parent $ancestor}
 if(!(Test-Path -LiteralPath $install)){return}
 if((Get-Item -LiteralPath $install -Force).Attributes -band [IO.FileAttributes]::ReparsePoint){throw '安装目录不能是目录联接点或符号链接。'}
 $queue=[Collections.Generic.Queue[string]]::new();$queue.Enqueue($install)
 while($queue.Count){$dir=$queue.Dequeue();foreach($item in Get-ChildItem -LiteralPath $dir -Force){
   if($item.Attributes -band [IO.FileAttributes]::ReparsePoint){throw "安装目录包含重解析点，请移出后重试：$($item.FullName)"}
   if($item.PSIsContainer){$queue.Enqueue($item.FullName);continue}
   if($item.Name -eq 'Uninstall.exe'){continue}
   try{$stream=[IO.File]::Open($item.FullName,[IO.FileMode]::Open,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None);$stream.Dispose()}
   catch{throw (FileUseMessage $item.FullName)}
 }}
}
function PersonalIdentityExternalPath([string]$fullName) {
 if(!('UnfolvaInstallerPackagePath' -as [type])){
  Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Text;
public static class UnfolvaInstallerPackagePath {
 [DllImport("api-ms-win-appmodel-runtime-l1-1-3.dll", CharSet=CharSet.Unicode, ExactSpelling=true)]
 private static extern int GetPackagePathByFullName2(string name, int kind, ref uint length, StringBuilder path);
 public static string External(string name) {
  uint length=0;
  int result=GetPackagePathByFullName2(name, 5, ref length, null);
  if(result!=122 || length==0 || length>32768) throw new InvalidOperationException("Cannot query package external location: "+result);
  var path=new StringBuilder((int)length);
  result=GetPackagePathByFullName2(name, 5, ref length, path);
  if(result!=0) throw new InvalidOperationException("Cannot read package external location: "+result);
  return path.ToString();
 }
}
'@
 }
 return [UnfolvaInstallerPackagePath]::External($fullName)
}
function PersonalIdentitiesBoundHere {
 # A missing registry owner does not prove that no package uses these files.
 # Read actual current-user bindings; never claim or remove another directory's package.
 $packages=@(Get-AppxPackage -Name 'IDEORIN.Unfolva.ShellPersonal' -ErrorAction Stop)
 foreach($package in $packages){
  $external=PersonalIdentityExternalPath $package.PackageFullName
  if(EqualPath $external $install){
   if($package.Name -cne 'IDEORIN.Unfolva.ShellPersonal' -or $package.Publisher -cne 'CN=IDEORIN, OID.2.25.311729368913984317654407730594956997722=1'){
    throw '当前目录仍被无法确认来源的新菜单身份使用，尚未删除程序文件。请先检查新菜单登记。'
   }
   $package
  }
 }
}
function AssertPersonalIdentityRemovable {
 try{$bound=@(PersonalIdentitiesBoundHere)}catch{throw ('无法核验新菜单的实际安装目录，尚未删除程序文件。请打开启匣“设置与关于 → 系统集成”，先启用新菜单修复登记后再卸载。 '+$_.Exception.Message)}
 if($bound.Count -gt 0 -and ($bound.Count -ne 1 -or !(EqualPath (Value $base 'IdentityOwner') $install) -or (Value $base 'IdentityKind') -ne 'PersonalUnsigned')){
  throw '当前目录的新菜单登记记录不完整，尚未删除程序文件。请打开启匣“设置与关于 → 系统集成”，点击“启用新菜单”并确认管理员提示，修复登记后再卸载。'
 }
}
function SyncPersonalClassicMenus {
 # Keep the user's classic-menu preference, but let the package supply the one
 # visible entry when its actual current-user binding belongs to this install.
 $hide=$false
 if([Environment]::OSVersion.Version.Build -ge 22000 -and (EqualPath (Value $base 'IdentityOwner') $install) -and (Value $base 'IdentityKind') -eq 'PersonalUnsigned'){
  try{$bound=@(PersonalIdentitiesBoundHere);$hide=$bound.Count -eq 1 -and [string]$bound[0].Status -eq 'Ok' -and $bound[0].IsPartiallyStaged -eq $false}
  catch{Write-Warning ('新菜单状态暂不可核验，保留传统入口：'+$_.Exception.Message);$hide=$false}
 }
 foreach($path in $menus){
  if(!(Owned $path)){continue}
  $key=$hive.OpenSubKey($path,$true)
  try{if($key){if($hide){$key.SetValue('LegacyDisable','')}else{$key.DeleteValue('LegacyDisable',$false)}}}finally{if($key){$key.Dispose()}}
 }
}
function RemoveIdentity {
 AssertPersonalIdentityRemovable
 if(EqualPath (Value $base 'IdentityOwner') $install){
   $identityName=if((Value $base 'IdentityKind') -eq 'PersonalUnsigned'){'register-personal-identity.ps1'}else{'register-identity.ps1'}
   $identity=Join-Path $install ("integration\"+$identityName);if(!(Test-Path -LiteralPath $identity)){throw '缺少身份包移除脚本，尚未删除程序文件。'}
   & "$PSHOME\powershell.exe" -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $identity -Action Remove -InstallDirectory $install
   if($LASTEXITCODE){throw 'Windows 身份包移除失败，尚未删除程序文件。'}
 }
 # A safe no-op or concurrent ownership change must not permit deleting a still-bound package's files.
 if(@(PersonalIdentitiesBoundHere).Count -gt 0){throw '新菜单仍使用当前安装目录，尚未删除程序文件。请在系统集成中修复或关闭新菜单后再卸载。'}
}
function OwnedFile([string]$root,[string]$relative) {
 if([string]::IsNullOrWhiteSpace($relative) -or [IO.Path]::IsPathRooted($relative) -or $relative.Contains(':')){throw '升级文件清单无效。'}
 $full=[IO.Path]::GetFullPath((Join-Path $root $relative))
 if(!$full.StartsWith($root.TrimEnd('\')+'\',[StringComparison]::OrdinalIgnoreCase)){throw '升级文件清单越界。'}
 $ancestor=$full
 while($ancestor){if((Test-Path -LiteralPath $ancestor) -and ((Get-Item -LiteralPath $ancestor -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)){throw '升级文件或备份路径不能经过重解析点。'};$ancestor=Split-Path -Parent $ancestor}
 return $full
}
function UpgradeBackupPath($state) {
 $backup=[IO.Path]::GetFullPath([string]$state.backupDirectory).TrimEnd('\')
 if((Split-Path -Parent $backup) -ne 'E:\Codex\Temp' -or (Split-Path -Leaf $backup) -notmatch '^Unfolva-UpgradeBackup-[0-9a-f]{32}$'){throw '升级备份目录校验失败。'}
 return $backup
}
function AssertUpgradeBackup($state) {
 $backup=UpgradeBackupPath $state
 if(!$state.backupFiles -or @($state.backupFiles).Count -eq 0){throw '升级备份清单缺失，未删除当前文件。'}
 foreach($file in $state.backupFiles){$source=OwnedFile $backup $file.relative;if(!(Test-Path -LiteralPath $source -PathType Leaf) -or (FileSha256 $source) -ne $file.sha256){throw '升级备份不完整或已改变，未确认恢复。'}}
 return $backup
}
function RestoreUpgrade($state) {
 if(!$state.backupDirectory){return}
 $backup=AssertUpgradeBackup $state
 foreach($file in $state.backupFiles){
  $relative=[string]$file.relative
  $source=OwnedFile $backup $relative
  $target=OwnedFile $install $relative
  if(Test-Path -LiteralPath $source -PathType Leaf){[IO.Directory]::CreateDirectory((Split-Path -Parent $target))|Out-Null;[IO.File]::Copy($source,$target,$true)}
 }
}
function RemoveOwnedShortcuts {
 $directory=Join-Path ([Environment]::GetFolderPath('Programs')) '启匣 UNFOLVA'
 if(!(Test-Path -LiteralPath $directory -PathType Container)){return}
 # WScript.Shell cannot reliably open non-ANSI shortcut paths on every system locale.
 Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;

public static class UnfolvaShortcutPath {
 [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
 private interface IShellLinkW {
  [PreserveSig]
  int GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int count, IntPtr findData, uint flags);
 }
 public static string Read(string file) {
  object link = Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("00021401-0000-0000-C000-000000000046")));
  try {
   try { ((IPersistFile)link).Load(file, 0); }
   catch (COMException) { return String.Empty; }
   var path = new StringBuilder(260);
   // SLGP_RAWPATH preserves the target even after the executable is removed.
   int result = ((IShellLinkW)link).GetPath(path, path.Capacity, IntPtr.Zero, 4);
   if (result < 0) Marshal.ThrowExceptionForHR(result);
   return path.ToString();
  } finally { Marshal.FinalReleaseComObject(link); }
 }
}
'@
 foreach($pair in @(@('启匣.lnk','Ideorin.Archiver.exe'),@('卸载.lnk','Uninstall.exe'))){
  $path=Join-Path $directory $pair[0]
  if((Test-Path -LiteralPath $path -PathType Leaf) -and (EqualPath ([UnfolvaShortcutPath]::Read($path)) (Join-Path $install $pair[1]))){
   Remove-Item -LiteralPath $path
  }
 }
 if(!(Get-ChildItem -LiteralPath $directory -Force)){Remove-Item -LiteralPath $directory}
}
function RemoveIntegration {
 RemoveIdentity
 if(Owned $prog){foreach($extension in $extensions){$key=$hive.OpenSubKey("Software\Classes\$extension\OpenWithProgids",$true);try{if($key){$key.DeleteValue('Unfolva.Archive',$false)}}finally{if($key){$key.Dispose()}}}}
 if(Owned $cap){$key=$hive.OpenSubKey('Software\RegisteredApplications',$true);try{foreach($name in @($registeredName,'UNFOLVA')){if($key -and $key.GetValue($name) -eq $cap){$key.DeleteValue($name,$false)}}}finally{if($key){$key.Dispose()}}}
 foreach($path in @($menus)+@($cls,$app,$prog,$cap)){if(Owned $path){$hive.DeleteSubKeyTree($path,$false)}}
 $settingsOwner=Value $base 'UnfolvaOwner'
 if((EqualPath (Value $base 'InstallDir') $install) -and (!$settingsOwner -or (EqualPath $settingsOwner $install))){
   # Do not remove an entire settings tree if a portable copy owns capabilities.
   $key=$hive.OpenSubKey($base,$true);try{foreach($name in @('InstallDir','Version','Menu','OpenWith','UnfolvaOwner')){$key.DeleteValue($name,$false)}}finally{$key.Dispose()}
   $key=$hive.OpenSubKey($base);$empty=$key -and $key.SubKeyCount -eq 0 -and $key.ValueCount -eq 0;if($key){$key.Dispose()};if($empty){$hive.DeleteSubKey($base,$false)}
 }
 $uninstall='Software\Microsoft\Windows\CurrentVersion\Uninstall\Unfolva'
 $owner=Value $uninstall 'UnfolvaOwner';$command=Value $uninstall 'UninstallString'
 if((EqualPath $owner $install) -or (!$owner -and $command -eq ('"'+$install+'\Uninstall.exe"'))){$hive.DeleteSubKeyTree($uninstall,$false)}
 RemoveOwnedShortcuts
}
function InvokePersonalIdentityStage([string]$stage) {
 $identity=Join-Path $install 'integration\register-personal-identity.ps1'
 if(!(Test-Path -LiteralPath $identity)){throw '缺少新菜单登记脚本，请重新安装完整程序。'}
 # Keep the control marker separate from stderr; a warning must never make a
 # required install look like an already completed registration.
 $start=[Diagnostics.ProcessStartInfo]::new()
 $start.FileName=Join-Path $PSHOME 'powershell.exe'
 $start.Arguments='-NoProfile -NonInteractive -ExecutionPolicy Bypass -File "'+$identity+'" -Action '+$stage+' -InstallDirectory "'+$install+'"'
 $start.UseShellExecute=$false;$start.CreateNoWindow=$true
 $start.RedirectStandardOutput=$true;$start.RedirectStandardError=$true
 $start.StandardOutputEncoding=[Text.UTF8Encoding]::new($false);$start.StandardErrorEncoding=[Text.UTF8Encoding]::new($false)
 $process=[Diagnostics.Process]::new();$process.StartInfo=$start
 try {
  if(!$process.Start()){throw '无法启动新菜单登记检查。'}
  $outputTask=$process.StandardOutput.ReadToEndAsync();$errorTask=$process.StandardError.ReadToEndAsync()
  $process.WaitForExit();$output=$outputTask.GetAwaiter().GetResult().Trim();$errorText=$errorTask.GetAwaiter().GetResult().Trim();$code=$process.ExitCode
 }finally{$process.Dispose()}
 return [pscustomobject]@{ExitCode=$code;Output=$output;Error=$errorText;Detail=(@($output,$errorText)|Where-Object{$_}) -join [Environment]::NewLine}
}
function CompleteOptionalPersonalMenu {
 # Reuse the production read-only ownership/version/file checks. Only the final
 # deployment/elevation step may become pending; preparation failures stay fatal.
 $prepared=InvokePersonalIdentityStage 'PrepareInstall'
 if($prepared.ExitCode -ne 0){throw ('新菜单登记检查失败：'+$prepared.Detail)}
 if($prepared.Output -ne 'UNFOLVA_IDENTITY_INSTALL_REQUIRED'){
  if($prepared.Output -match '^当前安装目录已启用个人版新菜单（[0-9]+(?:\.[0-9]+){3}）。请在资源管理器中检查实际操作。$'){return $null}
  throw '新菜单登记检查未返回可识别状态，未确认登记完成。'
 }
 $attempt=InvokePersonalIdentityStage 'Install'
 if($attempt.ExitCode -eq 0){return $null}
 # A changed owner, conflicting version, or missing input while elevation was
 # pending must remain fatal. PrepareInstall never requests elevation or writes.
 $rechecked=InvokePersonalIdentityStage 'PrepareInstall'
 if($rechecked.ExitCode -ne 0){throw ('新菜单登记条件已改变：'+$rechecked.Detail)}
 if($rechecked.Output -ne 'UNFOLVA_IDENTITY_INSTALL_REQUIRED' -and $rechecked.Output -notmatch '^当前安装目录已启用个人版新菜单（[0-9]+(?:\.[0-9]+){3}）。请在资源管理器中检查实际操作。$'){
  throw '新菜单登记复核未返回可识别状态，未确认登记条件仍然有效。'
 }
 return [pscustomobject]@{Status='MODERN_MENU_PENDING';Detail=$attempt.Detail}
}
function SavePendingMenuDiagnostic([string]$detail) {
 $sid=[Security.Principal.WindowsIdentity]::GetCurrent().User.Value
 $directory=Join-Path $installerDiagnosticRoot $sid
 [IO.Directory]::CreateDirectory($directory)|Out-Null
 $path=Join-Path $directory ('install-'+(Get-Date -Format 'yyyyMMdd-HHmmss')+'-'+[guid]::NewGuid().ToString('N')+'.json')
 $record=[ordered]@{schemaVersion=1;recordedAt=(Get-Date).ToString('o');installDirectory=$install;status='MODERN_MENU_PENDING';exitCode=2;ordinaryIntegrationCompleted=$true;modernMenuAccepted=$false;requestedComponents=@{traditionalMenu=($Menu -eq 1);openWith=($OpenWith -eq 1);modernMenu=($Modern -eq 1)};detail=$detail;retry='设置与关于 → 系统集成 → 启用新菜单'}
 [IO.File]::WriteAllText($path,($record|ConvertTo-Json -Depth 5),[Text.UTF8Encoding]::new($true))
 return $path
}
try {
 if($install.Length -le 3 -or $install.StartsWith('\\')){throw '请选择本地磁盘中的专用安装子目录。'}
 switch($Action){
  PreflightInstall {
   $previous=Value $base 'InstallDir'
   if($previous -and !(EqualPath $previous $install)){throw "已有安装位于 $previous。请原地升级，或先卸载旧版本再选择其他目录。"}
   if($RequireDesktopRuntime -eq 1 -and !(RuntimeAvailable)){throw '此候选包需要 .NET 10 x64 Windows Desktop Runtime。未检测到运行时，安装尚未开始；请从 Microsoft 官方安装或使用已配置的 E:\Codex\Programs\dotnet。不自动下载或修改系统盘。'}
   $contents=@();if(Test-Path -LiteralPath $install){$contents=@(Get-ChildItem -LiteralPath $install -Force)}
   if($contents.Count -and (!(EqualPath $previous $install) -or !(Test-Path -LiteralPath "$install\Uninstall.exe"))){throw '目标非空且不是已注册的启匣安装目录。请选择空目录，现有文件未改变。'}
   CheckTree
   if($previous -and !(Test-Path -LiteralPath (Join-Path $install 'unfolva-owned-files.txt'))){
    # 0.1's uninstaller predates ownership tags. Refuse its removal if it would
    # erase integrations now owned by a different portable/installed copy.
    foreach($path in @($menus)+@($cls,$app,$cap)){Available $path}
    $identityOwner=Value $base 'IdentityOwner';if($identityOwner -and !(EqualPath $identityOwner $install)){throw '旧版卸载器会影响另一目录的身份记录，升级未开始。请先在所属目录关闭集成。'}
   }
   if($Menu -eq 1){foreach($path in @($menus)+@($cls)){Available $path}}
   if($OpenWith -eq 1){foreach($path in @($app,$prog,$cap)){Available $path};foreach($name in @($registeredName,'UNFOLVA')){$registered=Value 'Software\RegisteredApplications' $name;if($registered -and $registered -ne $cap){throw '启匣默认应用候选名称已被其他注册占用。'}}}
   if($Modern -eq 1){
    $personal=Join-Path $PSScriptRoot 'Unfolva.Shell.personal.msix'
    if(Test-Path -LiteralPath $personal){if([Environment]::OSVersion.Version.Build -lt 22000){throw '未签名个人测试新菜单需要 Windows 11。'}}
    else{$package=Join-Path $PSScriptRoot 'Unfolva.Shell.identity.msix';$sig=Get-AuthenticodeSignature -LiteralPath $package;if($sig.Status -ne 'Valid' -or $sig.SignerCertificate.Subject -ne 'CN=IDEORIN'){throw 'Windows 11 新菜单需要受信任的签名包或专用未签名个人测试包。'}}
   }
   $ext=@();$key=$hive.OpenSubKey("$app\SupportedTypes");$extensionSelectionPresent=[bool]$key;if($key){$ext=@($key.GetValueNames());$key.Dispose()}
   $owned=@();$manifest=Join-Path $install 'unfolva-owned-files.txt';if(Test-Path -LiteralPath $manifest){$owned=@([IO.File]::ReadAllLines($manifest))}elseif($previous){$legacy=Join-Path $PSScriptRoot 'legacy-0.1-owned.txt';if(!(Test-Path -LiteralPath $legacy)){throw '缺少旧版文件清单，无法安全确认升级。'};$owned=@([IO.File]::ReadAllLines($legacy))}
   if($previous){
    $newManifest=Join-Path $PSScriptRoot 'new-owned.txt';if(!(Test-Path -LiteralPath $newManifest)){throw '缺少新文件清单，升级尚未开始。'}
    foreach($relative in Get-Content -LiteralPath $newManifest){
     $newPath=[IO.Path]::GetFullPath((Join-Path $install $relative));if(!$newPath.StartsWith($install+'\',[StringComparison]::OrdinalIgnoreCase)){throw '新文件清单越界。'}
     if((Test-Path -LiteralPath $newPath) -and $relative -notin $owned){throw "新版本文件与旧目录中的额外文件重名，额外文件已保留：$relative"}
     $parent=Split-Path -Parent $newPath
     while($parent -and $parent -ne $install){if(Test-Path -LiteralPath $parent -PathType Leaf){$parentRelative=$parent.Substring($install.Length+1);if($parentRelative -notin $owned){throw "新版本目录与额外文件重名：$parentRelative"}};$parent=Split-Path -Parent $parent}
    }
   }
   @{previous=$previous;extensions=$ext;extensionSelectionPresent=$extensionSelectionPresent;owned=$owned}|ConvertTo-Json -Depth 4|Set-Content -LiteralPath $StateFile -Encoding UTF8
  }
  PrepareUpgrade {
   CheckTree
   $state=Get-Content -LiteralPath $StateFile -Raw|ConvertFrom-Json
   if(!(EqualPath $state.previous $install)){throw '升级目录与预检记录不符。'}
   $backup=Join-Path 'E:\Codex\Temp' ('Unfolva-UpgradeBackup-'+[guid]::NewGuid().ToString('N'))
   New-Item -ItemType Directory -Path $backup|Out-Null
   $backupFiles=@(foreach($relative in @(@($state.owned)+@('Uninstall.exe')|Select-Object -Unique)){
    $source=OwnedFile $install $relative;$target=OwnedFile $backup $relative
    if(Test-Path -LiteralPath $source -PathType Leaf){[IO.Directory]::CreateDirectory((Split-Path -Parent $target))|Out-Null;[IO.File]::Copy($source,$target,$false);[ordered]@{relative=$relative;sha256=FileSha256 $target}}
   })
   $state|Add-Member -NotePropertyName backupDirectory -NotePropertyValue $backup
   $state|Add-Member -NotePropertyName backupFiles -NotePropertyValue $backupFiles
   $state|ConvertTo-Json -Depth 5|Set-Content -LiteralPath $StateFile -Encoding UTF8
   try {foreach($relative in $state.owned){if($relative -ne 'Uninstall.exe'){$target=OwnedFile $install $relative;if(Test-Path -LiteralPath $target -PathType Leaf){[IO.File]::Delete($target)}}}}
   catch {RestoreUpgrade $state;throw}
  }
  RollbackUpgrade {
   if(!(Test-Path -LiteralPath $StateFile)){break}
   $state=Get-Content -LiteralPath $StateFile -Raw|ConvertFrom-Json
   if(!$state.backupDirectory){break}
   CheckTree
   $null=AssertUpgradeBackup $state
   foreach($relative in Get-Content -LiteralPath (Join-Path $PSScriptRoot 'new-owned.txt')){
    $target=OwnedFile $install $relative
    if(Test-Path -LiteralPath $target -PathType Leaf){[IO.File]::Delete($target)}
   }
   RestoreUpgrade $state
  }
  CleanupUpgrade {
   if(!(Test-Path -LiteralPath $StateFile -PathType Leaf)){break}
   $state=Get-Content -LiteralPath $StateFile -Raw|ConvertFrom-Json
   if(!$state.backupDirectory){break}
   if(!(EqualPath $state.previous $install) -or !$state.backupFiles){throw '升级备份不属于本次安装。'}
   $backup=UpgradeBackupPath $state
   $expected=@($state.owned)+@('Uninstall.exe')
   $files=@(foreach($file in $state.backupFiles){
    if($file.relative -notin $expected){throw '升级备份清单含未登记文件。'}
    $path=OwnedFile $backup $file.relative
    if(Test-Path -LiteralPath $path){
     if(!(Test-Path -LiteralPath $path -PathType Leaf) -or (FileSha256 $path) -ne $file.sha256){throw '升级备份已改变，保留供人工核对。'}
     $path
    }
   })
   $directories=@(foreach($file in $state.backupFiles){
    $directory=Split-Path -Parent (OwnedFile $backup $file.relative)
    while($directory -ne $backup){$directory; $directory=Split-Path -Parent $directory}
   })+@($backup)
   foreach($file in $files){[IO.File]::Delete((OwnedFile $backup $file.Substring($backup.Length+1)))}
   foreach($directory in $directories|Select-Object -Unique|Sort-Object -Property Length -Descending){
    if((Test-Path -LiteralPath $directory -PathType Container) -and !(Get-ChildItem -LiteralPath $directory -Force)){
     [IO.Directory]::Delete($directory,$false)
    }
   }
  }
  PreflightRemove {AssertPersonalIdentityRemovable;CheckTree}
  VerifyUpgrade {
   $state=Get-Content -LiteralPath $StateFile -Raw|ConvertFrom-Json
   foreach($relative in $state.owned){if($relative -eq 'Uninstall.exe'){continue};$path=[IO.Path]::GetFullPath((Join-Path $install $relative));if(!$path.StartsWith($install+'\',[StringComparison]::OrdinalIgnoreCase)){throw '旧清单包含越界路径。'};if(Test-Path -LiteralPath $path){throw "旧版文件未移除，停止升级以避免混用组件：$relative"}}
  }
  Register {
   if($Menu -eq 0){foreach($path in @($menus)+@($cls)){if(Owned $path){$hive.DeleteSubKeyTree($path,$false)}}}
   if($OpenWith -eq 0 -and ((Owned $app) -or (Owned $prog))){
    foreach($extension in $extensions){$key=$hive.OpenSubKey("Software\Classes\$extension\OpenWithProgids",$true);try{if($key){$key.DeleteValue('Unfolva.Archive',$false)}}finally{if($key){$key.Dispose()}}}
    foreach($path in @($app,$prog,$cap)){if(Owned $path){$hive.DeleteSubKeyTree($path,$false)}}
    $key=$hive.OpenSubKey('Software\RegisteredApplications',$true);try{if($key -and $key.GetValue($registeredName) -eq $cap){$key.DeleteValue($registeredName,$false)}}finally{if($key){$key.Dispose()}}
   }
   if($Menu -eq 1){
    foreach($path in @($menus)+@($cls)){Available $path}
    Put $cls '' 'Unfolva Explorer Command';Put $cls 'UnfolvaOwner' $install;Put "$cls\InprocServer32" '' "$install\Unfolva.Shell.dll";Put "$cls\InprocServer32" 'ThreadingModel' 'Apartment'
    foreach($path in $menus){Put $path 'MUIVerb' '启匣 UNFOLVA';Put $path 'Icon' "$install\unfolva.ico";Put $path 'ExplorerCommandHandler' '{9CA1CB78-282D-4E44-A06B-4CD96342D6EA}';Put $path 'SubCommands' '';Put $path 'UnfolvaOwner' $install}
   }
   if($OpenWith -eq 1){
    foreach($path in @($app,$prog,$cap)){Available $path}
    $ext=@('.zip','.7z','.rar','.tar','.gz','.tgz','.bz2','.tbz','.tbz2','.xz','.txz','.zst','.zstd','.tzst');if(Test-Path -LiteralPath $StateFile){$state=Get-Content -LiteralPath $StateFile -Raw|ConvertFrom-Json;if($state.extensionSelectionPresent){$ext=@($state.extensions|Where-Object{$_ -in $extensions})}}
    Put $app 'FriendlyAppName' '启匣 UNFOLVA';Put $app 'UnfolvaOwner' $install;Put "$app\shell\open\command" '' ('"'+$install+'\Ideorin.Archiver.exe" "%1"')
    Put $prog '' '启匣压缩包';Put $prog 'UnfolvaOwner' $install;Put "$prog\shell\open\command" '' ('"'+$install+'\Ideorin.Archiver.exe" "%1"');Put "$prog\DefaultIcon" '' "$install\unfolva.ico"
    Put "$prog\Application" 'ApplicationName' '启匣 UNFOLVA';Put "$prog\Application" 'ApplicationDescription' '本地压缩与解压工具';Put "$prog\Application" 'ApplicationIcon' "$install\unfolva.ico"
    Put $cap 'UnfolvaOwner' $install;Put $cap 'ApplicationName' '启匣 UNFOLVA';Put $cap 'ApplicationDescription' '本地压缩与解压工具';Put $cap 'ApplicationIcon' "$install\unfolva.ico"
    $key=$hive.CreateSubKey("$app\SupportedTypes");$key.Dispose();$key=$hive.CreateSubKey("$cap\FileAssociations");$key.Dispose()
    foreach($extension in $extensions){$key=$hive.OpenSubKey("Software\Classes\$extension\OpenWithProgids",$true);try{if($key){$key.DeleteValue('Unfolva.Archive',$false)}}finally{if($key){$key.Dispose()}}}
    foreach($extension in $ext){Put "$app\SupportedTypes" $extension '';Put "$cap\FileAssociations" $extension 'Unfolva.Archive';Put "Software\Classes\$extension\OpenWithProgids" 'Unfolva.Archive' ''}
    Put 'Software\RegisteredApplications' $registeredName $cap
    $key=$hive.OpenSubKey('Software\RegisteredApplications',$true);try{if($key -and $key.GetValue('UNFOLVA') -eq $cap){$key.DeleteValue('UNFOLVA',$false)}}finally{if($key){$key.Dispose()}}
   }
   Put $base 'Menu' ([string]$Menu);Put $base 'OpenWith' ([string]$OpenWith)
   if($Modern -eq 1){
    if(Test-Path -LiteralPath "$install\Unfolva.Shell.personal.msix"){$modernMenuPending=CompleteOptionalPersonalMenu}
    else{
     $identityOutput=@(& "$install\integration\register-identity.ps1" -Action Install -InstallDirectory $install)
     if($LASTEXITCODE){$detail=($identityOutput|Out-String).Trim();throw "Windows 身份包注册失败；程序文件可能已安装，可在设置中重试新菜单。`n$detail"}
    }
   }
   SyncPersonalClassicMenus
  }
  RemoveIdentity {RemoveIdentity}
  Remove {RemoveIntegration}
 }
 if($Action -in @('Register','Remove','RemoveIdentity')){NotifyShellAssociations}
 if($Action -eq 'Register' -and $modernMenuPending){
  $diagnostic=SavePendingMenuDiagnostic $modernMenuPending.Detail
  if($ResultFile){[IO.File]::WriteAllText($ResultFile,"MODERN_MENU_PENDING`r`n主程序已安装，Windows 11 新菜单登记未完成，可在设置与关于 → 系统集成中重试。`r`n$diagnostic",[Text.Encoding]::Unicode)}
  exit 2
 }
 if($ResultFile){[IO.File]::WriteAllText($ResultFile,'OK',[Text.Encoding]::Unicode)}
 exit 0
} catch {
 if($ResultFile){[IO.File]::WriteAllText($ResultFile,$_.Exception.Message,[Text.Encoding]::Unicode)}
 Write-Error $_ -ErrorAction Continue
 exit 1
} finally {$hive.Dispose()}

