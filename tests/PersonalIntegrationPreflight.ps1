# SPDX-License-Identifier: MIT
# Read-only system checks and rejecting fixture inputs; never launches UAC or registers a package.
param([Parameter(Mandatory=$true)][string]$PayloadDirectory,[Parameter(Mandatory=$true)][string]$Report)
$ErrorActionPreference='Stop'
$project=Split-Path -Parent $PSScriptRoot
$payload=[IO.Path]::GetFullPath($PayloadDirectory)
foreach($path in @($payload,$Report)){if(![IO.Path]::GetPathRoot([IO.Path]::GetFullPath($path)).Equals('E:\',[StringComparison]::OrdinalIgnoreCase)){throw 'Test files must stay on E:.'}}
$work=Join-Path 'E:\Codex\Temp' ('Unfolva-IntegrationPreflight-'+[guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work|Out-Null
foreach($file in @('Ideorin.Archiver.exe','Unfolva.MenuHost.exe','Unfolva.Shell.dll','Unfolva.Shell.personal.msix')){Copy-Item -LiteralPath (Join-Path $payload $file) -Destination $work}
$script=Join-Path $project 'scripts\register-personal-identity.ps1'
$ps=Join-Path $env:WINDIR 'System32\WindowsPowerShell\v1.0\powershell.exe'
$before=@(Get-AppxPackage -Name 'IDEORIN.Unfolva.ShellPersonal'|ForEach-Object PackageFullName)
$rows=[Collections.Generic.List[object]]::new()
function Check([string]$name,[bool]$passed){$rows.Add([pscustomobject]@{name=$name;passed=$passed});if(!$passed){throw $name}}
function Reject([string]$name,[string[]]$arguments,[string]$message){
 $output=& $ps -NoLogo -NoProfile -NonInteractive -WindowStyle Hidden -ExecutionPolicy Bypass -File $script @arguments 2>&1|Out-String
 $code=$LASTEXITCODE
 $output|Set-Content -LiteralPath (Join-Path $work ($rows.Count.ToString()+'.log')) -Encoding utf8
 Check $name ($code -ne 0 -and $output.Contains($message) -and $output -notmatch 'CategoryInfo|FullyQualifiedErrorId|所在位置')
}
$actualHash=(Get-FileHash -LiteralPath (Join-Path $work 'Unfolva.Shell.personal.msix')).Hash
& (Join-Path $PSScriptRoot 'PersonalIdentityManifestContract.ps1') -PackagePath (Join-Path $work 'Unfolva.Shell.personal.msix') | Out-Null
Check 'Personal package satisfies precise registry virtualization exclusions' $true
Reject 'Malformed hash rejects before any elevation or registration' @('-Action','Install','-InstallDirectory',$work,'-ExpectedPackageSha256','invalid') '校验值无效'
Reject 'Mismatching package hash rejects before any elevation or registration' @('-Action','Install','-InstallDirectory',$work,'-ExpectedPackageSha256',('0'*64)) '登记助手不匹配'
if($before.Count -eq 0){
 Reject 'Different administrator SID rejects before privilege or registration' @('-Action','ElevatedInstall','-InstallDirectory',$work,'-ExpectedPackageSha256',$actualHash,'-ExpectedUserSid','S-1-0-0') '管理员账户与当前用户不同'
}else{
 Reject 'Existing identity cannot be taken over by another directory' @('-Action','ElevatedInstall','-InstallDirectory',$work,'-ExpectedPackageSha256',$actualHash,'-ExpectedUserSid','S-1-0-0') '同名个人测试身份已存在但不属于此安装目录'
}
$missing=Join-Path $work 'missing-components'
New-Item -ItemType Directory -Path $missing|Out-Null
Reject 'Missing application components reject before registration' @('-Action','Install','-InstallDirectory',$missing,'-ExpectedPackageSha256',$actualHash) '程序或右键组件不存在'
Add-Type -AssemblyName System.IO.Compression.FileSystem
$zip=[IO.Compression.ZipFile]::OpenRead((Join-Path $work 'Unfolva.Shell.personal.msix'))
try{$reader=[IO.StreamReader]::new($zip.GetEntry('AppxManifest.xml').Open());try{[xml]$manifest=$reader.ReadToEnd()}finally{$reader.Dispose()}}finally{$zip.Dispose()}
Check 'Menu-only identity belongs to its dedicated host, with no file activation extension' (@($manifest.SelectNodes('//*[@Category="windows.fileTypeAssociation"]')).Count -eq 0 -and $manifest.Package.Identity.Version -eq '1.0.0.8' -and $manifest.Package.Applications.Application.Executable -eq 'Unfolva.MenuHost.exe')
$version=[Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $payload 'integration\Unfolva.IdentitySetup.exe'))
Check 'Native elevation helper has branded product metadata' ($version.ProductName -eq '启匣 UNFOLVA' -and $version.FileDescription.Contains('菜单登记助手'))
if($before.Count -eq 0){
 New-Item -ItemType Directory -Path (Join-Path $work 'integration')|Out-Null
 Copy-Item -LiteralPath (Join-Path $payload 'integration\Unfolva.IdentitySetup.exe') -Destination (Join-Path $work 'integration\Unfolva.IdentitySetup.exe')
 $prepareOutput=& $ps -NoLogo -NoProfile -NonInteractive -WindowStyle Hidden -ExecutionPolicy Bypass -File $script -Action PrepareInstall -InstallDirectory $work -ExpectedPackageSha256 $actualHash 2>&1|Out-String
 $prepareCode=$LASTEXITCODE
 Check 'GUI preparation validates install inputs without elevation or registration' ($prepareCode -eq 0 -and $prepareOutput.Trim() -eq 'UNFOLVA_IDENTITY_INSTALL_REQUIRED')
}
$removeOutput=& $ps -NoLogo -NoProfile -NonInteractive -WindowStyle Hidden -ExecutionPolicy Bypass -File $script -Action Remove -InstallDirectory $work 2>&1|Out-String
$removeCode=$LASTEXITCODE
$expectedRemoveMessage=if($before.Count){'已有新菜单身份属于其他安装目录，未移除。'}else{'Windows 11 新菜单未启用，无需移除。'}
Check 'Removing from a fixture directory is an explicit safe no-op' ($removeCode -eq 0 -and $removeOutput.Contains($expectedRemoveMessage))
$after=@(Get-AppxPackage -Name 'IDEORIN.Unfolva.ShellPersonal'|ForEach-Object PackageFullName)
Check 'All rejected operations leave package registrations unchanged' (($before -join '|') -ceq ($after -join '|'))
$result=[ordered]@{recordedAt=(Get-Date).ToString('o');passed=$true;scope='Rejecting and safe no-op fixture operations only; no elevation, registration or GUI acceptance';scriptSha256=(Get-FileHash -LiteralPath $script).Hash;packageSha256=$actualHash;helperSha256=(Get-FileHash -LiteralPath (Join-Path $payload 'integration\Unfolva.IdentitySetup.exe')).Hash;fixture=$work;results=@($rows)}
$result|ConvertTo-Json -Depth 6|Set-Content -LiteralPath $Report -Encoding utf8
$result|ConvertTo-Json -Depth 6
exit 0
