# SPDX-License-Identifier: MIT
# ZIP delivery packaging. No code-page override is permitted in verification.
param(
    [string]$PayloadDirectory,
    [string]$OutputDirectory,
    [ValidateSet('Both','Portable','Source')][string]$Package = 'Both',
    [switch]$All,
    [string]$Version = '1.0.0'
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
Add-Type -AssemblyName System.IO.Compression

function Full-Directory([string]$Path) {
    $full = [IO.Path]::GetFullPath($Path).TrimEnd('\')
    if (-not [IO.Path]::GetPathRoot($full).Equals('E:\',[StringComparison]::OrdinalIgnoreCase)) { throw "All packaging paths must be on E: $full" }
    if ($full.Length -le 3) { throw 'A drive root cannot be used as a packaging directory.' }
    return $full
}
function Is-Within([string]$Path,[string]$Root) {
    return $Path.Equals($Root,[StringComparison]::OrdinalIgnoreCase) -or $Path.StartsWith($Root + '\',[StringComparison]::OrdinalIgnoreCase)
}
function Assert-NoReparse([string]$Path) {
    $current = [IO.Path]::GetFullPath($Path)
    while ($current) {
        if ([IO.File]::Exists($current) -or [IO.Directory]::Exists($current)) {
            if (([IO.File]::GetAttributes($current) -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw "Reparse points are not accepted: $current" }
        }
        $parent = [IO.Path]::GetDirectoryName($current)
        if (-not $parent -or $parent -eq $current) { break }
        $current = $parent
    }
}
function Assert-RelativeName([string]$Name,[bool]$Directory) {
    if ([string]::IsNullOrEmpty($Name) -or $Name.Contains('\') -or $Name.StartsWith('/') -or $Name.Contains(':') -or $Name.Contains([char]0)) { throw "Unsafe ZIP relative path: $Name" }
    $value = $Name
    if ($Directory) {
        if (-not $value.EndsWith('/')) { throw "Directory name lacks trailing slash: $Name" }
        $value = $value.Substring(0,$value.Length - 1)
    } elseif ($value.EndsWith('/')) { throw "File name ends with a slash: $Name" }
    foreach ($part in $value.Split('/')) {
        if ([string]::IsNullOrEmpty($part) -or $part -eq '.' -or $part -eq '..' -or $part.EndsWith('.') -or $part.EndsWith(' ') -or $part.IndexOfAny([IO.Path]::GetInvalidFileNameChars()) -ge 0) { throw "Unsafe ZIP path component: $Name" }
        $base = $part.Split('.')[0]
        if ($base -match '^(CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|COM[0-9¹²³]|LPT[0-9¹²³])$') { throw "Reserved Windows name in ZIP: $Name" }
    }
}
function Get-Inventory([string]$Root,[string]$Prefix,[bool]$ExcludeBuildDirectories) {
    Assert-NoReparse $Root
    if (-not [IO.Directory]::Exists($Root)) { throw "Input directory does not exist: $Root" }
    $files = [Collections.Generic.Dictionary[string,object]]::new([StringComparer]::Ordinal)
    $dirs = [Collections.Generic.List[string]]::new()
    $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    $pending = [Collections.Generic.Stack[string]]::new()
    $pending.Push($Root)
    if ($Prefix) { [void]$dirs.Add($Prefix + '/'); [void]$seen.Add($Prefix) }
    while ($pending.Count -gt 0) {
        $directory = $pending.Pop()
        foreach ($item in Get-ChildItem -LiteralPath $directory -Force) {
            if ($ExcludeBuildDirectories -and $item.Name -in @('bin','obj','artifacts','.git')) { continue }
            if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw "Reparse point in package inputs: $($item.FullName)" }
            $relative = $item.FullName.Substring($Root.Length + 1).Replace('\','/')
            if ($Prefix) { $relative = $Prefix + '/' + $relative }
            if (-not $seen.Add($relative)) { throw "Duplicate or case-colliding input path: $relative" }
            if ($item.PSIsContainer) {
                Assert-RelativeName ($relative + '/') $true
                [void]$dirs.Add($relative + '/')
                $pending.Push($item.FullName)
            } else {
                Assert-RelativeName $relative $false
                $files.Add($relative,[pscustomobject]@{ Name=$relative; Path=$item.FullName; Length=[long]0; Sha256=''; LastWriteUtc=$item.LastWriteTimeUtc })
            }
        }
    }
    [string[]]$fileNames = @($files.Keys)
    [string[]]$directoryNames = @($dirs)
    [Array]::Sort($fileNames,[StringComparer]::Ordinal)
    [Array]::Sort($directoryNames,[StringComparer]::Ordinal)
    return [pscustomobject]@{ Root=$Root; Prefix=$Prefix; ExcludeBuildDirectories=$ExcludeBuildDirectories; Files=@($fileNames | ForEach-Object { $files[$_] }); Directories=$directoryNames }
}
function Stream-Sha256([IO.Stream]$Stream) {
    $hash = [Security.Cryptography.SHA256]::Create()
    try { return [BitConverter]::ToString($hash.ComputeHash($Stream)).Replace('-','') }
    finally { $hash.Dispose() }
}
function Copy-Snapshot($Inventory,[string]$SnapshotRoot) {
    [void][IO.Directory]::CreateDirectory($SnapshotRoot)
    foreach ($directory in $Inventory.Directories) { [void][IO.Directory]::CreateDirectory((Join-Path $SnapshotRoot $directory.Replace('/','\'))) }
    foreach ($file in $Inventory.Files) {
        Assert-NoReparse $file.Path
        $input = [IO.FileStream]::new($file.Path,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
        try {
            $file.Length = $input.Length
            $destination = Join-Path $SnapshotRoot $file.Name.Replace('/','\')
            $output = [IO.FileStream]::new($destination,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
            try { $input.CopyTo($output,131072); $output.Flush($true) }
            finally { $output.Dispose() }
            $input.Position = 0
            $file.Sha256 = Stream-Sha256 $input
            [IO.File]::SetLastWriteTimeUtc($destination,$file.LastWriteUtc)
        } finally { $input.Dispose() }
    }
}
function Assert-InventoryNamesUnchanged($Inventory) {
    $current = Get-Inventory $Inventory.Root $Inventory.Prefix $Inventory.ExcludeBuildDirectories
    if ($current.Files.Count -ne $Inventory.Files.Count -or $current.Directories.Count -ne $Inventory.Directories.Count) { throw 'Input files or directories changed while packaging.' }
    for ($i=0; $i -lt $current.Files.Count; $i++) { if ($current.Files[$i].Name -cne $Inventory.Files[$i].Name) { throw 'Input file names changed while packaging.' } }
    for ($i=0; $i -lt $current.Directories.Count; $i++) { if ($current.Directories[$i] -cne $Inventory.Directories[$i]) { throw 'Input directory names changed while packaging.' } }
}
function Verify-Zip([string]$ArchivePath,$Inventory) {
    Assert-InventoryNamesUnchanged $Inventory
    $expectedFiles = [Collections.Generic.Dictionary[string,object]]::new([StringComparer]::Ordinal)
    foreach ($file in $Inventory.Files) { $expectedFiles.Add($file.Name,$file) }
    $expectedDirs = [Collections.Generic.HashSet[string]]::new($Inventory.Directories,[StringComparer]::Ordinal)
    $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    $verifiedFiles = [Collections.Generic.List[object]]::new()
    $verifiedDirs = [Collections.Generic.List[string]]::new()
    $stream = [IO.FileStream]::new($ArchivePath,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
    try {
        # Deliberately use the three-argument constructor: .NET default decoding only.
        # Do not pass CP936, an Encoding argument, or a custom fallback decoder.
        $zip = [IO.Compression.ZipArchive]::new($stream,[IO.Compression.ZipArchiveMode]::Read,$true)
        try {
            foreach ($entry in $zip.Entries) {
                $isDirectory = $entry.FullName.EndsWith('/')
                Assert-RelativeName $entry.FullName $isDirectory
                $identity = $entry.FullName.TrimEnd('/')
                if (-not $seen.Add($identity)) { throw "Duplicate ZIP entry: $($entry.FullName)" }
                if ($isDirectory) {
                    if ($entry.Length -ne 0 -or -not $expectedDirs.Contains($entry.FullName)) { throw "Unexpected ZIP directory: $($entry.FullName)" }
                    [void]$verifiedDirs.Add($entry.FullName)
                    continue
                }
                if (-not $expectedFiles.ContainsKey($entry.FullName)) { throw "Unexpected or incorrectly decoded ZIP name: $($entry.FullName)" }
                $file = $expectedFiles[$entry.FullName]
                if ($entry.Length -ne $file.Length) { throw "ZIP entry length differs from input: $($entry.FullName)" }
                $entryStream = $entry.Open()
                try { $zipHash = Stream-Sha256 $entryStream }
                finally { $entryStream.Dispose() }
                Assert-NoReparse $file.Path
                $actual = [IO.FileStream]::new($file.Path,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
                try {
                    if ($actual.Length -ne $file.Length) { throw "Input length changed while packaging: $($file.Path)" }
                    $actualHash = Stream-Sha256 $actual
                } finally { $actual.Dispose() }
                if ($zipHash -cne $file.Sha256 -or $actualHash -cne $file.Sha256) { throw "SHA256 mismatch or changed input: $($entry.FullName)" }
                [void]$verifiedFiles.Add([pscustomobject]@{ path=$entry.FullName; bytes=$file.Length; sha256=$zipHash })
            }
        } finally { $zip.Dispose() }
    } finally { $stream.Dispose() }
    if ($verifiedFiles.Count -ne $expectedFiles.Count -or $verifiedDirs.Count -ne $expectedDirs.Count) { throw 'ZIP is missing expected files or directories.' }
    Assert-InventoryNamesUnchanged $Inventory
    return [pscustomobject]@{ fileCount=$verifiedFiles.Count; directoryCount=$verifiedDirs.Count; files=@($verifiedFiles); directories=@($verifiedDirs) }
}
function Publish-VerifiedFile([string]$Source,[string]$Target) {
    Assert-NoReparse $Target
    if ([IO.Directory]::Exists($Target)) { throw "Output file path is a directory: $Target" }
    if ([IO.File]::Exists($Target)) {
        # An actual task-owned backup avoids PowerShell binding a null string as "".
        $backup = Join-Path ([IO.Path]::GetDirectoryName($Source)) ('previous-' + [Guid]::NewGuid().ToString('N') + '.bak')
        [IO.File]::Replace($Source,$Target,$backup)
    }
    else { [IO.File]::Move($Source,$Target) }
}
function Remove-OwnedTemporaryTree([string]$Root) {
    $full = Full-Directory $Root
    if (-not [IO.Path]::GetDirectoryName($full).Equals('E:\Codex\Temp',[StringComparison]::OrdinalIgnoreCase) -or [IO.Path]::GetFileName($full) -notmatch '^Unfolva-Pack-[0-9a-f]{32}$') { throw "Refusing cleanup of unverified temporary root: $full" }
    Assert-NoReparse $full
    if (-not [IO.Directory]::Exists($full)) { return }
    $pending = [Collections.Generic.Stack[string]]::new()
    $directories = [Collections.Generic.List[string]]::new()
    $files = [Collections.Generic.List[string]]::new()
    $pending.Push($full)
    while ($pending.Count -gt 0) {
        $directory = $pending.Pop(); [void]$directories.Add($directory)
        foreach ($item in Get-ChildItem -LiteralPath $directory -Force) {
            if (-not (Is-Within $item.FullName $full) -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw 'Temporary tree changed; leaving it for inspection.' }
            if ($item.PSIsContainer) { $pending.Push($item.FullName) }
            else { [void]$files.Add($item.FullName) }
        }
    }
    # Delete only enumerated task-owned files, then empty directories. Never recursive.
    foreach ($file in $files) { [IO.File]::Delete($file) }
    for ($i=$directories.Count-1; $i -ge 0; $i--) { [IO.Directory]::Delete($directories[$i],$false) }
}

if ($All -and $Package -ne 'Both') { throw '-All cannot be combined with -Package Portable or Source.' }
if ($Version -notmatch '^[0-9A-Za-z][0-9A-Za-z._-]*$') { throw 'Version contains unsafe filename characters.' }
$projectRoot = Full-Directory (Split-Path -Parent $PSScriptRoot)
if (-not $PayloadDirectory) { $PayloadDirectory = Join-Path $projectRoot 'artifacts\personal-20261101-release-r23' }
if (-not $OutputDirectory) { $OutputDirectory = Split-Path -Parent $projectRoot }
$payloadRoot = Full-Directory $PayloadDirectory
$outputRoot = Full-Directory $OutputDirectory
if ((Is-Within $outputRoot $projectRoot) -or (Is-Within $outputRoot $payloadRoot)) { throw 'OutputDirectory must be outside both the source tree and payload to avoid self-inclusion.' }
Assert-NoReparse $projectRoot
Assert-NoReparse $outputRoot
[void][IO.Directory]::CreateDirectory($outputRoot)
$engine = Join-Path $projectRoot 'third_party\engine\7za.exe'
Assert-NoReparse $engine
if (-not [IO.File]::Exists($engine)) { throw 'The audited local 7za engine is missing.' }
$tempParent = 'E:\Codex\Temp'
Assert-NoReparse $tempParent
[void][IO.Directory]::CreateDirectory($tempParent)
$runRoot = Join-Path $tempParent ('Unfolva-Pack-' + [Guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($runRoot)
$oldTemp = $env:TEMP; $oldTmp = $env:TMP
$env:TEMP = $runRoot; $env:TMP = $runRoot
$packages = [Collections.Generic.List[object]]::new()
$toPublish = [Collections.Generic.List[object]]::new()
try {
    $kinds = @('Portable','Source')
    if ($Package -ne 'Both') { $kinds = @($Package) }
    foreach ($kind in $kinds) {
        Write-Host "Preparing $kind ZIP with explicit UTF-8 names..."
        if ($kind -eq 'Portable') {
            $inventory = Get-Inventory $payloadRoot '' $false
            $fileName = "Unfolva-$Version-win-x64-Portable.zip"
        } else {
            $inventory = Get-Inventory $projectRoot 'Ideorin.Archiver' $true
            $fileName = "Unfolva-$Version-Source.zip"
        }
        if ($inventory.Files.Count -eq 0) { throw "$kind input has no files." }
        $snapshot = Join-Path $runRoot ($kind + '-input')
        Copy-Snapshot $inventory $snapshot
        [string[]]$inputNames = @((Get-ChildItem -LiteralPath $snapshot -Force).Name)
        [Array]::Sort($inputNames,[StringComparer]::Ordinal)
        $listPath = Join-Path $runRoot ($kind + '-inputs.txt')
        [IO.File]::WriteAllLines($listPath,$inputNames,[Text.UTF8Encoding]::new($false))
        $archivePath = Join-Path $runRoot $fileName
        $engineArgs = @('a','-tzip','-mcu=on','-mx=5','-mmt=2','-scsUTF-8','-sccUTF-8','-bd','-bb0','-y','-spd','-r',$archivePath,('@' + $listPath))
        Push-Location -LiteralPath $snapshot
        try { $engineOutput = @(& $engine @engineArgs 2>&1); $engineExit = $LASTEXITCODE }
        finally { Pop-Location }
        if ($engineExit -ne 0) { throw "7za failed for $kind (exit $engineExit): $($engineOutput -join [Environment]::NewLine)" }
        Write-Host "Verifying every $kind path and SHA256 using .NET ZipArchive default decoding..."
        $verified = Verify-Zip $archivePath $inventory
        $archiveHash = (Get-FileHash -LiteralPath $archivePath -Algorithm SHA256).Hash
        $destination = Join-Path $outputRoot $fileName
        [void]$packages.Add([pscustomobject]@{ kind=$kind; fileName=$fileName; outputPath=$destination; archiveBytes=([IO.FileInfo]$archivePath).Length; archiveSha256=$archiveHash; passed=$true; defaultDotNetZipNameDecoder=$true; explicitCodePage=$null; sevenZipUtf8Option='-mcu=on'; fileCount=$verified.fileCount; directoryCount=$verified.directoryCount; files=$verified.files; directories=$verified.directories })
        [void]$toPublish.Add([pscustomobject]@{ Source=$archivePath; Target=$destination })
    }
    $reportName = "Unfolva-$Version-$Package-package-verification.json"
    $reportPath = Join-Path $outputRoot $reportName
    $reportTemp = Join-Path $runRoot $reportName
    $report = [ordered]@{ schemaVersion=1; recordedAt=[DateTimeOffset]::Now.ToString('o'); passed=$true; version=$Version; selectedPackages=$Package; sourcePrefix='Ideorin.Archiver/'; sourceExcludedPathComponents=@('bin','obj','artifacts','.git'); verification='System.IO.Compression.ZipArchive default filename decoding; exact case-sensitive path inventory, case-insensitive duplicate rejection, safe relative names, length and SHA256 compared with unchanged original files.'; engineSha256=(Get-FileHash -LiteralPath $engine -Algorithm SHA256).Hash; packages=@($packages) }
    [IO.File]::WriteAllText($reportTemp,($report | ConvertTo-Json -Depth 12),[Text.UTF8Encoding]::new($false))
    # All requested packages have passed verification before replacing any delivery file.
    foreach ($item in $toPublish) { Publish-VerifiedFile $item.Source $item.Target }
    Publish-VerifiedFile $reportTemp $reportPath
    [pscustomobject]@{ passed=$true; report=$reportPath; packages=@($packages | Select-Object kind,outputPath,archiveSha256,fileCount,directoryCount) } | ConvertTo-Json -Depth 5
} finally {
    $env:TEMP = $oldTemp; $env:TMP = $oldTmp
    try { Remove-OwnedTemporaryTree $runRoot }
    catch { Write-Warning "Temporary cleanup did not complete: $runRoot. $($_.Exception.Message)" }
}
