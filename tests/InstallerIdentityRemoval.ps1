# SPDX-License-Identifier: MIT
# Exercises production uninstall guards with synthetic package/registry data.
# Never registers/removes a real package or writes the user's registry.
param([string]$Report)
$ErrorActionPreference='Stop'
$env:TEMP='E:\Codex\Temp';$env:TMP=$env:TEMP
if(!(Test-Path -LiteralPath (Join-Path $PSHOME 'powershell.exe'))){throw 'Run this installer-host regression under Windows PowerShell 5.1.'}
$source=Join-Path (Split-Path -Parent $PSScriptRoot) 'installer\InstallerSupport.ps1'
$tokens=$null;$parseErrors=$null
$ast=[Management.Automation.Language.Parser]::ParseFile($source,[ref]$tokens,[ref]$parseErrors)
if($parseErrors.Count){throw ($parseErrors|Out-String)}
foreach($functionName in @('EqualPath','CheckTree','PersonalIdentityExternalPath','PersonalIdentitiesBoundHere','AssertPersonalIdentityRemovable','RemoveIdentity')){
 $node=$ast.Find({param($candidate) $candidate -is [Management.Automation.Language.FunctionDefinitionAst] -and $candidate.Name -eq $functionName},$true)
 if(!$node){throw "Missing production function: $functionName"}
 . ([scriptblock]::Create($node.Extent.Text))
}
$switch=$ast.Find({param($candidate) $candidate -is [Management.Automation.Language.SwitchStatementAst]},$true)
$preflight=@($switch.Clauses|Where-Object{$_.Item1.Value -eq 'PreflightRemove'})[0].Item2
if(!$preflight){throw 'Missing production PreflightRemove action.'}
$preflightBody=[scriptblock]::Create($preflight.Extent.Text.Trim().Substring(1,$preflight.Extent.Text.Trim().Length-2))
$rows=[Collections.Generic.List[object]]::new()
function Check([string]$label,[bool]$passed){$rows.Add([pscustomobject]@{name=$label;passed=$passed});if(!$passed){throw $label}}
$nativeEvidence=@(Get-AppxPackage -Name 'IDEORIN.Unfolva.ShellPersonal' -ErrorAction Stop | ForEach-Object {
 [pscustomobject]@{packageFullName=$_.PackageFullName;externalPath=(PersonalIdentityExternalPath $_.PackageFullName)}
})
foreach($entry in $nativeEvidence){Check 'Native external-path query is readable without changing the installed package' ([IO.Path]::IsPathRooted($entry.externalPath))}
$fixture=Join-Path $env:TEMP ('Unfolva-InstallerIdentityRemoval-'+[guid]::NewGuid().ToString('N'))
$install=Join-Path $fixture 'Install'
$base='Software\IDEORIN\Unfolva'
[IO.Directory]::CreateDirectory((Join-Path $install 'integration'))|Out-Null
$sentinel=Join-Path $install 'keep.txt'
$marker=Join-Path $fixture 'synthetic-removal-called.txt'
[IO.File]::WriteAllText($sentinel,'Preserve installation until package removal is confirmed.')
$sentinelHash=(Get-FileHash -LiteralPath $sentinel).Hash
$child="param([string]`$Action,[string]`$InstallDirectory)`r`n[IO.File]::WriteAllText('$marker','called')`r`nexit 0`r`n"
[IO.File]::WriteAllText((Join-Path $install 'integration\register-personal-identity.ps1'),$child)
function ResetCase {
 if(Test-Path -LiteralPath $marker){Remove-Item -LiteralPath $marker}
 $script:recordedOwner='';$script:recordedKind='';$script:queryFailure=$false;$script:pathFailure=$false;$script:releaseOnInvoke=$false
 $script:packages=@([pscustomobject]@{Name='IDEORIN.Unfolva.ShellPersonal';Publisher='CN=IDEORIN, OID.2.25.311729368913984317654407730594956997722=1';Version='1.0.0.6';PackageFullName='synthetic-personal-package'})
 $script:externalPath=$install
}
function Value($path,$name=''){if($name -eq 'IdentityOwner'){return $script:recordedOwner};if($name -eq 'IdentityKind'){return $script:recordedKind}}
function Get-AppxPackage {
 param($Name,$ErrorAction)
 if($script:queryFailure){throw 'Synthetic package enumeration failure'}
 if($script:releaseOnInvoke -and (Test-Path -LiteralPath $marker)){return}
 $script:packages
}
function PersonalIdentityExternalPath([string]$fullName){if($script:pathFailure){throw 'Synthetic external-path query failure'};return $script:externalPath}
function Rejected([scriptblock]$action){try{& $action;return $false}catch{return $true}}
function KeptFiles {return (Test-Path -LiteralPath $sentinel) -and (Get-FileHash -LiteralPath $sentinel).Hash -eq $sentinelHash}
ResetCase
Check 'Missing owner on a bound package is rejected by the actual preflight action before file deletion' ((Rejected $preflightBody) -and (KeptFiles) -and !(Test-Path -LiteralPath $marker))
ResetCase
Check 'Direct RemoveIdentity also refuses missing ownership before calling any removal script' ((Rejected {RemoveIdentity}) -and !(Test-Path -LiteralPath $marker) -and (KeptFiles))
ResetCase;$script:recordedOwner=$install
Check 'Partial ownership with missing kind is rejected' (Rejected {AssertPersonalIdentityRemovable})
ResetCase;$script:recordedKind='PersonalUnsigned'
Check 'Partial ownership with missing owner is rejected' (Rejected {AssertPersonalIdentityRemovable})
ResetCase;$script:recordedOwner='E:\Other';$script:recordedKind='PersonalUnsigned'
Check 'Conflicting directory ownership is not adopted' ((Rejected {RemoveIdentity}) -and !(Test-Path -LiteralPath $marker))
ResetCase;$script:recordedOwner=$install;$script:recordedKind='Trusted'
Check 'Conflicting identity kind is not reinterpreted' (Rejected {AssertPersonalIdentityRemovable})
ResetCase;$script:recordedOwner=$install;$script:recordedKind='PersonalUnsigned'
Check 'Verified current-directory owner is eligible for normal removal' (!(Rejected $preflightBody) -and (KeptFiles))
ResetCase;$script:externalPath=$install+'-other'
Check 'Another installation binding is left untouched and does not block this unrelated directory' (!(Rejected {RemoveIdentity}) -and !(Test-Path -LiteralPath $marker) -and (KeptFiles))
ResetCase;$script:packages=@()
Check 'No registered personal package remains an allowed no-op' (!(Rejected {RemoveIdentity}) -and !(Test-Path -LiteralPath $marker))
ResetCase;$script:queryFailure=$true
Check 'Package enumeration failure refuses deletion' ((Rejected $preflightBody) -and (KeptFiles))
ResetCase;$script:pathFailure=$true
Check 'Unknown actual external binding refuses deletion' ((Rejected $preflightBody) -and (KeptFiles))
ResetCase;$script:packages[0].Publisher='CN=Other'
Check 'Unexpected publisher bound to this directory refuses deletion' (Rejected {AssertPersonalIdentityRemovable})
ResetCase;$script:packages=@($script:packages[0],$script:packages[0]);$script:recordedOwner=$install;$script:recordedKind='PersonalUnsigned'
Check 'Ambiguous multiple bindings refuse deletion' (Rejected {AssertPersonalIdentityRemovable})
ResetCase;$script:recordedOwner=$install.ToUpperInvariant()+'\';$script:recordedKind='PersonalUnsigned'
Check 'Canonical case and trailing separator accept matching ownership' (!(Rejected {AssertPersonalIdentityRemovable}))
ResetCase;$script:recordedOwner=$install;$script:recordedKind='PersonalUnsigned';$script:releaseOnInvoke=$true
Check 'Restored explicit ownership permits removal only after the package binding disappears' (!(Rejected {RemoveIdentity}) -and (Test-Path -LiteralPath $marker) -and (KeptFiles))
ResetCase;$script:recordedOwner=$install;$script:recordedKind='PersonalUnsigned'
Check 'A successful child exit that leaves the package bound is rejected before file deletion' ((Rejected {RemoveIdentity}) -and (Test-Path -LiteralPath $marker) -and (KeptFiles))
$result=[ordered]@{recordedAt=(Get-Date).ToString('o');passed=$true;scope='Production preflight/removal control flow with synthetic bindings/ownership and a harmless child-script marker; real native API read only; no package changes, registry writes or GUI';sourceSha256=(Get-FileHash -LiteralPath $source).Hash;fixture=$fixture;nativeEvidence=$nativeEvidence;results=@($rows)}
if($Report){$result|ConvertTo-Json -Depth 7|Set-Content -LiteralPath $Report -Encoding UTF8}
$result|ConvertTo-Json -Depth 7
