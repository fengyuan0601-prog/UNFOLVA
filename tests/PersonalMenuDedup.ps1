# SPDX-License-Identifier: MIT
# Executes production sync functions with fake registry objects and package data.
# Does not change any real registry entry, package, menu, or default application.
param([string]$Report)
$ErrorActionPreference='Stop'
$root=Split-Path -Parent $PSScriptRoot
function ImportFunctions([string]$file,[string[]]$names){
 $tokens=$null;$errors=$null;$ast=[Management.Automation.Language.Parser]::ParseFile($file,[ref]$tokens,[ref]$errors)
 if($errors.Count){throw ($errors|Out-String)}
 foreach($name in $names){$node=$ast.Find({param($n)$n -is [Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq $name},$true);if(!$node){throw $name};. ([scriptblock]::Create(($node.Extent.Text -replace '^function\s+', 'function global:')))}
}
ImportFunctions (Join-Path $root 'scripts\register-personal-identity.ps1') @('SamePath','Get-PersonalPackageBinding','Test-PersonalMenuHealthy','Sync-PersonalClassicMenu','Prepare-PersonalMenuRemoval','Restore-PersonalRemovalOwner','Repair-PersonalIdentityLedger')
ImportFunctions (Join-Path $root 'installer\InstallerSupport.ps1') @('EqualPath','Owned','Value','SyncPersonalClassicMenus')
$install='E:\Synthetic\UNFOLVA';$base='Software\IDEORIN\Unfolva'
$menus=@('Software\Classes\*\shell\Unfolva','Software\Classes\Directory\shell\Unfolva')
$name='IDEORIN.Unfolva.ShellPersonal';$publisher='CN=IDEORIN, OID.2.25.311729368913984317654407730594956997722=1'
$rows=[Collections.Generic.List[object]]::new()
function Key([hashtable]$values){
 $key=[pscustomobject]@{values=$values;writes=[Collections.Generic.List[string]]::new()}
 $key|Add-Member ScriptMethod GetValue {param($name) $this.values[$name]}
 $key|Add-Member ScriptMethod SetValue {param($name,$value)$this.values[$name]=$value;$this.writes.Add('set:'+$name)}
 $key|Add-Member ScriptMethod DeleteValue {param($name,$throw)$this.values.Remove($name);$this.writes.Add('delete:'+$name)}
 $key|Add-Member ScriptMethod Dispose {}
 return $key
}
function ResetCase {
 $script:keys=@{}
 $script:keys[$base]=Key @{IdentityOwner=$install;IdentityKind='PersonalUnsigned';InstallDir=$install;UnfolvaOwner=$install}
 foreach($path in $menus){$script:keys[$path]=Key @{UnfolvaOwner=$install;Icon="$install\unfolva.ico";MUIVerb='启匣 UNFOLVA'}}
 $script:hive=[pscustomobject]@{}
 $script:hive|Add-Member ScriptMethod OpenSubKey {param($path,$write) $script:keys[$path]}
 $script:hive|Add-Member ScriptMethod Dispose {}
 $script:external=$install;$script:failApi=$false;$script:notifications=0;$script:changeOwnerOnQuery=$false
 $script:packages=@([pscustomobject]@{Name=$name;Publisher=$publisher;Version='1.0.0.7';PackageFullName='synthetic-package';Status='Ok';IsPartiallyStaged=$false})
}
function Notify-PersonalMenuChange {$script:notifications++}
function Get-AppxPackage {param($Name,$ErrorAction)if($script:changeOwnerOnQuery){$script:keys[$base].values.IdentityOwner='E:\Concurrent'};$script:packages}
function Get-PersonalPackageExternalPath {param($fullName)if($script:failApi){throw 'Synthetic API error'};$script:external}
function PersonalIdentitiesBoundHere {if($script:failApi){throw 'Synthetic API error'};if((SamePath $script:external $install)){$script:packages}}
function Check([string]$label,[bool]$passed){$rows.Add([pscustomobject]@{name=$label;passed=$passed});if(!$passed){throw $label}}
function Hidden {return @($menus|Where-Object{$script:keys[$_].values.ContainsKey('LegacyDisable')}).Count -eq 2}
function Visible {return @($menus|Where-Object{$script:keys[$_].values.ContainsKey('LegacyDisable')}).Count -eq 0}
ResetCase;Sync-PersonalClassicMenu $hive 26340
Check 'Verified owned package hides both redundant classic verbs' (Hidden)
Check 'Changing visibility notifies the shell once' ($script:notifications -eq 1)
Sync-PersonalClassicMenu $hive 26340
Check 'Unchanged visibility does not send redundant notifications' ($script:notifications -eq 1)
Check 'Hiding preserves icon, owner and original menu text' ($keys[$menus[0]].values.MUIVerb -eq '启匣 UNFOLVA' -and $keys[$menus[1]].values.UnfolvaOwner -eq $install)
Sync-PersonalClassicMenu $hive 19045
Check 'Windows 10 retains the classic fallback even with synthetic package data' (Visible)
ResetCase;Sync-PersonalClassicMenu $hive 26340;$script:packages=@();Sync-PersonalClassicMenu $hive 26340
Check 'Removing the modern package restores the chosen classic menus' (Visible)
ResetCase;$script:external=$install+'-other';Sync-PersonalClassicMenu $hive 26340
Check 'Another install binding never hides this install classic menus' (Visible)
ResetCase;$keys[$base].values.IdentityOwner='E:\Other';Sync-PersonalClassicMenu $hive 26340
Check 'Conflicting identity owner retains classic fallback' (Visible)
ResetCase;$keys[$base].values.IdentityKind='Trusted';Sync-PersonalClassicMenu $hive 26340
Check 'Unknown identity kind does not imply a working personal menu' (Visible)
ResetCase;$script:failApi=$true;Sync-PersonalClassicMenu $hive 26340
Check 'Unverifiable package path does not hide the fallback' (Visible)
ResetCase;$script:packages[0].Publisher='CN=Other';Sync-PersonalClassicMenu $hive 26340
Check 'Unexpected package publisher does not hide fallback' (Visible)
ResetCase;$script:packages+= $script:packages[0];Sync-PersonalClassicMenu $hive 26340
Check 'Ambiguous package enumeration does not hide fallback' (Visible)
ResetCase;Sync-PersonalClassicMenu $hive 26340;$script:packages[0].Status='Tampered';Sync-PersonalClassicMenu $hive 26340
Check 'Unhealthy package restores the classic fallback' (Visible)
ResetCase;$script:packages[0].IsPartiallyStaged=$true;Sync-PersonalClassicMenu $hive 26340
Check 'Partially staged package keeps the classic fallback' (Visible)
ResetCase;foreach($path in $menus){$keys[$path].values.UnfolvaOwner='E:\Other'};Sync-PersonalClassicMenu $hive 26340
Check 'Another owner menu keys remain byte-for-byte untouched' (@($menus|Where-Object{$keys[$_].writes.Count -ne 0}).Count -eq 0)
ResetCase;foreach($path in $menus){$keys[$path].values.Remove('UnfolvaOwner')};Sync-PersonalClassicMenu $hive 26340
Check 'Legacy same-directory icon ownership can migrate without taking another install' (Hidden)
ResetCase;$keys.Remove($menus[0]);$keys.Remove($menus[1]);Sync-PersonalClassicMenu $hive 26340
Check 'An unchecked classic-menu preference is not recreated' ($keys.Count -eq 1)
ResetCase;SyncPersonalClassicMenus
Check 'Installer final sync hides redundant classic verbs for the current verified binding' (Hidden)
$script:packages=@();SyncPersonalClassicMenus
Check 'Installer final sync restores fallback when no bound modern package remains' (Visible)
ResetCase;SyncPersonalClassicMenus;$script:failApi=$true;SyncPersonalClassicMenus
Check 'Installer package query failure restores fallback without aborting normal install' (Visible)
ResetCase;$script:packages[0].Status='Modified';SyncPersonalClassicMenus
Check 'Installer unhealthy package retains classic fallback' (Visible)
ResetCase;foreach($path in $menus){$keys[$path].values.UnfolvaOwner='E:\Other'};SyncPersonalClassicMenus
Check 'Installer sync leaves foreign menu owner untouched' (@($menus|Where-Object{$keys[$_].writes.Count -ne 0}).Count -eq 0)

# Reproduce a cutoff immediately before Windows unregistration: the registered
# package still exists, but no later statement is guaranteed to run.
ResetCase;Sync-PersonalClassicMenu $hive 26340;Prepare-PersonalMenuRemoval $hive
Check 'Fallback is already visible before Windows package removal starts' (Visible)
Check 'Old identity ledger is cleared before a package-bound process can end' (!$keys[$base].values.ContainsKey('IdentityOwner') -and !$keys[$base].values.ContainsKey('IdentityKind'))
Check 'Removal preparation does not unregister or alter the synthetic package' ($script:packages.Count -eq 1 -and $script:packages[0].PackageFullName -eq 'synthetic-package')
Restore-PersonalRemovalOwner $script:packages $hive;Sync-PersonalClassicMenu $hive 26340
Check 'Failed removal restores an empty ledger only for the still-bound install' ($keys[$base].values.IdentityOwner -eq $install -and $keys[$base].values.IdentityKind -eq 'PersonalUnsigned')
Check 'Failed removal can restore normal deduplication after ownership recovery' (Hidden)
ResetCase;Sync-PersonalClassicMenu $hive 26340;Prepare-PersonalMenuRemoval $hive;$script:packages=@();Restore-PersonalRemovalOwner $script:packages $hive;Sync-PersonalClassicMenu $hive 26340
Check 'Successful or interrupted successful removal leaves the fallback usable' (Visible)
Check 'Removed package does not resurrect its old identity owner' (!$keys[$base].values.ContainsKey('IdentityOwner') -and !$keys[$base].values.ContainsKey('IdentityKind'))
ResetCase;Prepare-PersonalMenuRemoval $hive;$keys[$base].values.IdentityOwner='E:\Other';$keys[$base].values.IdentityKind='Trusted';Restore-PersonalRemovalOwner $script:packages $hive
Check 'Rollback never replaces a concurrent foreign identity owner' ($keys[$base].values.IdentityOwner -eq 'E:\Other' -and $keys[$base].values.IdentityKind -eq 'Trusted')
ResetCase;Prepare-PersonalMenuRemoval $hive;$script:external='E:\Other';Restore-PersonalRemovalOwner $script:packages $hive
Check 'Rollback never claims a package now bound to another directory' (!$keys[$base].values.ContainsKey('IdentityOwner'))
ResetCase;$keys[$base].values.IdentityOwner='E:\Other';$rejected=$false;try{Prepare-PersonalMenuRemoval $hive}catch{$rejected=$true}
Check 'Removal preparation rejects changed ownership before changing menu state' ($rejected -and $keys[$base].values.IdentityOwner -eq 'E:\Other' -and @($menus|Where-Object{$keys[$_].writes.Count -gt 0}).Count -eq 0)
ResetCase;foreach($path in $menus){$keys[$path].values.UnfolvaOwner='E:\Other';$keys[$path].values.LegacyDisable=''};Prepare-PersonalMenuRemoval $hive
Check 'Forced fallback restoration leaves foreign menu values untouched' (@($menus|Where-Object{$keys[$_].writes.Count -gt 0}).Count -eq 0)
ResetCase;$keys.Remove($menus[0]);$keys.Remove($menus[1]);Prepare-PersonalMenuRemoval $hive
Check 'Removal preparation preserves an unchecked classic-menu preference' ($keys.Count -eq 1)
ResetCase;Prepare-PersonalMenuRemoval $hive;$script:failApi=$true;Restore-PersonalRemovalOwner $script:packages $hive;Sync-PersonalClassicMenu $hive 26340
Check 'Unverifiable rollback keeps fallback visible and does not invent ownership' (Visible)
ResetCase;$script:changeOwnerOnQuery=$true;$rejected=$false;try{Prepare-PersonalMenuRemoval $hive}catch{$rejected=$true}
Check 'Ownership is rechecked after the package query before clearing its ledger' ($rejected -and $keys[$base].values.IdentityOwner -eq 'E:\Concurrent' -and $keys[$base].values.IdentityKind -eq 'PersonalUnsigned')

function EmptyLedger {ResetCase;$keys[$base].values.Remove('IdentityOwner');$keys[$base].values.Remove('IdentityKind')}
EmptyLedger;$recovered=Repair-PersonalIdentityLedger ([version]'1.0.0.7') $hive
Check 'Exact healthy installed package recovers an empty owned ledger without deployment' ($recovered -and $keys[$base].values.IdentityOwner -eq $install -and $keys[$base].values.IdentityKind -eq 'PersonalUnsigned' -and $script:packages.Count -eq 1)
Check 'Ledger recovery writes only its two identity values' ($keys[$base].writes.Count -eq 2 -and $keys[$base].writes[0] -eq 'set:IdentityOwner' -and $keys[$base].writes[1] -eq 'set:IdentityKind' -and @($menus|Where-Object{$keys[$_].writes.Count}).Count -eq 0)
EmptyLedger;$script:external='E:\Other';$ok=Repair-PersonalIdentityLedger ([version]'1.0.0.7') $hive
Check 'Ledger recovery rejects another package location' (!$ok -and $keys[$base].writes.Count -eq 0)
EmptyLedger;$ok=Repair-PersonalIdentityLedger ([version]'1.0.0.8') $hive
Check 'Ledger recovery does not replace an older package deployment' (!$ok -and $keys[$base].writes.Count -eq 0)
EmptyLedger;$ok=Repair-PersonalIdentityLedger ([version]'1.0.0.6') $hive
Check 'Ledger recovery does not downgrade a newer package' (!$ok -and $keys[$base].writes.Count -eq 0)
EmptyLedger;$keys[$base].values.IdentityOwner='E:\Other';$ok=Repair-PersonalIdentityLedger ([version]'1.0.0.7') $hive
Check 'Ledger recovery never replaces an existing identity owner' (!$ok -and $keys[$base].values.IdentityOwner -eq 'E:\Other' -and $keys[$base].writes.Count -eq 0)
EmptyLedger;$keys[$base].values.IdentityKind='Trusted';$ok=Repair-PersonalIdentityLedger ([version]'1.0.0.7') $hive
Check 'Ledger recovery never replaces another identity kind' (!$ok -and $keys[$base].values.IdentityKind -eq 'Trusted' -and $keys[$base].writes.Count -eq 0)
EmptyLedger;$keys[$base].values.UnfolvaOwner='E:\Other';$ok=Repair-PersonalIdentityLedger ([version]'1.0.0.7') $hive
Check 'Ledger recovery requires this install to own the installation record' (!$ok -and $keys[$base].writes.Count -eq 0)
EmptyLedger;$keys[$base].values.InstallDir='E:\Other';$ok=Repair-PersonalIdentityLedger ([version]'1.0.0.7') $hive
Check 'Ledger recovery rejects a different registered installation directory' (!$ok -and $keys[$base].writes.Count -eq 0)
EmptyLedger;$script:packages=@();$ok=Repair-PersonalIdentityLedger ([version]'1.0.0.7') $hive
Check 'Ledger recovery never invents a missing package' (!$ok -and $keys[$base].writes.Count -eq 0)
EmptyLedger;$script:packages[0].Status='Tampered';$ok=Repair-PersonalIdentityLedger ([version]'1.0.0.7') $hive
Check 'Ledger recovery rejects an unhealthy package' (!$ok -and $keys[$base].writes.Count -eq 0)
EmptyLedger;$script:packages[0].IsPartiallyStaged=$true;$ok=Repair-PersonalIdentityLedger ([version]'1.0.0.7') $hive
Check 'Ledger recovery rejects a partially staged package' (!$ok -and $keys[$base].writes.Count -eq 0)
EmptyLedger;$script:changeOwnerOnQuery=$true;$ok=Repair-PersonalIdentityLedger ([version]'1.0.0.7') $hive
Check 'Ledger recovery rechecks ownership after Windows package query' (!$ok -and $keys[$base].values.IdentityOwner -eq 'E:\Concurrent' -and $keys[$base].writes.Count -eq 0)
$result=[ordered]@{recordedAt=(Get-Date).ToString('o');passed=$true;scope='Production selective menu registration functions with synthetic package and registry data; no GUI acceptance or real registration changes';results=@($rows)}
if($Report){[IO.File]::WriteAllText($Report,($result|ConvertTo-Json -Depth 5),[Text.UTF8Encoding]::new($true))}
$result|ConvertTo-Json -Depth 5
