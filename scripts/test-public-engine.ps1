param([string]$Payload, [string]$Scratch, [string]$Fixtures, [string]$RarFixtures)
$ErrorActionPreference='Stop'
New-Item -ItemType Directory -Force $Scratch | Out-Null
$Scratch=(Resolve-Path $Scratch).Path
$engine=Join-Path (Resolve-Path $Payload) 'engine\7z.exe'
$worker=Join-Path (Resolve-Path $Payload) 'Unfolva.Public.Worker.exe'
$results=[Collections.Generic.List[object]]::new()
function RunWorker([hashtable]$Request) {
    $process=[Diagnostics.Process]::new()
    $start=$process.StartInfo
    $start.FileName=$worker
    $start.UseShellExecute=$false
    $start.CreateNoWindow=$true
    $start.RedirectStandardInput=$start.RedirectStandardOutput=$start.RedirectStandardError=$true
    $start.Environment['TEMP']=$start.Environment['TMP']=$Scratch
    $start.StandardInputEncoding=$start.StandardOutputEncoding=[Text.UTF8Encoding]::new($false)
    try {
        $null=$process.Start()
        $wire=[ordered]@{}
        foreach ($key in $Request.Keys) { $wire[$key.Substring(0,1).ToUpperInvariant()+$key.Substring(1)]=$Request[$key] }
        $process.StandardInput.WriteLine(($wire | ConvertTo-Json -Compress))
        $process.StandardInput.Flush()
        $out=$process.StandardOutput.ReadToEndAsync()
        $err=$process.StandardError.ReadToEndAsync()
        if (!$process.WaitForExit(45000)) { $process.Kill($true); throw 'Worker timed out' }
        $lines=$out.GetAwaiter().GetResult().Trim() -split '\r?\n'
        $result=($lines | Select-Object -Last 1) | ConvertFrom-Json
        if ($result.Kind -ne 'result') { throw "No result: $($err.GetAwaiter().GetResult())" }
        # A large listing arrives in chunks before the result, as the application receives it.
        $chunks=@($lines | Where-Object { $_.StartsWith('{"Kind":"items"') } | ForEach-Object { ($_ | ConvertFrom-Json).Items })
        if ($chunks.Count -and $null -eq $result.Items) { $result.Items=$chunks }
        return $result
    } finally { $process.Dispose() }
}
function Worker($request) {
    $result=RunWorker $request
    if (!$result.Success) { throw "$($request.operation) $($result.Code): $($result.Message)" }
    return $result
}
function Check($name,[scriptblock]$test) {
    try { & $test | Out-Null; $results.Add(@{test=$name;passed=$true}) }
    catch { $results.Add(@{test=$name;passed=$false;error=$_.Exception.Message}) }
}
function Roundtrip($archive,$dest,[string]$secret) {
    $listed=Worker @{operation='list';archive=$archive;password=$secret}
    if (!$listed.Items.Count) { throw 'Unexpected empty listing' }
    Worker @{operation='test';archive=$archive;password=$secret}
    Worker @{operation='extract';archive=$archive;destination=$dest;password=$secret;expectedArchiveStamp=$listed.ArchiveStamp}
    foreach ($item in $listed.Items) {
        $path=Join-Path $dest $item.Key
        if ($item.Directory) {
            if (!(Test-Path -LiteralPath $path -PathType Container)) { throw "Missing directory $path" }
        } elseif ((Get-Item -LiteralPath $path).Length -ne $item.Size) { throw "File size mismatch: $path" }
    }
}
$zip=Join-Path $Scratch 'duplicate.zip'
Add-Type -AssemblyName System.IO.Compression
$stream=[IO.File]::Open($zip,'Create')
$archive=[IO.Compression.ZipArchive]::new($stream,[IO.Compression.ZipArchiveMode]::Create)
try {
    foreach ($value in 'first','second') {
        $writer=[IO.StreamWriter]::new($archive.CreateEntry('中文/same.txt').Open())
        try { $writer.Write($value) } finally { $writer.Dispose() }
    }
} finally { $archive.Dispose(); $stream.Dispose() }
Set-Content -LiteralPath $zip -Stream Zone.Identifier -Value ('[ZoneTransfer]'+[Environment]::NewLine+'ZoneId=3') -NoNewline
Check 'ZIP exact duplicate selection and source marker' {
    $listed=Worker @{operation='list';archive=$zip}
    $dest=Join-Path $Scratch 'selected'
    if ($listed.Items.Count -ne 2 -or $listed.Items[1].Key -cne '中文/same.txt') { throw 'ZIP listing mismatch' }
    Worker @{operation='extract';archive=$zip;destination=$dest;selected=@(1);expectedArchiveStamp=$listed.ArchiveStamp}
    $file=Join-Path $dest '中文/same.txt'
    if ([IO.File]::ReadAllText($file) -cne 'second') { throw 'Wrong entry extracted' }
    if ((Get-Content -LiteralPath $file -Stream Zone.Identifier -Raw) -notmatch 'ZoneId=3') { throw 'Source marker missing' }
}
$folder=Join-Path $Scratch '源文件夹'
New-Item -ItemType Directory -Force (Join-Path $folder '空目录') | Out-Null
$source=Join-Path $folder '文档.txt'
[IO.File]::WriteAllText($source,'样本内容')
foreach ($format in 'zip','7z') {
    Check "$format encrypted creation and roundtrip" {
        $created=Join-Path $Scratch "created.$format"
        $dest=Join-Path $Scratch $format
        $secret='example-pass'
        Worker @{operation='create';archive='';format=$format;destination=$created;sources=@($folder);password=$secret;encryptHeaders=($format -eq '7z')}
        Roundtrip $created $dest $secret
        if ((RunWorker @{operation='test';archive=$created;password='wrong'}).Success) { throw 'Wrong password accepted' }
        if ([IO.File]::ReadAllText((Join-Path $dest '源文件夹/文档.txt')) -cne '样本内容') { throw 'Contents differ' }
    }
}
Check 'solid 7z numbered volumes' {
    $data=Join-Path $Scratch 'random.bin'
    $bytes=[byte[]]::new(9000)
    [Random]::new(13).NextBytes($bytes)
    [IO.File]::WriteAllBytes($data,$bytes)
    $split=Join-Path $Scratch 'split.7z'
    & $engine a -t7z -v2k -- $split $data $source | Out-Null
    if ($LASTEXITCODE) { throw 'Fixture creation failed' }
    Roundtrip ($split+'.002') (Join-Path $Scratch 'volumes') ''
}
Check 'GZip read and CRC' {
    $gzip=Join-Path $Scratch '资料.txt.gz'
    $stream=[IO.File]::Open($gzip,'Create')
    try {
        $deflate=[IO.Compression.GZipStream]::new($stream,[IO.Compression.CompressionMode]::Compress,$true)
        try { $deflate.Write([Text.Encoding]::UTF8.GetBytes('gzip 数据')) } finally { $deflate.Dispose() }
    } finally { $stream.Dispose() }
    Roundtrip $gzip (Join-Path $Scratch 'gzip') ''
    $bytes=[IO.File]::ReadAllBytes($gzip)
    $bytes[$bytes.Length-8]=$bytes[$bytes.Length-8] -bxor 1
    [IO.File]::WriteAllBytes($gzip,$bytes)
    if ((RunWorker @{operation='test';archive=$gzip}).Code -ne 'integrity') { throw 'Invalid CRC accepted' }
}
if ($Fixtures) {
    Check 'RAR read, test and extract' { Roundtrip (Join-Path $Fixtures 'Shell-Fixtures\双击-RAR.rar') (Join-Path $Scratch 'rar') '' }
    foreach ($ext in 'zst','xz','bz2') {
        Check "TAR.$ext read, test and extract" {
            Roundtrip (Join-Path $Fixtures "Soak-Fixtures\中文与空目录.tar.$ext") (Join-Path $Scratch "tar-$ext") ''
        }
    }
    Check 'TAR.XZ rejects path traversal' {
        $bad=Join-Path $Fixtures 'Soak-Fixtures\路径穿越-必须拒绝.tar.xz'
        $result=RunWorker @{operation='extract';archive=$bad;destination=(Join-Path $Scratch 'unsafe')}
        if ($result.Success -or $result.Code -notlike 'unsafe*') { throw "Wrong rejection: $($result.Code) $($result.Message)" }
    }
}
if ($RarFixtures) {
    $encrypted=@('Rar.EncryptedParts.part04.rar','Rar5.encrypted_filesAndHeader.rar','Rar5.solid.encrypted_headers.rar')
    $plain=@('Rar.multi.solid.part03.rar','Rar4.multi.part03.rar','Rar5.multi.part03.rar','Rar5.crc_blake2.rar')
    foreach ($sample in $encrypted+$plain) {
        Check $sample {
            $archive=Join-Path $RarFixtures $sample
            $password=if ($sample -in $encrypted) { 'test' } else { '' }
            Roundtrip $archive (Join-Path $Scratch $sample) $password
        }
    }
}
@{os=[Environment]::OSVersion.VersionString; recordedAt=[DateTimeOffset]::Now; results=$results} |
    ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $Scratch 'results.json') -Encoding utf8
$results | ForEach-Object { [PSCustomObject]$_ } | Format-Table test,passed,error -Wrap
if ($results.Where({ !$_.passed }).Count) { exit 1 }
