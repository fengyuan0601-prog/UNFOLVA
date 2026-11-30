# SPDX-License-Identifier: MIT
# Merge isolated App and Worker publishes without replacing WPF with console facades.
param(
    [Parameter(Mandatory=$true)][string]$AppDirectory,
    [Parameter(Mandatory=$true)][string]$WorkerDirectory,
    [Parameter(Mandatory=$true)][string]$OutputDirectory,
    [string]$ReportFile
)
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
function FullDirectory([string]$Path) {
    $full=[IO.Path]::GetFullPath($Path).TrimEnd('\')
    if(![IO.Path]::GetPathRoot($full).Equals('E:\',[StringComparison]::OrdinalIgnoreCase) -or $full.Length -le 3){throw 'Publish paths must be directories on E:.'}
    for($probe=$full;$probe; $probe=[IO.Path]::GetDirectoryName($probe)){
        if((Test-Path -LiteralPath $probe) -and ((Get-Item -LiteralPath $probe -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)){throw "Reparse point in publish path: $probe"}
    }
    return $full
}
function Inventory([string]$Directory) {
    if(!(Test-Path -LiteralPath $Directory -PathType Container)){throw "Publish directory missing: $Directory"}
    $result=@{}
    foreach($file in Get-ChildItem -LiteralPath $Directory -Recurse -Force){
        if($file.Attributes -band [IO.FileAttributes]::ReparsePoint){throw "Publish contains a reparse point: $($file.FullName)"}
        if($file.PSIsContainer){continue}
        $relative=[IO.Path]::GetRelativePath($Directory,$file.FullName)
        if($result.ContainsKey($relative)){throw "Case-insensitive publish path collision: $relative"}
        $result[$relative]=[pscustomobject]@{path=$relative;source=$file.FullName;bytes=$file.Length;sha256=(Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash}
    }
    return $result
}
function ReadDependencies([string]$Directory,[string]$Name) {
    $deps=Get-Content -LiteralPath (Join-Path $Directory "$Name.deps.json") -Raw|ConvertFrom-Json -AsHashtable
    $target=$deps.targets[$deps.runtimeTarget.name]
    if(!$target){throw "Active dependency target missing: $Name"}
    $paths=[Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach($library in $target.Values){
        foreach($kind in @('runtime','native','resources')){
            if(!$library.ContainsKey($kind)){continue}
            foreach($item in $library[$kind].GetEnumerator()){
                if([IO.Path]::GetFileName($item.Key) -eq '_._'){continue}
                $relative=[IO.Path]::GetFileName($item.Key)
                if($kind -eq 'resources'){
                    if(!$item.Value.locale -or $item.Value.locale -notmatch '^[A-Za-z0-9-]+$'){throw "Resource locale missing or invalid: $($item.Key)"}
                    $relative=Join-Path $item.Value.locale $relative
                }
                [void]$paths.Add($relative)
            }
        }
        # These projects publish for win-x64. Do not silently accept an unreviewed
        # RID-specific asset layout if future dependencies change this assumption.
        if($library.ContainsKey('runtimeTargets') -and $library.runtimeTargets.Count){throw "RID-specific runtimeTargets require an explicit publish-layout review: $Name"}
    }
    $config=Get-Content -LiteralPath (Join-Path $Directory "$Name.runtimeconfig.json") -Raw|ConvertFrom-Json -AsHashtable
    return [pscustomobject]@{name=$Name;target=$target;paths=$paths;config=$config}
}
function CheckDependencies($Dependencies,$Files,[string]$Scope) {
    foreach($path in $Dependencies.paths){if(!$Files.ContainsKey($path)){throw "$Scope dependency missing: $path"}}
    foreach($suffix in @('.exe','.dll','.deps.json','.runtimeconfig.json')){
        if(!$Files.ContainsKey($Dependencies.name+$suffix)){throw "$Scope entry component missing: $($Dependencies.name+$suffix)"}
    }
}
function Frameworks($Dependencies) {
    $options=$Dependencies.config.runtimeOptions
    $result=@{}
    foreach($key in @('includedFrameworks','frameworks','framework')){
        if($options.ContainsKey($key)){foreach($framework in @($options[$key])){$result[$framework.name]=$framework.version}}
    }
    return $result
}
function AssertReportNames([string]$Relative) {
    foreach($component in $Relative.Replace('/','\').Split('\')){
        if([string]::IsNullOrEmpty($component) -or $component.IndexOfAny([IO.Path]::GetInvalidFileNameChars()) -ge 0 -or $component.EndsWith('.') -or $component.EndsWith(' ') -or $component -match '^(?i:CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|COM[1-9¹²³]|LPT[1-9¹²³])(?:\.|$)'){throw 'Merge report path contains an invalid or reserved Windows filename.'}
    }
}
function WindowsBasePreference($AppDeps,$WorkerDeps,$AppFile,$WorkerFile) {
    $desktop=@($AppDeps.target.GetEnumerator()|Where-Object{$_.Key -like 'runtimepack.Microsoft.WindowsDesktop.App.Runtime.win-x64/*' -and $_.Value.ContainsKey('runtime') -and $_.Value.runtime.ContainsKey('WindowsBase.dll')})
    $console=@($WorkerDeps.target.GetEnumerator()|Where-Object{$_.Key -like 'runtimepack.Microsoft.NETCore.App.Runtime.win-x64/*' -and $_.Value.ContainsKey('runtime') -and $_.Value.runtime.ContainsKey('WindowsBase.dll')})
    if($desktop.Count -ne 1 -or $console.Count -ne 1){return $false}
    $version=$desktop[0].Key.Split('/')[-1]
    if($version -cne $console[0].Key.Split('/')[-1]){return $false}
    $appFrameworks=@($AppDeps.config.runtimeOptions.includedFrameworks)
    $workerFrameworks=@($WorkerDeps.config.runtimeOptions.includedFrameworks)
    if(!($appFrameworks|Where-Object{$_.name -eq 'Microsoft.WindowsDesktop.App' -and $_.version -eq $version}) -or !($workerFrameworks|Where-Object{$_.name -eq 'Microsoft.NETCore.App' -and $_.version -eq $version})){return $false}
    $appIdentity=[Reflection.AssemblyName]::GetAssemblyName($AppFile.source)
    $workerIdentity=[Reflection.AssemblyName]::GetAssemblyName($WorkerFile.source)
    # The Desktop implementation is version 10 while the NETCore facade keeps
    # assembly version 4. Validate each against its owning runtime-pack manifest.
    $appAsset=$desktop[0].Value.runtime['WindowsBase.dll'];$workerAsset=$console[0].Value.runtime['WindowsBase.dll']
    if($appIdentity.Name -ne 'WindowsBase' -or $workerIdentity.Name -ne 'WindowsBase' -or [Convert]::ToHexString($appIdentity.GetPublicKeyToken()) -ne '31BF3856AD364E35' -or [Convert]::ToHexString($workerIdentity.GetPublicKeyToken()) -ne '31BF3856AD364E35' -or $appIdentity.Version.ToString() -cne $appAsset.assemblyVersion -or $workerIdentity.Version.ToString() -cne $workerAsset.assemblyVersion){return $false}
    $appVersion=[Diagnostics.FileVersionInfo]::GetVersionInfo($AppFile.source).FileVersion
    $workerVersion=[Diagnostics.FileVersionInfo]::GetVersionInfo($WorkerFile.source).FileVersion
    return $appVersion -ceq $workerVersion -and $appVersion -ceq $appAsset.fileVersion -and $workerVersion -ceq $workerAsset.fileVersion
}
$app=FullDirectory $AppDirectory;$worker=FullDirectory $WorkerDirectory;$output=FullDirectory $OutputDirectory
$directories=@($app,$worker,$output)
for($i=0;$i -lt $directories.Count;$i++){for($j=$i+1;$j -lt $directories.Count;$j++){
    if($directories[$i].Equals($directories[$j],[StringComparison]::OrdinalIgnoreCase) -or $directories[$i].StartsWith($directories[$j]+'\',[StringComparison]::OrdinalIgnoreCase) -or $directories[$j].StartsWith($directories[$i]+'\',[StringComparison]::OrdinalIgnoreCase)){throw 'Publish inputs and output must be separate, non-nested directories.'}
}}
if((Test-Path -LiteralPath $output) -and @(Get-ChildItem -LiteralPath $output -Force).Count){throw 'Merged output must be empty.'}
$appFiles=Inventory $app;$workerFiles=Inventory $worker
$appDeps=ReadDependencies $app 'Ideorin.Archiver';$workerDeps=ReadDependencies $worker 'Ideorin.Archiver.Worker'
CheckDependencies $appDeps $appFiles 'App stage';CheckDependencies $workerDeps $workerFiles 'Worker stage'
$appFrameworks=Frameworks $appDeps;$workerFrameworks=Frameworks $workerDeps
if(!$appFrameworks.ContainsKey('Microsoft.WindowsDesktop.App') -or !$appFrameworks.ContainsKey('Microsoft.NETCore.App') -or !$workerFrameworks.ContainsKey('Microsoft.NETCore.App') -or $appFrameworks['Microsoft.NETCore.App'] -cne $workerFrameworks['Microsoft.NETCore.App'] -or $appDeps.config.runtimeOptions.ContainsKey('includedFrameworks') -ne $workerDeps.config.runtimeOptions.ContainsKey('includedFrameworks')){throw 'App and Worker deployment/runtime frameworks do not match.'}
$chosen=@{};foreach($entry in $appFiles.GetEnumerator()){$chosen[$entry.Key]=$entry.Value}
$same=0;$added=[Collections.Generic.List[string]]::new();$preferred=[Collections.Generic.List[object]]::new()
foreach($entry in $workerFiles.GetEnumerator()){
    if(!$chosen.ContainsKey($entry.Key)){$chosen[$entry.Key]=$entry.Value;$added.Add($entry.Key);continue}
    if($chosen[$entry.Key].sha256 -eq $entry.Value.sha256){$same++;continue}
    if($entry.Key -ieq 'WindowsBase.dll' -and (WindowsBasePreference $appDeps $workerDeps $chosen[$entry.Key] $entry.Value)){
        $preferred.Add([pscustomobject]@{path=$entry.Key;reason='Matched self-contained Desktop/NETCore runtime version; retain App WPF implementation over Worker facade';appSha256=$chosen[$entry.Key].sha256;workerSha256=$entry.Value.sha256});continue
    }
    throw "Different publish files share a path; inspect before merging: $($entry.Key)"
}
CheckDependencies $appDeps $chosen 'Merged App';CheckDependencies $workerDeps $chosen 'Merged Worker'
foreach($path in $chosen.Keys){
    for($parent=[IO.Path]::GetDirectoryName($path);$parent;$parent=[IO.Path]::GetDirectoryName($parent)){
        if($chosen.ContainsKey($parent)){throw "Merged file/directory path collision: $parent"}
    }
}
$reportPath=$null
if($ReportFile){
    # GetFullPath can normalize away trailing dots, so inspect the supplied name
    # before canonicalization as well as the final relative path.
    AssertReportNames ($ReportFile.Substring([IO.Path]::GetPathRoot($ReportFile).Length))
    $reportPath=[IO.Path]::GetFullPath($ReportFile)
    if(!$reportPath.StartsWith($output+'\',[StringComparison]::OrdinalIgnoreCase)){throw 'Merge report must be a new file under the merged output directory.'}
    [void](FullDirectory ([IO.Path]::GetDirectoryName($reportPath)))
    $reportRelative=[IO.Path]::GetRelativePath($output,$reportPath)
    AssertReportNames $reportRelative
    if(Test-Path -LiteralPath $reportPath){throw 'Merge report must not overwrite an existing path.'}
    foreach($path in $chosen.Keys){
        if($path.Equals($reportRelative,[StringComparison]::OrdinalIgnoreCase) -or $path.StartsWith($reportRelative+'\',[StringComparison]::OrdinalIgnoreCase) -or $reportRelative.StartsWith($path+'\',[StringComparison]::OrdinalIgnoreCase)){throw 'Merge report overlaps a planned publish file or directory.'}
    }
}
# No destination mutation occurs until the complete file plan and both dependency
# graphs have been checked. Preserve every Worker-only file, including resources.
New-Item -ItemType Directory -Path $output -Force|Out-Null
foreach($entry in $chosen.Values){
    $destination=Join-Path $output $entry.path
    New-Item -ItemType Directory -Path (Split-Path -Parent $destination) -Force|Out-Null
    Copy-Item -LiteralPath $entry.source -Destination $destination
    if((Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash -ne $entry.sha256){throw "Merged copy mismatch: $($entry.path)"}
}
$report=[ordered]@{recordedAt=(Get-Date).ToString('o');passed=$true;appDirectory=$app;workerDirectory=$worker;outputDirectory=$output;appFileCount=$appFiles.Count;workerFileCount=$workerFiles.Count;mergedFileCount=$chosen.Count;sharedIdenticalFiles=$same;workerOnlyFiles=@($added|Sort-Object);appPreferredConflicts=@($preferred);appDependencyFiles=$appDeps.paths.Count;workerDependencyFiles=$workerDeps.paths.Count;allDependencyFilesPresent=$true}
if($reportPath){
    New-Item -ItemType Directory -Path (Split-Path -Parent $reportPath) -Force|Out-Null
    $report|ConvertTo-Json -Depth 6|Set-Content -LiteralPath $reportPath -Encoding utf8
}
$report|ConvertTo-Json -Depth 6
