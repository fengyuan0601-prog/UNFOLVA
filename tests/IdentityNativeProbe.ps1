# SPDX-License-Identifier: MIT
# Only the separately named, compile-time non-elevated Status probe is run.
param([Parameter(Mandatory=$true)][string]$ProbeDirectory,[Parameter(Mandatory=$true)][string]$Report)
$ErrorActionPreference='Stop'
foreach($path in @($ProbeDirectory,$Report)){if(![IO.Path]::GetPathRoot([IO.Path]::GetFullPath($path)).Equals('E:\',[StringComparison]::OrdinalIgnoreCase)){throw 'Native probe paths must stay on E:.'}}
$env:TEMP='E:\Codex\Temp';$env:TMP=$env:TEMP
$root=[IO.Path]::GetFullPath($ProbeDirectory).TrimEnd('\')
$exe=Join-Path $root 'integration\Unfolva.IdentityTransportProbe.exe'
$metadata=Get-Content -LiteralPath (Join-Path $root 'integration\identity-transport-probe.json') -Raw|ConvertFrom-Json
if($metadata.readOnlyProbe -ne $true -or $metadata.helperSha256 -ne (Get-FileHash -LiteralPath $exe).Hash){throw 'Not the expected read-only probe.'}
$principal=[Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
if($principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)){throw 'Run this probe from a non-elevated process.'}
$before=@(Get-AppxPackage -Name IDEORIN.Unfolva.ShellPersonal|ForEach-Object PackageFullName)
$package=Join-Path $root 'Unfolva.Shell.personal.msix';$packageHash=(Get-FileHash -LiteralPath $package).Hash
$rows=[Collections.Generic.List[object]]::new()
function Check([string]$name,[bool]$passed){$rows.Add([pscustomobject]@{name=$name;passed=$passed});if(!$passed){throw $name}}
function RunProbe([string]$directory=$root){
 $start=[Diagnostics.ProcessStartInfo]::new($exe);$start.UseShellExecute=$false;$start.CreateNoWindow=$true
 $start.ArgumentList.Add('/S');$start.ArgumentList.Add('/USER_SID='+[Security.Principal.WindowsIdentity]::GetCurrent().User.Value)
 $start.ArgumentList.Add('/PROBE_INSTALL_ROOT='+$directory)
 $process=[Diagnostics.Process]::Start($start)
 try{if(!$process.WaitForExit(30000)){$process.Kill($true);throw 'Native probe exceeded its deadline.'};return $process.ExitCode}finally{$process.Dispose()}
}
$failure=$null;$work=$null
try{
 Check 'Native directory pinning and embedded Status transport succeed without elevation' ((RunProbe) -eq 0)
 $held=[IO.File]::Open($package,[IO.FileMode]::Open,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None)
 try{$locked=RunProbe}finally{$held.Dispose()}
 Check 'A package already held for writing is rejected before PowerShell execution' ($locked -ne 0)
 Check 'After releasing the conflict, native transport succeeds again' ((RunProbe) -eq 0)
 $work=Join-Path $env:TEMP ('Unfolva-NativePin-'+[guid]::NewGuid().ToString('N'));New-Item -ItemType Directory -Path $work|Out-Null
 $junction=Join-Path $work 'junction';New-Item -ItemType Junction -Path $junction -Target $root|Out-Null
 Check 'A reparse-point installation ancestor is rejected' ((RunProbe $junction) -ne 0)
 Check 'Package bytes remain unchanged' ((Get-FileHash -LiteralPath $package).Hash -eq $packageHash)
 $after=@(Get-AppxPackage -Name IDEORIN.Unfolva.ShellPersonal|ForEach-Object PackageFullName)
 Check 'Native probes preserve actual registration' (($before -join '|') -ceq ($after -join '|'))
}catch{$failure=$_.Exception.Message}
$result=[ordered]@{recordedAt=(Get-Date).ToString('o');passed=(!$failure);scope='Actual silent non-elevated native probe, read-only Status only; tests directory/package locks and transport, not elevated registration or GUI';probeSha256=$metadata.helperSha256;packageSha256=$packageHash;fixture=$work;results=@($rows);error=$failure}
$result|ConvertTo-Json -Depth 6|Set-Content -LiteralPath $Report -Encoding utf8
$result|ConvertTo-Json -Depth 6
if($failure){throw $failure}
