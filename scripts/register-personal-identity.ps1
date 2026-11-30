param(
 [Parameter(Mandatory=$true)][ValidateSet('Install','Remove','Status','PrepareInstall','ElevatedInstall','SyncMenu','MenuState')][string]$Action,
 [Parameter(Mandatory=$true)][string]$InstallDirectory,
 [string]$ExpectedUserSid,
 [string]$ExpectedPackageSha256
)
$ErrorActionPreference='Stop'
[Console]::OutputEncoding=[Text.UTF8Encoding]::new($false)
trap { [Console]::Error.WriteLine($_.Exception.Message); exit 1 }
$env:TEMP='E:\Codex\Temp';$env:TMP=$env:TEMP
$name='IDEORIN.Unfolva.ShellPersonal'
$publisher='CN=IDEORIN, OID.2.25.311729368913984317654407730594956997722=1'
$base='HKCU:\Software\IDEORIN\Unfolva'
$install=[IO.Path]::GetFullPath($InstallDirectory).TrimEnd('\')
$sid=[Security.Principal.WindowsIdentity]::GetCurrent().User.Value
$key=[Microsoft.Win32.Registry]::CurrentUser.OpenSubKey('Software\IDEORIN\Unfolva')
try{$owner=if($key){$key.GetValue('IdentityOwner')};$kind=if($key){$key.GetValue('IdentityKind')}}finally{if($key){$key.Dispose()}}
try{$packages=@(Get-AppxPackage -Name $name -ErrorAction Stop)}catch{if($Action -eq 'SyncMenu'){$packages=@()}else{throw}}
function SamePath($a,$b){
 if(!$a -or !$b){return $false}
 try{return [IO.Path]::GetFullPath($a).TrimEnd('\').Equals([IO.Path]::GetFullPath($b).TrimEnd('\'),[StringComparison]::OrdinalIgnoreCase)}catch{return $false}
}
function Get-PersonalPackageExternalPath([string]$fullName) {
 # Query the actual package binding; never infer ExternalLocation from its name
 # or from the package payload's InstallLocation (which is a different path).
 if(!('Unfolva.PersonalPackagePath' -as [type])){
  Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Text;
namespace Unfolva {
 public static class PersonalPackagePath {
  [DllImport("api-ms-win-appmodel-runtime-l1-1-3.dll", CharSet=CharSet.Unicode, ExactSpelling=true)]
  private static extern int GetPackagePathByFullName2(string name, int pathType, ref uint length, StringBuilder path);
  public static string External(string name) {
   uint length=0;
   int result=GetPackagePathByFullName2(name, 5, ref length, null); // PackagePathType_EffectiveExternal
   if(result!=122 || length==0 || length>32768) throw new InvalidOperationException("Cannot query package external location: "+result);
   var path=new StringBuilder((int)length);
   result=GetPackagePathByFullName2(name, 5, ref length, path);
   if(result!=0) throw new InvalidOperationException("Cannot read package external location: "+result);
   return path.ToString();
  }
 }
}
'@
 }
 return [Unfolva.PersonalPackagePath]::External($fullName)
}
function Get-PersonalPackageBinding($registeredPackages,[string]$installPath) {
 $result=[pscustomobject]@{Matches=$false;Version=$null;ExternalPath=$null}
 if(@($registeredPackages).Count -ne 1){return $result}
 $package=$registeredPackages[0]
 if($package.Name -cne $name -or $package.Publisher -cne $publisher){return $result}
 try {
  $result.Version=[version]$package.Version
  $result.ExternalPath=Get-PersonalPackageExternalPath $package.PackageFullName
  $result.Matches=SamePath $result.ExternalPath $installPath
 }catch{$result.Matches=$false}
 return $result
}
function Can-RecoverPersonalOwner($binding,[string]$recordedOwner,[string]$recordedKind,[version]$bundledVersion) {
 return [string]::IsNullOrEmpty($recordedOwner) -and [string]::IsNullOrEmpty($recordedKind) -and $binding.Matches -and $binding.Version -and $binding.Version -le $bundledVersion
}
function Repair-PersonalIdentityLedger([version]$bundledVersion,$registryHive=$null) {
 # An already registered, exact-version package needs no elevated deployment.
 # Recover only this install's existing, empty current-user ownership ledger.
 $hive=if($registryHive){$registryHive}else{[Microsoft.Win32.RegistryKey]::OpenBaseKey([Microsoft.Win32.RegistryHive]::CurrentUser,[Microsoft.Win32.RegistryView]::Registry64)}
 try {
  $record=$hive.OpenSubKey('Software\IDEORIN\Unfolva',$true)
  try {
   if(!$record -or !(SamePath $record.GetValue('InstallDir') $install) -or !(SamePath $record.GetValue('UnfolvaOwner') $install)){return $false}
   if($record.GetValue('IdentityOwner') -or $record.GetValue('IdentityKind')){return $false}
   $currentPackages=@(Get-AppxPackage -Name $name -ErrorAction Stop)
   $currentBinding=Get-PersonalPackageBinding $currentPackages $install
   if(!$currentBinding.Matches -or $currentBinding.Version -ne $bundledVersion -or [string]$currentPackages[0].Status -ne 'Ok' -or $currentPackages[0].IsPartiallyStaged -ne $false){return $false}
   # Querying Windows can yield to another installer; recheck every owner field.
   if(!(SamePath $record.GetValue('InstallDir') $install) -or !(SamePath $record.GetValue('UnfolvaOwner') $install) -or $record.GetValue('IdentityOwner') -or $record.GetValue('IdentityKind')){return $false}
   try {
    $record.SetValue('IdentityOwner',$install)
    $record.SetValue('IdentityKind','PersonalUnsigned')
   }catch{
    $failure=$_
    # Do not erase a different writer's owner or kind while undoing a partial set.
    if((SamePath $record.GetValue('IdentityOwner') $install) -and !$record.GetValue('IdentityKind')){$record.DeleteValue('IdentityOwner',$false)}
    throw $failure
   }
   return $true
  }finally{if($record){$record.Dispose()}}
 }finally{if(!$registryHive){$hive.Dispose()}}
}
function Test-PersonalMenuHealthy($registeredPackages,$binding,[string]$recordedOwner,[string]$recordedKind,[int]$windowsBuild=[Environment]::OSVersion.Version.Build) {
 return $windowsBuild -ge 22000 -and @($registeredPackages).Count -eq 1 -and [string]$registeredPackages[0].Status -eq 'Ok' -and $registeredPackages[0].IsPartiallyStaged -eq $false -and $binding.Matches -and (SamePath $recordedOwner $install) -and $recordedKind -eq 'PersonalUnsigned'
}
function Notify-PersonalMenuChange {
 if(!('Unfolva.PersonalMenuNotify' -as [type])){Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
namespace Unfolva { public static class PersonalMenuNotify {
 [DllImport("shell32.dll")] public static extern void SHChangeNotify(uint eventId,uint flags,IntPtr a,IntPtr b);
}}
'@}
 [Unfolva.PersonalMenuNotify]::SHChangeNotify(0x08000000,0x3000,[IntPtr]::Zero,[IntPtr]::Zero)
}
function Sync-PersonalClassicMenu($registryHive=$null,[int]$windowsBuild=[Environment]::OSVersion.Version.Build,[bool]$forceVisible=$false) {
 # The packaged command also appears in the expanded menu. Hide only this
 # installation's redundant classic verbs; keep their preference and COM server.
 try{$latestPackages=@(Get-AppxPackage -Name $name -ErrorAction Stop)}catch{$latestPackages=@()}
 $binding=Get-PersonalPackageBinding $latestPackages $install
 $hive=if($registryHive){$registryHive}else{[Microsoft.Win32.RegistryKey]::OpenBaseKey([Microsoft.Win32.RegistryHive]::CurrentUser,[Microsoft.Win32.RegistryView]::Registry64)}
 try {
  $record=$hive.OpenSubKey('Software\IDEORIN\Unfolva')
  try{$latestOwner=if($record){$record.GetValue('IdentityOwner')};$latestKind=if($record){$record.GetValue('IdentityKind')}}finally{if($record){$record.Dispose()}}
  $hide=!$forceVisible -and (Test-PersonalMenuHealthy $latestPackages $binding $latestOwner $latestKind $windowsBuild)
  $changed=$false
  foreach($path in @('Software\Classes\*\shell\Unfolva','Software\Classes\Directory\shell\Unfolva')) {
   $menu=$hive.OpenSubKey($path,$true)
   try {
    if(!$menu){continue}
    $menuOwner=$menu.GetValue('UnfolvaOwner')
    $owned=if($menuOwner){SamePath $menuOwner $install}else{SamePath $menu.GetValue('Icon') (Join-Path $install 'unfolva.ico')}
    if(!$owned){continue}
    if($hide -and $null -eq $menu.GetValue('LegacyDisable')){$menu.SetValue('LegacyDisable','');$changed=$true}
    elseif(!$hide -and $null -ne $menu.GetValue('LegacyDisable')){$menu.DeleteValue('LegacyDisable',$false);$changed=$true}
   }finally{if($menu){$menu.Dispose()}}
  }
 }finally{if(!$registryHive){$hive.Dispose()}}
 if($changed){Notify-PersonalMenuChange}
}
function Prepare-PersonalMenuRemoval($registryHive=$null) {
 # Windows can end a process using the identity during Remove-AppxPackage.
 # Make the fallback and ownership ledger safe before requesting that operation.
 $hive=if($registryHive){$registryHive}else{[Microsoft.Win32.RegistryKey]::OpenBaseKey([Microsoft.Win32.RegistryHive]::CurrentUser,[Microsoft.Win32.RegistryView]::Registry64)}
 try {
  $record=$hive.OpenSubKey('Software\IDEORIN\Unfolva',$true)
  try {
   if(!$record -or !(SamePath $record.GetValue('IdentityOwner') $install) -or $record.GetValue('IdentityKind') -ne 'PersonalUnsigned'){throw '菜单所有权已改变，未请求移除身份包。'}
   Sync-PersonalClassicMenu $hive ([Environment]::OSVersion.Version.Build) $true
   if(!(SamePath $record.GetValue('IdentityOwner') $install) -or $record.GetValue('IdentityKind') -ne 'PersonalUnsigned'){throw '菜单所有权在恢复传统入口时已改变，未清理登记或移除身份包。'}
   $record.DeleteValue('IdentityOwner',$false)
   $record.DeleteValue('IdentityKind',$false)
  }finally{if($record){$record.Dispose()}}
 }finally{if(!$registryHive){$hive.Dispose()}}
}
function Restore-PersonalRemovalOwner($registeredPackages,$registryHive=$null) {
 # A failed removal may still leave the package. Recover only an empty ledger
 # whose actual package binding remains this installation; never replace an owner.
 $binding=Get-PersonalPackageBinding $registeredPackages $install
 if(!$binding.Matches){return}
 $hive=if($registryHive){$registryHive}else{[Microsoft.Win32.RegistryKey]::OpenBaseKey([Microsoft.Win32.RegistryHive]::CurrentUser,[Microsoft.Win32.RegistryView]::Registry64)}
 try {
  $record=$hive.OpenSubKey('Software\IDEORIN\Unfolva',$true)
  try {
   if(!$record -or $record.GetValue('IdentityOwner') -or $record.GetValue('IdentityKind')){return}
   $record.SetValue('IdentityOwner',$install)
   $record.SetValue('IdentityKind','PersonalUnsigned')
  }finally{if($record){$record.Dispose()}}
 }finally{if(!$registryHive){$hive.Dispose()}}
}
if($Action -eq 'SyncMenu'){Sync-PersonalClassicMenu;exit 0}
if($Action -eq 'MenuState'){
 $binding=Get-PersonalPackageBinding $packages $install
 if(Test-PersonalMenuHealthy $packages $binding $owner $kind){Write-Output 'UNFOLVA_HEALTHY_PERSONAL_MENU'}else{Write-Output 'UNFOLVA_CLASSIC_MENU_FALLBACK'}
 exit 0
}
function Can-RollbackPersonalPackage($binding,[string]$installPath,[version]$bundledVersion,[int]$initialPackageCount,[bool]$deploymentSucceeded,[string]$recordedOwner,[string]$recordedKind) {
 if($initialPackageCount -ne 0 -or !$deploymentSucceeded -or !$binding.Matches -or $binding.Version -ne $bundledVersion){return $false}
 return ((SamePath $recordedOwner $installPath) -and $recordedKind -eq 'PersonalUnsigned') -or ([string]::IsNullOrEmpty($recordedOwner) -and [string]::IsNullOrEmpty($recordedKind))
}
function PersonalPackageVersion([string]$packagePath) {
 if(!(Test-Path -LiteralPath $packagePath)){throw '缺少未签名个人测试身份包。'}
 Add-Type -AssemblyName System.IO.Compression.FileSystem
 $packageZip=[IO.Compression.ZipFile]::OpenRead($packagePath)
 try {
  $entry=$packageZip.GetEntry('AppxManifest.xml');if(!$entry){throw '身份包缺少清单。'}
  $reader=[IO.StreamReader]::new($entry.Open());try{[xml]$manifest=$reader.ReadToEnd()}finally{$reader.Dispose()}
  if($manifest.Package.Identity.Name -cne $name -or $manifest.Package.Identity.Publisher -cne $publisher){throw '个人身份包标识不匹配。'}
  return [version]$manifest.Package.Identity.Version
 }finally{$packageZip.Dispose()}
}
if($Action -eq 'Status') {
 $binding=Get-PersonalPackageBinding $packages $install
 if($packages.Count -eq 0){Write-Output 'Windows 11 新菜单未启用。个人测试版启用时需要管理员确认。'}
 elseif((SamePath $owner $install) -and $kind -eq 'PersonalUnsigned' -and $binding.Matches){
  if($packages.Count -ne 1){throw '个人身份包状态异常，请检查后重试。'}
  $registeredVersion=[version]$packages[0].Version
  $bundledVersion=PersonalPackageVersion (Join-Path $install 'Unfolva.Shell.personal.msix')
  if($registeredVersion -lt $bundledVersion){Write-Output "已登记旧版菜单（$registeredVersion），程序自带 $bundledVersion。请点击「启用新菜单」完成更新。"}
  elseif($registeredVersion -gt $bundledVersion){Write-Output "已登记较新菜单（$registeredVersion），程序自带 $bundledVersion；未降级。请在资源管理器中检查。"}
  else{Write-Output "个人版新菜单已登记（$registeredVersion）；请在资源管理器中检查实际操作。"}
 }
 elseif($binding.Matches -and [string]::IsNullOrEmpty($owner) -and [string]::IsNullOrEmpty($kind)){
  $bundledVersion=PersonalPackageVersion (Join-Path $install 'Unfolva.Shell.personal.msix')
  if(Can-RecoverPersonalOwner $binding $owner $kind $bundledVersion){Write-Output "当前目录菜单已登记（$($binding.Version)），需更新登记记录。请点击「启用新菜单」完成更新。"}
  else{Write-Output "当前目录已登记较新菜单（$($binding.Version)），程序自带 $bundledVersion；未降级或修改登记记录。"}
 }
 else{Write-Output '发现已有个人测试身份，但不属于此目录或外部路径无法核验；未修改。'}
 exit 0
}
if($Action -eq 'Remove') {
 if((SamePath $owner $install) -and $kind -eq 'PersonalUnsigned' -and ($packages.Count -eq 0 -or (Get-PersonalPackageBinding $packages $install).Matches)) {
  Prepare-PersonalMenuRemoval
  try{foreach($p in $packages){Remove-AppxPackage -Package $p.PackageFullName -ErrorAction Stop}}
  catch{
   $removalError=$_
   try{Restore-PersonalRemovalOwner @(Get-AppxPackage -Name $name -ErrorAction Stop);Sync-PersonalClassicMenu}catch{}
   throw $removalError
  }
  Sync-PersonalClassicMenu
  Write-Output 'Windows 11 新菜单已移除，需要时可重新启用。'
 } elseif($packages.Count -eq 0) {
  Sync-PersonalClassicMenu
  Write-Output 'Windows 11 新菜单未启用，无需移除。'
 } else {
  Write-Output '已有新菜单身份属于其他安装目录，未移除。'
 }
 exit 0
}
if([Environment]::OSVersion.Version.Build -lt 22000){throw '未签名个人测试身份包需要 Windows 11。'}
if(!(Test-Path -LiteralPath (Join-Path $install 'Ideorin.Archiver.exe')) -or !(Test-Path -LiteralPath (Join-Path $install 'Unfolva.Shell.dll')) -or !(Test-Path -LiteralPath (Join-Path $install 'Unfolva.MenuHost.exe'))){throw '程序或右键组件不存在，未注册新菜单。'}
$path=Join-Path $install 'Unfolva.Shell.personal.msix'
if($ExpectedPackageSha256){
 if($ExpectedPackageSha256 -notmatch '^[0-9A-Fa-f]{64}$'){throw '身份包校验值无效，未登记。'}
 $stream=[IO.File]::OpenRead($path);$hash=[Security.Cryptography.SHA256]::Create()
 try{$actualHash=[BitConverter]::ToString($hash.ComputeHash($stream)).Replace('-','')}finally{$hash.Dispose();$stream.Dispose()}
 if($actualHash -ne $ExpectedPackageSha256){throw '身份包与登记助手不匹配，未登记。请重新安装完整程序。'}
}
$expectedVersion=PersonalPackageVersion $path
$binding=Get-PersonalPackageBinding $packages $install
$recoverOwner=Can-RecoverPersonalOwner $binding $owner $kind $expectedVersion
if($Action -in @('PrepareInstall','Install') -and $recoverOwner -and $binding.Version -eq $expectedVersion) {
 if(Repair-PersonalIdentityLedger $expectedVersion){
  Sync-PersonalClassicMenu
  Write-Output "当前安装目录已恢复个人版新菜单登记（$expectedVersion）。请在资源管理器中检查实际操作。"
  exit 0
 }
 throw '现有菜单包或安装所有权发生变化，未恢复登记。请刷新状态后重试。'
}
if($packages.Count -gt 0){
 if(!$binding.Matches -or (!((SamePath $owner $install) -and $kind -eq 'PersonalUnsigned') -and !$recoverOwner)){throw '同名个人测试身份已存在但不属于此安装目录；未覆盖。'}
 if($packages.Count -ne 1){throw '个人身份包状态异常，未更新。'}
 if([version]$packages[0].Version -gt $expectedVersion){throw '系统中的身份包版本更新，未降级。'}
 if([version]$packages[0].Version -eq $expectedVersion -and !$recoverOwner){if($Action -ne 'PrepareInstall'){Sync-PersonalClassicMenu};Write-Output "当前安装目录已启用个人版新菜单（$expectedVersion）。请在资源管理器中检查实际操作。";exit 0}
}
if(($owner -or $kind) -and (!(SamePath $owner $install) -or $kind -ne 'PersonalUnsigned')){throw '已有其他身份包或目录拥有启匣集成；未覆盖。'}
$helper=Join-Path $install 'integration\Unfolva.IdentitySetup.exe'
if($Action -eq 'PrepareInstall') {
 if(!(Test-Path -LiteralPath $helper)){throw '缺少菜单登记助手，请重新安装完整程序。'}
 Write-Output 'UNFOLVA_IDENTITY_INSTALL_REQUIRED'
 exit 0
}
$currentPrincipal=[Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
if($Action -eq 'Install' -and $currentPrincipal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)){$Action='ElevatedInstall';$ExpectedUserSid=$sid}
if($Action -eq 'ElevatedInstall') {
 if(!$ExpectedUserSid -or $sid -ne $ExpectedUserSid){throw '管理员账户与当前用户不同，未安装身份包。'}
 $principal=[Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
 if(!$principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)){throw '需要管理员权限。'}
 $deploymentSucceeded=$false
 if(!$binding.Matches -or $binding.Version -ne $expectedVersion){Add-AppxPackage -Path $path -ExternalLocation $install -AllowUnsigned -ErrorAction Stop;$deploymentSucceeded=$true}
 try {
  $registered=@(Get-AppxPackage -Name $name)
  $confirmed=Get-PersonalPackageBinding $registered $install
  if(!$confirmed.Matches -or $confirmed.Version -ne $expectedVersion){throw '身份包登记后无法确认版本或外部安装目录。'}
  $latest=[Microsoft.Win32.Registry]::CurrentUser.OpenSubKey('Software\IDEORIN\Unfolva')
  try{$latestOwner=if($latest){$latest.GetValue('IdentityOwner')};$latestKind=if($latest){$latest.GetValue('IdentityKind')}}finally{if($latest){$latest.Dispose()}}
  if(!((SamePath $latestOwner $install) -and $latestKind -eq 'PersonalUnsigned') -and !(Can-RecoverPersonalOwner $confirmed $latestOwner $latestKind $expectedVersion)){throw '身份包登记记录已被其他安装改变；未覆盖所有权。'}
  if(!(Test-Path -LiteralPath $base)){New-Item -Path $base -Force|Out-Null}
  Set-ItemProperty -LiteralPath $base -Name 'IdentityOwner' -Value $install
  Set-ItemProperty -LiteralPath $base -Name 'IdentityKind' -Value 'PersonalUnsigned'
 }catch{
  $registrationFailure=$_
  # Never remove a same-name package merely because this invocation started with
  # none. Another install may have established a different binding or ownership.
  try {
   $rollbackPackages=@(Get-AppxPackage -Name $name -ErrorAction Stop)
   $rollbackBinding=Get-PersonalPackageBinding $rollbackPackages $install
   $rollbackRecord=[Microsoft.Win32.Registry]::CurrentUser.OpenSubKey('Software\IDEORIN\Unfolva')
   try{$rollbackOwner=if($rollbackRecord){$rollbackRecord.GetValue('IdentityOwner')};$rollbackKind=if($rollbackRecord){$rollbackRecord.GetValue('IdentityKind')}}finally{if($rollbackRecord){$rollbackRecord.Dispose()}}
   if(Can-RollbackPersonalPackage $rollbackBinding $install $expectedVersion $packages.Count $deploymentSucceeded $rollbackOwner $rollbackKind){Remove-AppxPackage -Package $rollbackPackages[0].PackageFullName -ErrorAction Stop}
  }catch{ } # Preserve the original error; uncertain ownership leaves the package intact.
  throw $registrationFailure
 }
 Sync-PersonalClassicMenu
 exit 0
}
if(!(Test-Path -LiteralPath $helper)){throw '缺少菜单登记助手，请重新安装完整程序。'}
try{$process=Start-Process -FilePath $helper -ArgumentList @('/USER_SID='+$sid) -WindowStyle Normal -Wait -PassThru}catch{throw '未获得管理员确认；新菜单未启用，其他已安装功能不受影响。'}
$registered=@(Get-AppxPackage -Name $name)
$confirmed=Get-PersonalPackageBinding $registered $install
if($process.ExitCode -ne 0 -or !$confirmed.Matches -or $confirmed.Version -ne $expectedVersion){throw 'Windows 未确认个人测试身份包注册；新菜单未启用。'}
Write-Output '个人测试身份包已登记，Windows 11 新菜单仍需在资源管理器中检查。'
