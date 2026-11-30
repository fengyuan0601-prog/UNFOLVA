# SPDX-License-Identifier: MIT
# Executes the exact production encoded transport with read-only script actions.
# Never starts the elevated helper or registers/removes an identity package.
param([Parameter(Mandatory=$true)][string]$PayloadDirectory,[Parameter(Mandatory=$true)][string]$Report)
$ErrorActionPreference='Stop'
$project=Split-Path -Parent $PSScriptRoot
$payload=[IO.Path]::GetFullPath($PayloadDirectory)
foreach($path in @($payload,$Report)){if(![IO.Path]::GetPathRoot([IO.Path]::GetFullPath($path)).Equals('E:\',[StringComparison]::OrdinalIgnoreCase)){throw 'Transport test inputs and reports must stay on E:.'}}
$env:TEMP='E:\Codex\Temp';$env:TMP=$env:TEMP
$metadata=Get-Content -LiteralPath (Join-Path $payload 'integration\identity-transport.json') -Raw|ConvertFrom-Json
$script=Join-Path $project 'scripts\register-personal-identity.ps1'
if($metadata.scriptFileSha256 -ne (Get-FileHash -LiteralPath $script).Hash){throw 'Test source differs from the embedded script.'}
if($metadata.helperSha256 -ne (Get-FileHash -LiteralPath (Join-Path $payload 'integration\Unfolva.IdentitySetup.exe')).Hash){throw 'Helper metadata differs from the built helper.'}
$encoded=[Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes([IO.File]::ReadAllText($script)))
$chunks=@(for($offset=0;$offset -lt $encoded.Length;$offset+=512){$encoded.Substring($offset,[Math]::Min(512,$encoded.Length-$offset))})
if($chunks.Count -ne $metadata.chunkCount -or $metadata.conservativeCommandCharacters -ge 1024){throw 'Unexpected bounded command transport.'}
$before=@(Get-AppxPackage -Name IDEORIN.Unfolva.ShellPersonal|ForEach-Object PackageFullName)
if($before.Count -ne 1 -or $before[0] -notlike '*_1.0.0.7_*'){throw 'Expected existing 1.0.0.7 identity for read-only checks.'}
$work=Join-Path $env:TEMP ('Unfolva-IdentityTransport-'+[guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work|Out-Null
$rows=[Collections.Generic.List[object]]::new()
function Check([string]$name,[bool]$passed){$rows.Add([pscustomobject]@{name=$name;passed=$passed});if(!$passed){throw $name}}
function RunTransport([string]$action,[string]$directory,[switch]$Corrupt) {
 if($action -notin @('Status','PrepareInstall')){throw 'Only read-only transport actions are permitted.'}
 $start=[Diagnostics.ProcessStartInfo]::new((Join-Path $env:WINDIR 'System32\WindowsPowerShell\v1.0\powershell.exe'))
 $start.UseShellExecute=$false;$start.CreateNoWindow=$true
 $start.RedirectStandardOutput=$true;$start.RedirectStandardError=$true
 $start.StandardOutputEncoding=[Text.UTF8Encoding]::new($false);$start.StandardErrorEncoding=[Text.UTF8Encoding]::new($false)
 foreach($arg in @('-NoLogo','-NoProfile','-NonInteractive','-ExecutionPolicy','Bypass','-EncodedCommand',$metadata.wrapperBase64)){$start.ArgumentList.Add($arg)}
 $start.Environment['UFC']=($chunks.Count-1).ToString()
 for($index=0;$index -lt $chunks.Count;$index++){$start.Environment['UFS'+$index]=$chunks[$index]}
 if($Corrupt){$start.Environment['UFS0']='!invalid-base64!'}
 $start.Environment['UFA']=$action;$start.Environment['UFI']=$directory
 $start.Environment['UFU']=[Security.Principal.WindowsIdentity]::GetCurrent().User.Value
 $start.Environment['UFH']=$metadata.packageSha256
 $process=[Diagnostics.Process]::Start($start)
 try {
  $output=$process.StandardOutput.ReadToEndAsync();$errors=$process.StandardError.ReadToEndAsync()
  if(!$process.WaitForExit(30000)){$process.Kill($true);throw 'Transport child exceeded its deadline.'}
  [pscustomobject]@{exitCode=$process.ExitCode;output=$output.GetAwaiter().GetResult();error=$errors.GetAwaiter().GetResult()}
 }finally{$process.Dispose()}
}
$failure=$null
try {
 $status=RunTransport 'Status' 'E:\Codex\Programs\UNFOLVA'
 Check 'Embedded UTF-8 script returns accurate Chinese status through encoded production wrapper' ($status.exitCode -eq 0 -and $status.output.Contains('个人版新菜单已登记（1.0.0.7）'))
 $prepare=RunTransport 'PrepareInstall' 'E:\Codex\Programs\UNFOLVA'
 Check 'Idempotent preparation completes without requesting elevation' ($prepare.exitCode -eq 0 -and $prepare.output.Contains('1.0.0.7') -and !$prepare.output.Contains('INSTALL_REQUIRED'))
 $unicode=RunTransport 'Status' (Join-Path $work "中文目录 ' 空格")
 Check 'Unicode, spaces and apostrophe remain argument data' ($unicode.exitCode -eq 0 -and $unicode.output.Contains('不属于此目录'))
 $marker=Join-Path $work 'unexpected-injection.txt'
 $attack=RunTransport 'Status' ("E:\目录';[IO.File]::WriteAllText('"+$marker+"','unexpected');#")
 Check 'Script-like directory text is not evaluated' (!(Test-Path -LiteralPath $marker) -and ($attack.exitCode -ne 0 -or $attack.output.Contains('不属于此目录')))
 $corrupt=RunTransport 'Status' 'E:\Codex\Programs\UNFOLVA' -Corrupt
 Check 'Corrupted script transport fails without success output' ($corrupt.exitCode -ne 0 -and !$corrupt.output.Contains('新菜单已登记'))
 $after=@(Get-AppxPackage -Name IDEORIN.Unfolva.ShellPersonal|ForEach-Object PackageFullName)
 Check 'Read-only and rejecting cases preserve actual package registration' (($before -join '|') -ceq ($after -join '|'))
}catch{$failure=$_.Exception.Message}
$result=[ordered]@{recordedAt=(Get-Date).ToString('o');passed=(!$failure);scope='Production encoded PowerShell transport with read-only or rejecting actions; no elevated helper execution, package registration or GUI acceptance';helperSha256=$metadata.helperSha256;scriptSha256=$metadata.scriptFileSha256;packageSha256=$metadata.packageSha256;chunkCount=$chunks.Count;conservativeCommandCharacters=$metadata.conservativeCommandCharacters;fixture=$work;results=@($rows);error=$failure}
$result|ConvertTo-Json -Depth 6|Set-Content -LiteralPath $Report -Encoding utf8
$result|ConvertTo-Json -Depth 6
if($failure){throw $failure}
