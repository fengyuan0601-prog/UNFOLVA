# Regression checks for the 1.1.1 audit fixes and the 1.1.2 fixes. Run with PowerShell 7 against a built payload:
#   pwsh -File scripts/test-audit-fixes.ps1 -Payload <payload folder from build.json> -Scratch <new empty folder>
# Exits 0 when every check passes. Only the Scratch folder is written; the OneDrive check is read-only.
param(
    [Parameter(Mandatory)][string]$Payload,
    [Parameter(Mandatory)][string]$Scratch
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
Add-Type -Path (Join-Path $Payload 'Archiver.Core.dll')
$Scratch = [IO.Path]::GetFullPath($Scratch)
$null = New-Item -ItemType Directory -Force $Scratch
$worker = Join-Path $Payload 'Unfolva.Public.Worker.exe'
$results = [ordered]@{}

function Invoke-Worker($request) {
    $psi = [Diagnostics.ProcessStartInfo]::new($worker)
    $psi.UseShellExecute = $false
    $psi.RedirectStandardInput = $true; $psi.RedirectStandardOutput = $true; $psi.RedirectStandardError = $true
    $psi.StandardInputEncoding = [Text.UTF8Encoding]::new($false); $psi.StandardOutputEncoding = [Text.UTF8Encoding]::new($false)
    $psi.Environment['TEMP'] = $Scratch; $psi.Environment['TMP'] = $Scratch
    $p = [Diagnostics.Process]::Start($psi)
    $p.StandardInput.WriteLine(($request | ConvertTo-Json -Compress -Depth 5)); $p.StandardInput.Flush()
    $last = $null
    while ($null -ne ($line = $p.StandardOutput.ReadLine())) { $last = $line; if ($line -match '"Kind":"result"') { break } }
    $p.StandardInput.Close(); [void]$p.WaitForExit(20000)
    [pscustomobject]@{ Raw = $last; Result = ($last | ConvertFrom-Json) }
}
function New-Zip($path, [string[]]$names, [datetime]$when) {
    if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path }
    $zip = [IO.Compression.ZipFile]::Open($path, 'Create')
    foreach ($name in $names) {
        $entry = $zip.CreateEntry($name); $entry.LastWriteTime = [DateTimeOffset]::new($when)
        $writer = [IO.StreamWriter]::new($entry.Open()); $writer.Write("data $name"); $writer.Dispose()
    }
    $zip.Dispose()
}
function New-EmptyDir($path) {
    if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path -Recurse -Force }
    $null = New-Item -ItemType Directory $path
}
function Test-OtherProcess([string]$command) {
    $p = Start-Process powershell -ArgumentList '-NoProfile', '-Command', "try { $command -ErrorAction Stop; exit 0 } catch { exit 1 }" -Wait -PassThru -WindowStyle Hidden
    $p.ExitCode -eq 0
}

# Modified times show in local time; the list reply carries no computed display fields.
$when = [datetime]::new(2024, 5, 1, 12, 0, 0, [DateTimeKind]::Local)
$timeZip = Join-Path $Scratch 'time.zip'; New-Zip $timeZip @('ok.txt') $when
$r = Invoke-Worker @{ Operation = 'list'; Archive = $timeZip }
$modified = [datetime]::Parse($r.Result.Items[0].Modified, [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::RoundtripKind)
$item = [Ideorin.Archiver.Core.ArchiveItem]::new(0, 'ok.txt', 1, 1, $false, $false, $modified, $false)
$results['Modified time shows as local 2024-05-01 12:00'] = $item.ModifiedText -eq '2024-05-01 12:00'
$results['List reply omits computed display fields'] = $r.Raw -notmatch '"ModifiedText"|"SizeText"|"TypeText"|"Name"'

# Names Windows cannot store are mapped; everything is extracted and the count is reported.
$namesZip = Join-Path $Scratch 'names.zip'; New-Zip $namesZip @('ok.txt', 'notes: v2.txt', 'CON.txt', 'dir/trail. ', 'a?b*.txt') $when
$out = Join-Path $Scratch 'out-names'; New-EmptyDir $out
$r = Invoke-Worker @{ Operation = 'extract'; Archive = $namesZip; Destination = $out }
$got = (Get-ChildItem -LiteralPath $out -Recurse -File | ForEach-Object { [IO.Path]::GetRelativePath($out, $_.FullName) } | Sort-Object) -join '|'
$results['Invalid names mapped and all entries extracted'] = $r.Result.Success -and $got -eq ((@('_CON.txt', 'a_b_.txt', 'dir\trail', 'notes_ v2.txt', 'ok.txt') | Sort-Object) -join '|')
$results['Renamed entry count reported'] = $r.Result.Message -match '4 个名称'

# Path traversal is still refused before anything is written.
$travZip = Join-Path $Scratch 'trav.zip'; New-Zip $travZip @('ok.txt', '../evil.txt') $when
$out = Join-Path $Scratch 'out-trav'; New-EmptyDir $out
$r = Invoke-Worker @{ Operation = 'extract'; Archive = $travZip; Destination = $out }
$results['Traversal refused, nothing written'] = !$r.Result.Success -and $r.Result.Code -eq 'unsafe-path' -and
    !(Test-Path (Join-Path $Scratch 'evil.txt')) -and @(Get-ChildItem -LiteralPath $out).Count -eq 0

# Junctions are still refused, for the archive path and the destination.
$real = Join-Path $Scratch 'real'; $junction = Join-Path $Scratch 'junction'
$null = New-Item -ItemType Directory -Force $real; Copy-Item $timeZip (Join-Path $real 'time.zip') -Force
if (!(Test-Path -LiteralPath $junction)) { $null = New-Item -ItemType Junction -Path $junction -Target $real }
try {
    $results['Archive reached through a junction refused'] = (Invoke-Worker @{ Operation = 'list'; Archive = (Join-Path $junction 'time.zip') }).Result.Code -eq 'unsafe-link'
    $results['Extract into a junction refused'] = (Invoke-Worker @{ Operation = 'extract'; Archive = $timeZip; Destination = $junction }).Result.Code -eq 'unsafe-link'
    $results['Junction rejected by the reparse check'] = $(try { [Ideorin.Archiver.Core.SafeOutput]::RejectReparse($junction); $false } catch { $true })
} finally { [IO.Directory]::Delete($junction) }

# Cloud-file folders (OneDrive) are accepted. Read-only; skipped when OneDrive is not set up.
if ($env:OneDrive -and (Test-Path -LiteralPath $env:OneDrive)) {
    $results['OneDrive folder accepted by the reparse check'] = $(try { [Ideorin.Archiver.Core.SafeOutput]::RejectReparse($env:OneDrive); $true } catch { $false })
}

# A pinned output folder still lets other programs work inside it, but cannot be moved away.
$parent = Join-Path $Scratch 'pin'; New-EmptyDir $parent
$held = Join-Path $parent 'held'; $null = New-Item -ItemType Directory $held
'x' | Set-Content (Join-Path $held 'a.txt'); 'y' | Set-Content (Join-Path $parent 'sib.txt')
$pin = [Ideorin.Archiver.Core.SafeOutput]::new($held)
try {
    $results['Pinned folder: another program renames a file inside'] = Test-OtherProcess "Rename-Item -LiteralPath '$held\a.txt' -NewName 'b.txt'"
    $results['Pinned folder: another program moves a file in'] = Test-OtherProcess "Move-Item -LiteralPath '$parent\sib.txt' -Destination '$held\sib.txt'"
    $results['Pinned folder cannot be renamed'] = -not (Test-OtherProcess "Rename-Item -LiteralPath '$held' -NewName 'moved'")
    $results['Parent of pinned folder cannot be renamed'] = -not (Test-OtherProcess "Rename-Item -LiteralPath '$parent' -NewName 'pin2'")
} finally { $pin.Dispose() }
$results['Pinned folder file state as expected'] = (Test-Path "$held\b.txt") -and (Test-Path "$held\sib.txt") -and !(Test-Path "$held\a.txt")

# ---- 1.1.2 ----
function Invoke-WorkerAll($request) {
    $psi = [Diagnostics.ProcessStartInfo]::new($worker)
    $psi.UseShellExecute = $false
    $psi.RedirectStandardInput = $true; $psi.RedirectStandardOutput = $true; $psi.RedirectStandardError = $true
    $psi.StandardInputEncoding = [Text.UTF8Encoding]::new($false); $psi.StandardOutputEncoding = [Text.UTF8Encoding]::new($false)
    $psi.Environment['TEMP'] = $Scratch; $psi.Environment['TMP'] = $Scratch
    $p = [Diagnostics.Process]::Start($psi)
    $p.StandardInput.WriteLine(($request | ConvertTo-Json -Compress -Depth 5)); $p.StandardInput.Flush()
    $lines = [Collections.Generic.List[string]]::new()
    while ($null -ne ($line = $p.StandardOutput.ReadLine())) { $lines.Add($line); if ($line -match '"Kind":"result"') { break } }
    $p.StandardInput.Close(); [void]$p.WaitForExit(20000)
    [pscustomobject]@{ Lines = $lines; Result = ($lines[$lines.Count - 1] | ConvertFrom-Json) }
}
function Get-Files($dir) { (Get-ChildItem -LiteralPath $dir -Recurse -File | ForEach-Object { [IO.Path]::GetRelativePath($dir, $_.FullName) } | Sort-Object) -join '|' }

# A retry skips the entries an earlier attempt wrote, so "keep both" adds no second copies.
$retryZip = Join-Path $Scratch 'retry.zip'; New-Zip $retryZip @('a.txt', 'b.txt', 'c.txt') $when
$listed = (Invoke-Worker @{ Operation = 'list'; Archive = $retryZip }).Result
$out = Join-Path $Scratch 'out-retry'; New-EmptyDir $out
$first = Invoke-WorkerAll @{ Operation = 'extract'; Archive = $retryZip; Destination = $out; Selected = @(0); ExpectedArchiveStamp = $listed.ArchiveStamp }
$results['Extraction reports each written entry and the archive stamp'] = ($first.Lines -match '"CommittedEntryId":0').Count -eq 1 -and ($first.Lines -match ('"ArchiveStamp":"' + $listed.ArchiveStamp + '"')).Count -ge 1
$r = Invoke-Worker @{ Operation = 'extract'; Archive = $retryZip; Destination = $out; Conflict = 'Rename'; Done = @(0); ExpectedArchiveStamp = $listed.ArchiveStamp }
$results['Retry with written entries: no "(2)" copies, all counted'] = $r.Result.Success -and (Get-Files $out) -eq 'a.txt|b.txt|c.txt' -and $r.Result.Completed -eq 3
$r = Invoke-Worker @{ Operation = 'extract'; Archive = $retryZip; Destination = $out; Done = @(0) }
$results['Written entries without the archive stamp are refused'] = $r.Result.Code -eq 'request'
$r = Invoke-Worker @{ Operation = 'test'; Archive = $retryZip; Done = @(0); ExpectedArchiveStamp = $listed.ArchiveStamp }
$results['Written entries in a test request are refused'] = $r.Result.Code -eq 'request'

# Output goes to local disks only.
$r = Invoke-Worker @{ Operation = 'extract'; Archive = $retryZip; Destination = '\\server\share\out' }
$results['Network destination is refused'] = $r.Result.Code -eq 'unsafe-path'
$results['Network path check matches the dialog'] = [Ideorin.Archiver.Core.SafeOutput]::IsNetworkPath('\\server\share') -and -not [Ideorin.Archiver.Core.SafeOutput]::IsNetworkPath('C:\out')

# A large listing arrives in chunks and loses nothing.
$manyZip = Join-Path $Scratch 'many.zip'; New-Zip $manyZip (1..2500 | ForEach-Object { "f$_.txt" }) $when
$r = Invoke-WorkerAll @{ Operation = 'list'; Archive = $manyZip }
$chunks = @($r.Lines | Where-Object { $_.StartsWith('{"Kind":"items"') } | ForEach-Object { ($_ | ConvertFrom-Json).Items })
$results['Large listing: 2 chunks, 2500 entries in order, none in the result'] = $r.Result.Success -and ($r.Lines -match '^\{"Kind":"items"').Count -eq 2 -and $chunks.Count -eq 2500 -and $null -eq $r.Result.Items -and $chunks[0].Key -eq 'f1.txt' -and $chunks[2499].Key -eq 'f2500.txt'

# A compressed TAR is decoded once for browsing and extracting; a change to it is decoded again.
function New-TarGz($path, [string]$text) {
    $tarPath = "$path.tmp.tar"; if (Test-Path -LiteralPath $tarPath) { Remove-Item -LiteralPath $tarPath }
    $tar = [IO.File]::Create($tarPath); $writer = [Formats.Tar.TarWriter]::new($tar, [Formats.Tar.TarEntryFormat]::Pax, $false)
    foreach ($name in 'x/1.txt', 'x/2.txt') {
        $entry = [Formats.Tar.PaxTarEntry]::new([Formats.Tar.TarEntryType]::RegularFile, $name)
        $entry.DataStream = [IO.MemoryStream]::new([Text.Encoding]::UTF8.GetBytes("$text $name")); $writer.WriteEntry($entry)
    }
    $writer.Dispose(); $tar.Dispose()
    $source = [IO.File]::OpenRead($tarPath); $target = [IO.File]::Create($path)
    $gzip = [IO.Compression.GZipStream]::new($target, [IO.Compression.CompressionLevel]::Optimal); $source.CopyTo($gzip)
    $gzip.Dispose(); $target.Dispose(); $source.Dispose(); Remove-Item -LiteralPath $tarPath
}
$sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
$cache = Join-Path $Scratch "Unfolva-Public-Recovery\$sid\decoded"
function Get-CacheEntries { @(Get-ChildItem -LiteralPath $cache -Force -File -ErrorAction SilentlyContinue) }
$tgz = Join-Path $Scratch 'cache.tar.gz'; New-TarGz $tgz 'first'
$listed = (Invoke-Worker @{ Operation = 'list'; Archive = $tgz }).Result
$afterList = Get-CacheEntries
$out = Join-Path $Scratch 'out-cache'; New-EmptyDir $out
$r = Invoke-Worker @{ Operation = 'extract'; Archive = $tgz; Destination = $out; ExpectedArchiveStamp = $listed.ArchiveStamp }
$results['Decoded TAR kept once after browsing, reused for extracting'] = $listed.Success -and $afterList.Count -eq 1 -and $afterList[0].Name -like '*.decoded' -and
    $r.Result.Success -and (Get-Content -Raw "$out\x\1.txt") -eq 'first x/1.txt' -and (Get-CacheEntries).Count -eq 1 -and (Get-CacheEntries)[0].Name -eq $afterList[0].Name
Start-Sleep -Milliseconds 50; New-TarGz $tgz 'second'
$out = Join-Path $Scratch 'out-cache2'; New-EmptyDir $out
$r = Invoke-Worker @{ Operation = 'extract'; Archive = $tgz; Destination = $out }
$results['Changed archive is decoded again; only the newest entry is kept'] = $r.Result.Success -and (Get-Content -Raw "$out\x\1.txt") -eq 'second x/1.txt' -and (Get-CacheEntries).Count -eq 1 -and (Get-CacheEntries)[0].Name -ne $afterList[0].Name
# Testing never reads the cache: it still passes with the cached copy blanked.
$entry = (Get-CacheEntries)[0]; [IO.File]::WriteAllBytes($entry.FullName, [byte[]]::new($entry.Length))
$r = Invoke-Worker @{ Operation = 'test'; Archive = $tgz }
$results['Integrity test decodes the source again'] = $r.Result.Success -and $r.Result.Completed -ge 2
[Ideorin.Archiver.Core.DecodedCache]::Clear($Scratch)
$results['Clearing removes the decoded entries'] = (Get-CacheEntries).Count -eq 0

$failed = 0
foreach ($check in $results.GetEnumerator()) {
    $ok = $check.Value -eq $true; if (!$ok) { $failed++ }
    '{0}  {1}' -f $(if ($ok) { 'PASS' } else { 'FAIL' }), $check.Key
}
'{0}/{1} passed' -f ($results.Count - $failed), $results.Count
exit $(if ($failed) { 1 } else { 0 })
