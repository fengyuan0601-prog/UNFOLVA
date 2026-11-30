# SPDX-License-Identifier: MIT
# Pure package contract: no installation, registry writes or GUI acceptance.
param([string]$PackagePath,[string]$Report)
$ErrorActionPreference='Stop'
$project=Split-Path -Parent $PSScriptRoot
$source=Join-Path $project 'installer\identity-personal\AppxManifest.xml'
[xml]$manifest=[IO.File]::ReadAllText($source)
if($PackagePath){
 Add-Type -AssemblyName System.IO.Compression.FileSystem
 $zip=[IO.Compression.ZipFile]::OpenRead([IO.Path]::GetFullPath($PackagePath))
 try{
  $reader=[IO.StreamReader]::new($zip.GetEntry('AppxManifest.xml').Open())
  try{$packagedText=$reader.ReadToEnd()}finally{$reader.Dispose()}
 }finally{$zip.Dispose()}
 [xml]$packaged=$packagedText
 if($manifest.OuterXml -cne $packaged.OuterXml){throw 'Packaged manifest differs from the production source.'}
 $manifest=$packaged
}
$rows=[Collections.Generic.List[object]]::new()
function Check([string]$label,[bool]$passed){$rows.Add([pscustomobject]@{name=$label;passed=$passed});if(!$passed){throw $label}}
$ns=[Xml.XmlNamespaceManager]::new($manifest.NameTable)
$ns.AddNamespace('v','http://schemas.microsoft.com/appx/manifest/virtualization/windows10')
$ns.AddNamespace('p','http://schemas.microsoft.com/appx/manifest/foundation/windows10')
$keys=@($manifest.SelectNodes('/p:Package/p:Properties/v:RegistryWriteVirtualization/v:ExcludedKeys/v:ExcludedKey',$ns) | ForEach-Object InnerText)
$expected=@(
 'HKEY_CURRENT_USER\Software\IDEORIN\Unfolva',
 'HKEY_CURRENT_USER\Software\Classes\CLSID\{9CA1CB78-282D-4E44-A06B-4CD96342D6EA}',
 'HKEY_CURRENT_USER\Software\Classes\*\shell\Unfolva',
 'HKEY_CURRENT_USER\Software\Classes\Directory\shell\Unfolva',
 'HKEY_CURRENT_USER\Software\Classes\Applications\Ideorin.Archiver.exe',
 'HKEY_CURRENT_USER\Software\Classes\Unfolva.Archive',
 'HKEY_CURRENT_USER\Software\RegisteredApplications',
 'HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Uninstall\Unfolva'
)+@('.zip','.7z','.rar','.tar','.gz','.tgz','.bz2','.tbz','.tbz2','.xz','.txz','.zst','.zstd','.tzst','.001','.r00'|ForEach-Object{'HKEY_CURRENT_USER\Software\Classes\'+$_+'\OpenWithProgids'})
Check 'Personal version 8 keeps the expected identity and dedicated menu host' ($manifest.Package.Identity.Name -ceq 'IDEORIN.Unfolva.ShellPersonal' -and $manifest.Package.Identity.Version -eq '1.0.0.8' -and $manifest.Package.Applications.Application.Executable -ceq 'Unfolva.MenuHost.exe')
Check 'New menu package targets Windows 11 granular virtualization' ([version]$manifest.Package.Dependencies.TargetDeviceFamily.MinVersion -ge [version]'10.0.22000.0')
Check 'Exactly the 24 system integration keys are visible outside this package' ($keys.Count -eq 24 -and @(Compare-Object ($expected|Sort-Object) ($keys|Sort-Object)).Count -eq 0)
Check 'Shared key exclusions do not disable all HKCU writes or include UserChoice' (@($manifest.SelectNodes('//*[local-name()="RegistryWriteVirtualization" and normalize-space(text())="disabled"]')).Count -eq 0 -and @($keys|Where-Object{$_ -match 'UserChoice|Explorer\\FileExts' -or $_ -in @('HKEY_CURRENT_USER','HKEY_CURRENT_USER\Software','HKEY_CURRENT_USER\Software\Classes')}).Count -eq 0)
Check 'Required restricted capability and ignorable namespace are declared' ('unvirtualizedResources' -in @($manifest.Package.Capabilities.Capability.Name) -and 'virtualization' -in $manifest.Package.IgnorableNamespaces.Split(' '))
Check 'No packaged file activation or AppData virtualization exclusions were introduced' (@($manifest.SelectNodes('//*[@Category="windows.fileTypeAssociation"]')).Count -eq 0 -and @($manifest.SelectNodes('//*[local-name()="FileSystemWriteVirtualization"]')).Count -eq 0)
$result=[ordered]@{recordedAt=(Get-Date).ToString('o');passed=$true;scope='Source/package manifest contract only; no registration, installed package or GUI acceptance';sourceSha256=(Get-FileHash -LiteralPath $source).Hash;packageSha256=$(if($PackagePath){(Get-FileHash -LiteralPath $PackagePath).Hash});excludedKeys=$keys;results=@($rows)}
if($Report){$result|ConvertTo-Json -Depth 6|Set-Content -LiteralPath $Report -Encoding utf8}
$result|ConvertTo-Json -Depth 6
