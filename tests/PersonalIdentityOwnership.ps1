# SPDX-License-Identifier: MIT
# Runs production guard functions with synthetic package data; no deployment or registry changes.
param([string]$Report)
$ErrorActionPreference='Stop'
$env:TEMP='E:\Codex\Temp';$env:TMP=$env:TEMP
$script=Join-Path (Split-Path -Parent $PSScriptRoot) 'scripts\register-personal-identity.ps1'
$tokens=$null;$parseErrors=$null
$ast=[Management.Automation.Language.Parser]::ParseFile($script,[ref]$tokens,[ref]$parseErrors)
if($parseErrors.Count){throw ($parseErrors|Out-String)}
foreach($functionName in @('SamePath','Get-PersonalPackageExternalPath','Get-PersonalPackageBinding','Can-RecoverPersonalOwner','Can-RollbackPersonalPackage')){
 $node=$ast.Find({param($candidate) $candidate -is [Management.Automation.Language.FunctionDefinitionAst] -and $candidate.Name -eq $functionName},$true)
 if(!$node){throw "Missing production function: $functionName"}
 . ([scriptblock]::Create($node.Extent.Text))
}
$name='IDEORIN.Unfolva.ShellPersonal'
$publisher='CN=IDEORIN, OID.2.25.311729368913984317654407730594956997722=1'
$rows=[Collections.Generic.List[object]]::new()
function Check([string]$label,[bool]$passed){$rows.Add([pscustomobject]@{name=$label;passed=$passed});if(!$passed){throw $label}}
# Exercise the real documented read-only API against the current registered package,
# without requiring it to have been upgraded; this is evidence, not upgrade acceptance.
$actual=@(Get-AppxPackage -Name $name)
$actualBinding=Get-PersonalPackageBinding $actual 'E:\Codex\Programs\UNFOLVA'
if($actual.Count -eq 1){Check 'Native EffectiveExternal query returns an absolute path for the existing package' ($actualBinding.ExternalPath -and [IO.Path]::IsPathRooted($actualBinding.ExternalPath))}
function Get-PersonalPackageExternalPath([string]$fullName){if($script:failApi){throw 'Synthetic API failure'};return $script:externalPath}
$script:externalPath='E:\Codex\Programs\UNFOLVA'
$script:failApi=$false
$package=[pscustomobject]@{Name=$name;Publisher=$publisher;Version='1.0.0.6';PackageFullName='synthetic-package-full-name'}
$install='E:\Codex\Programs\UNFOLVA'
$binding=Get-PersonalPackageBinding @($package) $install
Check 'Missing owner and kind can recover only a verified matching old package' (Can-RecoverPersonalOwner $binding '' '' ([version]'1.0.0.7'))
Check 'Conflicting owner cannot be recovered' (!(Can-RecoverPersonalOwner $binding 'E:\Other' '' ([version]'1.0.0.7')))
Check 'Conflicting or partial kind cannot be recovered' (!(Can-RecoverPersonalOwner $binding '' 'PersonalUnsigned' ([version]'1.0.0.7')) -and !(Can-RecoverPersonalOwner $binding $install '' ([version]'1.0.0.7')))
Check 'Whitespace owner is not treated as an absent record' (!(Can-RecoverPersonalOwner $binding ' ' '' ([version]'1.0.0.7')))
Check 'Higher version is never adopted or downgraded' (!(Can-RecoverPersonalOwner $binding '' '' ([version]'1.0.0.5')))
$package.Version='1.0.0.7';$binding=Get-PersonalPackageBinding @($package) $install
Check 'Same-version lost record can be recovered after verified binding' (Can-RecoverPersonalOwner $binding '' '' ([version]'1.0.0.7'))
$script:externalPath='E:\Codex\Programs\UNFOLVA-other'
Check 'Prefix-neighbor external directory is rejected' (!(Get-PersonalPackageBinding @($package) $install).Matches)
$script:externalPath='e:\codex\programs\UNFOLVA\'
Check 'Canonical case and trailing separator do not create a false mismatch' ((Get-PersonalPackageBinding @($package) $install).Matches)
$script:failApi=$true
Check 'Unavailable or failing external-path API fails closed' (!(Get-PersonalPackageBinding @($package) $install).Matches)
$script:failApi=$false
$package.Name='Other.Product'
Check 'Same-looking package from another identity is rejected' (!(Get-PersonalPackageBinding @($package) $install).Matches)
$package.Name=$name;$package.Publisher='CN=Other'
Check 'Unexpected publisher is rejected' (!(Get-PersonalPackageBinding @($package) $install).Matches)
$package.Publisher=$publisher
Check 'Zero or multiple registrations cannot establish ownership' (!(Get-PersonalPackageBinding @() $install).Matches -and !(Get-PersonalPackageBinding @($package,$package) $install).Matches)
$binding=Get-PersonalPackageBinding @($package) $install
Check 'Only a newly deployed exact package with empty ownership can roll back' (Can-RollbackPersonalPackage $binding $install ([version]'1.0.0.7') 0 $true '' '')
Check 'An existing package is never removed by rollback' (!(Can-RollbackPersonalPackage $binding $install ([version]'1.0.0.7') 1 $true '' ''))
Check 'Failed or skipped deployment does not authorize removal' (!(Can-RollbackPersonalPackage $binding $install ([version]'1.0.0.7') 0 $false '' ''))
Check 'A different version is never removed by rollback' (!(Can-RollbackPersonalPackage $binding $install ([version]'1.0.0.8') 0 $true '' ''))
Check 'Concurrent conflicting or partial ownership prevents rollback removal' (!(Can-RollbackPersonalPackage $binding $install ([version]'1.0.0.7') 0 $true 'E:\Other' 'PersonalUnsigned') -and !(Can-RollbackPersonalPackage $binding $install ([version]'1.0.0.7') 0 $true '' 'Trusted'))
Check 'Matching explicit ownership permits removal of this newly deployed package' (Can-RollbackPersonalPackage $binding $install ([version]'1.0.0.7') 0 $true $install 'PersonalUnsigned')
$script:externalPath='E:\Other'
$otherBinding=Get-PersonalPackageBinding @($package) $install
Check 'Concurrent change of external location prevents rollback removal' (!(Can-RollbackPersonalPackage $otherBinding $install ([version]'1.0.0.7') 0 $true '' ''))
$result=[ordered]@{recordedAt=(Get-Date).ToString('o');passed=$true;scope='Production ownership guards with synthetic data and one read-only native path query; no UAC, registry writes, package updates or GUI acceptance';scriptSha256=(Get-FileHash -LiteralPath $script).Hash;actualBinding=$actualBinding;results=@($rows)}
if($Report){$result|ConvertTo-Json -Depth 6|Set-Content -LiteralPath $Report -Encoding utf8}
$result|ConvertTo-Json -Depth 6
