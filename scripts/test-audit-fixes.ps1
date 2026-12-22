# Regression checks for the 1.1.1 audit fixes and the 1.1.2 and 1.1.4 fixes. Run with PowerShell 7 against a built payload:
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

# ---- 1.1.4 ----
$engine = Join-Path $Payload 'engine\7z.exe'
$src = Join-Path $Scratch 'src114'; New-EmptyDir $src
$one = Join-Path $src 'one.txt'; 'one' | Set-Content $one

# Drive roots work as a destination. Only this uniquely named file is written there, and it is removed again.
$drive = [IO.Path]::GetPathRoot($Scratch); $unique = 'unfolva-check-' + [guid]::NewGuid().ToString('N')
$rootZip = Join-Path $Scratch 'root.zip'; New-Zip $rootZip @("$unique.txt") $when
try {
    $r = Invoke-Worker @{ Operation = 'extract'; Archive = $rootZip; Destination = $drive }
    $results['Extract straight to a drive root'] = $r.Result.Success -and (Test-Path "$drive$unique.txt")
    $r = Invoke-Worker @{ Operation = 'create'; Sources = @("$drive$unique.txt"); Destination = "$drive$unique.zip" }
    $results['Create an archive in a drive root'] = $r.Result.Success -and (Test-Path "$drive$unique.zip")
} finally { foreach ($file in "$drive$unique.txt", "$drive$unique.zip") { if (Test-Path $file) { Remove-Item $file } } }
$results['Drive root holds no leftover guard'] = @(Get-ChildItem $drive -Force -Filter '.unfolva-guard-*').Count -eq 0

# A wrong password asks again; damage after the password has proved right does not.
foreach ($case in @(@('headers.7z', @('-mhe=on')), @('data.7z', @()), @('aes.zip', @('-mem=AES256')), @('crypto.zip', @()))) {
    $path = Join-Path $Scratch $case[0]; & $engine a -pright @($case[1]) -- $path $one | Out-Null
    $r = Invoke-Worker @{ Operation = 'extract'; Archive = $path; Password = 'wrong'; Destination = (Join-Path $Scratch 'out-pw') }
    $good = Invoke-Worker @{ Operation = 'test'; Archive = $path; Password = 'right' }
    $results["Wrong password reported as such: $($case[0])"] = $r.Result.Code -eq 'password' -and $good.Result.Success
}
$bad = Join-Path $Scratch 'damaged.7z'; $noise = Join-Path $src 'noise.bin'; [IO.File]::WriteAllBytes($noise, [Security.Cryptography.RandomNumberGenerator]::GetBytes(200KB))
& $engine a -pright -mhe=on -ms=off -- $bad $noise | Out-Null
$bytes = [IO.File]::ReadAllBytes($bad); $bytes[50000] = $bytes[50000] -bxor 255; [IO.File]::WriteAllBytes($bad, $bytes)
$results['Damage behind a proven password is still an integrity failure'] = (Invoke-Worker @{ Operation = 'test'; Archive = $bad; Password = 'right' }).Result.Code -eq 'integrity'

# Conflicts on paths beyond 260 characters.
$deep = Join-Path $Scratch ('long\' + ((1..6 | ForEach-Object { 'n' * 40 }) -join '\'))
foreach ($mode in 'Rename', 'Skip', 'Overwrite') {
    $null = Invoke-Worker @{ Operation = 'extract'; Archive = $timeZip; Destination = "$deep\$mode" }
    $r = Invoke-Worker @{ Operation = 'extract'; Archive = $timeZip; Destination = "$deep\$mode"; Conflict = $mode }
    $results["Long path, second extraction: $mode"] = $r.Result.Success -and @(Get-ChildItem -LiteralPath "\\?\$deep\$mode").Count -eq $(if ($mode -eq 'Rename') { 2 } else { 1 })
}

# Entries that share a Windows name are all kept, under every policy, and repeat extraction is stable.
$dup = Join-Path $Scratch 'collide.zip'; New-Zip $dup @('A.txt', 'a.txt', 'a (2).txt', 'x:y.txt', 'x_y.txt') $when
foreach ($mode in 'Rename', 'Skip', 'Overwrite') {
    $out = Join-Path $Scratch "out-collide-$mode"; New-EmptyDir $out
    $r = Invoke-Worker @{ Operation = 'extract'; Archive = $dup; Destination = $out; Conflict = $mode }
    $texts = (Get-ChildItem -LiteralPath $out | ForEach-Object { Get-Content -Raw -LiteralPath $_.FullName } | Sort-Object -Unique -CaseSensitive).Count
    $results["Names that collide inside one archive are all kept: $mode"] = $r.Result.Success -and $texts -eq 5 -and $r.Result.Completed -eq 5
}
$r = Invoke-Worker @{ Operation = 'extract'; Archive = $dup; Destination = $out; Conflict = 'Overwrite' }
$results['Overwriting again adds no files'] = $r.Result.Success -and @(Get-ChildItem -LiteralPath $out).Count -eq 5

# "./" and doubled slashes are harmless; ".." behind them is still refused.
$dots = Join-Path $Scratch 'dots.zip'; New-Zip $dots @('./a.txt', './d//b.txt') $when
$out = Join-Path $Scratch 'out-dots'; New-EmptyDir $out
$results['ZIP names with ./ and //'] = (Invoke-Worker @{ Operation = 'extract'; Archive = $dots; Destination = $out }).Result.Success -and (Get-Files $out) -eq 'a.txt|d\b.txt'
foreach ($name in './../evil.txt', 'd/./../../evil.txt', '/evil.txt', './/../evil.txt') {
    New-Zip $dots @($name) $when
    $results["Still refused: $name"] = (Invoke-Worker @{ Operation = 'extract'; Archive = $dots; Destination = $out }).Result.Code -eq 'unsafe-path'
}

# TAR endings and links.
function New-TarHeader([string]$name, [int]$size, [char]$type, [string]$link) {
    $h = [byte[]]::new(512); $put = { param($s, $o) [Text.Encoding]::ASCII.GetBytes($s).CopyTo($h, $o) }
    & $put $name 0; & $put '0000644' 100; & $put '0000000' 108; & $put '0000000' 116; & $put ([Convert]::ToString($size, 8).PadLeft(11, '0')) 124
    & $put '14000000000' 136; & $put '        ' 148; $h[156] = [byte]$type; & $put $link 157; & $put "ustar`0" 257; & $put '00' 263
    $sum = 0; foreach ($b in $h) { $sum += $b }; & $put ([Convert]::ToString($sum, 8).PadLeft(6, '0') + "`0 ") 148; , $h
}
$data = [byte[]]::new(512); [Text.Encoding]::ASCII.GetBytes('hello').CopyTo($data, 0); $zero = [byte[]]::new(512)
$body = (New-TarHeader 'p/a.txt' 5 '0' '') + $data + (New-TarHeader 'p/b.txt' 5 '0' '') + $data
$tars = [ordered]@{ 'one-block' = $body + $zero; 'no-end' = $body; 'link' = $body + (New-TarHeader 'p/latest' 0 '2' 'a.txt') + $zero + $zero
    'cut' = $body[0..1300]; 'tail' = $body + $zero + $zero + $data; 'only-link' = (New-TarHeader 'p/latest' 0 '2' 'a.txt') + $zero + $zero }
$tarResult = @{}
foreach ($name in $tars.Keys) {
    $path = Join-Path $Scratch "$name.tar"; [IO.File]::WriteAllBytes($path, [byte[]]$tars[$name]); $out = Join-Path $Scratch "out-tar-$name"; New-EmptyDir $out
    $tarResult[$name] = (Invoke-Worker @{ Operation = 'extract'; Archive = $path; Destination = $out }).Result
}
$results['TAR with one zero block'] = $tarResult['one-block'].Success -and (Get-Files "$Scratch\out-tar-one-block") -eq 'p\a.txt|p\b.txt'
$results['TAR without an end marker extracts and says so'] = $tarResult['no-end'].Success -and $tarResult['no-end'].Message -match '可能不完整' -and (Get-Files "$Scratch\out-tar-no-end") -eq 'p\a.txt|p\b.txt'
$results['TAR cut inside an entry is refused'] = $tarResult['cut'].Code -eq 'integrity'
$results['TAR with data after its end is refused'] = $tarResult['tail'].Code -eq 'integrity'
$results['Archive with a link: the rest is extracted, the link counted'] = $tarResult['link'].Success -and $tarResult['link'].Message -match '1 个是链接' -and (Get-Files "$Scratch\out-tar-link") -eq 'p\a.txt|p\b.txt'
$results['Archive with a link can be tested'] = (Invoke-Worker @{ Operation = 'test'; Archive = "$Scratch\link.tar" }).Result.Success
$results['Nothing but links is refused'] = $tarResult['only-link'].Code -eq 'unsafe-link'

# Plain .xz and .bz2 hold one file; a TAR inside is still opened as a TAR; a damaged one fails.
foreach ($type in 'xz', 'bzip2') {
    $path = "$one.$(if ($type -eq 'xz') { 'xz' } else { 'bz2' })"; & $engine a "-t$type" -- $path $one | Out-Null
    $out = Join-Path $Scratch "out-$type"; New-EmptyDir $out
    $first = Invoke-Worker @{ Operation = 'list'; Archive = $path }; $r = Invoke-Worker @{ Operation = 'extract'; Archive = $path; Destination = $out }
    $results["Single-file $type"] = $first.Result.Items.Count -eq 1 -and $r.Result.Success -and (Get-FileHash "$out\one.txt").Hash -eq (Get-FileHash $one).Hash
}
$path = Join-Path $Scratch 'plain-name.xz'; & $engine a -txz -- $path "$Scratch\one-block.tar" | Out-Null
$results['TAR inside a plain .xz is listed as a TAR'] = (Invoke-Worker @{ Operation = 'list'; Archive = $path }).Result.Items.Count -eq 2
$path = Join-Path $Scratch 'not-a.tar.xz'; & $engine a -txz -- $path $one | Out-Null
$results['A .tar.xz without a TAR is refused'] = -not (Invoke-Worker @{ Operation = 'list'; Archive = $path }).Result.Success

# Clear reports.
$fake = Join-Path $Scratch 'fake.zip'; 'not an archive' | Set-Content $fake
$r = Invoke-Worker @{ Operation = 'list'; Archive = $fake }
$results['A file that is no archive is named as such'] = $r.Result.Code -eq 'format' -and $r.Result.Message -match '无法识别'
# Errors raised by .NET itself carry their code in HResult; disk full must keep its own message.
$errorCode = [Ideorin.Archiver.Core.SafeOutput].GetMethod('WindowsError', [Reflection.BindingFlags]'NonPublic,Static')
$results['Windows error codes are read from .NET exceptions'] = $errorCode.Invoke($null, @([IO.IOException]::new('x', 0x80070070))) -eq 112 -and
    $errorCode.Invoke($null, @([IO.FileNotFoundException]::new())) -eq 2 -and $errorCode.Invoke($null, @([IO.IOException]::new('x'))) -eq 0
$results['A file that is gone is reported as such'] = (Invoke-Worker @{ Operation = 'list'; Archive = "$Scratch\gone.zip" }).Result.Code -eq 'not-found'
$out = Join-Path $Scratch 'out-ro'; $null = Invoke-Worker @{ Operation = 'extract'; Archive = $timeZip; Destination = $out }
Set-ItemProperty "$out\ok.txt" IsReadOnly $true
$r = Invoke-Worker @{ Operation = 'extract'; Archive = $timeZip; Destination = $out; Conflict = 'Overwrite' }
Set-ItemProperty "$out\ok.txt" IsReadOnly $false
$results['Read-only target is named and kept'] = $r.Result.Code -eq 'access' -and $r.Result.FailedEntry -eq 'ok.txt' -and $r.Result.Message -match '只读'

# Volumes next to other files; a real gap is still reported.
$split = Join-Path $Scratch 'vol.7z'; & $engine a -v60k -- $split $noise | Out-Null
foreach ($suffix in '20261211123456', '20261211') { 'note' | Set-Content "$split.$suffix" }
$results['Volumes beside date-named files'] = (Invoke-Worker @{ Operation = 'test'; Archive = "$split.001" }).Result.Success
Move-Item "$split.002" "$split.hidden"
$results['A missing middle volume is reported'] = (Invoke-Worker @{ Operation = 'list'; Archive = "$split.001" }).Result.Code -eq 'missing-volume'

# Creation: names with a leading space, files other programs write or lock, progress.
$odd = Join-Path $src 'odd'; $null = New-Item -ItemType Directory "$odd\ sub"
foreach ($file in "$odd\ lead.txt", "$odd\ sub\ x.txt") { [IO.File]::WriteAllText($file, 'x') }
$r = Invoke-Worker @{ Operation = 'create'; Sources = @("$odd\ lead.txt", "$odd\ sub"); Destination = "$Scratch\odd.zip" }
$out = Join-Path $Scratch 'out-odd'; $x = Invoke-Worker @{ Operation = 'extract'; Archive = "$Scratch\odd.zip"; Destination = $out }
$results['Names with a leading space'] = $r.Result.Success -and $x.Result.Success -and (Get-Files $out) -eq ' lead.txt| sub\ x.txt'
$busy = Join-Path $src 'busy'; $null = New-Item -ItemType Directory $busy; $log = [IO.File]::Open("$busy\open.log", 'Create', 'ReadWrite', 'ReadWrite')
try {
    $log.Write([byte[]](65, 66, 67)); $log.Flush()
    $r = Invoke-Worker @{ Operation = 'create'; Sources = @($busy); Destination = "$Scratch\busy.zip" }
    $results['A file being written is archived and counted'] = $r.Result.Success -and $r.Result.Message -match '1 个文件正被其他程序写入'
} finally { $log.Dispose() }
$lock = [IO.File]::Open("$busy\open.log", 'Open', 'ReadWrite', 'None')
try {
    $r = Invoke-Worker @{ Operation = 'create'; Sources = @($busy); Destination = "$Scratch\locked.zip" }
    $results['A locked file stops creation and is named'] = $r.Result.Code -eq 'in-use' -and $r.Result.Message -match 'open\.log' -and !(Test-Path "$Scratch\locked.zip")
} finally { $lock.Dispose() }
$big = Join-Path $src 'big'; $null = New-Item -ItemType Directory $big
1..12 | ForEach-Object { [IO.File]::WriteAllBytes("$big\$_.bin", [Security.Cryptography.RandomNumberGenerator]::GetBytes(8MB)) }
foreach ($format in 'zip', '7z') {
    $r = Invoke-WorkerAll @{ Operation = 'create'; Sources = @($big); Destination = "$Scratch\big.$format"; Format = $format; Password = 'pass%word' }
    $percents = @($r.Lines | ForEach-Object { ($_ | ConvertFrom-Json).Percent } | Where-Object { $null -ne $_ })
    $results["Creation reports rising progress: $format"] = $r.Result.Success -and $percents.Count -ge 4 -and $percents[-1] -le 100 -and -not (Compare-Object $percents @($percents | Sort-Object) -SyncWindow 0)
}
$out = Join-Path $Scratch 'out-big'
$r = Invoke-WorkerAll @{ Operation = 'extract'; Archive = "$Scratch\big.zip"; Destination = $out; Password = 'pass%word' }
$percents = @($r.Lines | ForEach-Object { ($_ | ConvertFrom-Json).Percent } | Where-Object { $null -ne $_ })
$results['Extraction reports progress up to 100'] = $r.Result.Success -and $percents[-1] -eq 100
$results['No temporary files left behind'] = @(Get-ChildItem -LiteralPath $Scratch -Recurse -Force -File | Where-Object { $_.Name -like '.ideorin-*' -or $_.Name -like '.unfolva-guard-*' -or $_.Name -like '*.jsonl' }).Count -eq 0

$failed = 0
foreach ($check in $results.GetEnumerator()) {
    $ok = $check.Value -eq $true; if (!$ok) { $failed++ }
    '{0}  {1}' -f $(if ($ok) { 'PASS' } else { 'FAIL' }), $check.Key
}
'{0}/{1} passed' -f ($results.Count - $failed), $results.Count
exit $(if ($failed) { 1 } else { 0 })
