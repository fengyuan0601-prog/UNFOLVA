# Regression checks for the 1.1.1 audit fixes. Run with PowerShell 7 against a built payload:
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

$failed = 0
foreach ($check in $results.GetEnumerator()) {
    $ok = $check.Value -eq $true; if (!$ok) { $failed++ }
    '{0}  {1}' -f $(if ($ok) { 'PASS' } else { 'FAIL' }), $check.Key
}
'{0}/{1} passed' -f ($results.Count - $failed), $results.Count
exit $(if ($failed) { 1 } else { 0 })
