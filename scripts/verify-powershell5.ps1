#requires -Version 7.0
# SPDX-License-Identifier: MIT
# Packaging preflight only. The Windows PowerShell child parses files; it never invokes them.
param(
    [Parameter(Mandatory=$true)][ValidateNotNullOrEmpty()][string[]]$ScriptPath,
    [string]$WorkRoot='E:\Codex\Temp',
    [string]$ReportFile,
    [ValidateRange(1,120)][int]$TimeoutSeconds=30
)
$ErrorActionPreference='Stop'
function OutputPath([string]$Path) {
    $full=[IO.Path]::GetFullPath($Path)
    if (![IO.Path]::GetPathRoot($full).Equals('E:\',[StringComparison]::OrdinalIgnoreCase)) { throw 'PowerShell 5 verification outputs must stay on E:.' }
    foreach ($part in $full.Substring(3).Split([char]'\',[StringSplitOptions]::RemoveEmptyEntries)) {
        if ($part.IndexOfAny([IO.Path]::GetInvalidFileNameChars()) -ge 0 -or $part.EndsWith('.') -or $part.EndsWith(' ') -or $part -match '^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(\.|$)') { throw 'Invalid verification output path.' }
    }
    $ancestor=$full
    while ($ancestor) {
        if ((Test-Path -LiteralPath $ancestor) -and ((Get-Item -LiteralPath $ancestor -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Verification output paths must not contain reparse points.' }
        $ancestor=[IO.Path]::GetDirectoryName($ancestor)
    }
    return $full
}
$WorkRoot=OutputPath $WorkRoot
if ($ReportFile) {
    $ReportFile=OutputPath $ReportFile
    if (Test-Path -LiteralPath $ReportFile) { throw 'Verification report must be a new file.' }
}
$systemFolder=if ([Environment]::Is64BitOperatingSystem -and ![Environment]::Is64BitProcess) {'Sysnative'} else {'System32'}
$powershell=Join-Path $env:WINDIR ($systemFolder+'\WindowsPowerShell\v1.0\powershell.exe')
if (!(Test-Path -LiteralPath $powershell -PathType Leaf)) { throw 'Windows PowerShell 5 is required for this packaging check.' }
$work=Join-Path $WorkRoot ('Unfolva-PowerShell5-'+[guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($work) | Out-Null
$requestPath=Join-Path $work 'request.json'
$parserReport=Join-Path $work 'parser-result.json'
$utf8=[Text.UTF8Encoding]::new($false,$true)
$handles=[Collections.Generic.List[IDisposable]]::new()
$inputs=[Collections.Generic.List[object]]::new()
$seen=[Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
try {
    foreach ($path in $ScriptPath) {
        $file=Get-Item -LiteralPath $path -Force
        if ($file.PSIsContainer) { throw 'A script path must name a file.' }
        if (!$seen.Add($file.FullName)) { continue }
        # Retain read sharing only until the real PS5 parser has finished with this exact file.
        $handle=[IO.File]::Open($file.FullName,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
        $handles.Add($handle)
        $bytes=[IO.File]::ReadAllBytes($file.FullName)
        $bom=$bytes.Length -ge 3 -and $bytes[0] -eq 0xef -and $bytes[1] -eq 0xbb -and $bytes[2] -eq 0xbf
        $nonAscii=$false
        for ($i=$(if($bom){3}else{0});$i -lt $bytes.Length;$i++) { if ($bytes[$i] -gt 127) { $nonAscii=$true;break } }
        $encodingError=$null
        try { $null=$utf8.GetString($bytes) } catch [Text.DecoderFallbackException] { $encodingError='invalid-utf8' }
        if (!$encodingError -and $nonAscii -and !$bom) { $encodingError='missing-utf8-bom' }
        $inputs.Add([pscustomobject]@{path=$file.FullName;bytes=$bytes.Length;sha256=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes));utf8Bom=$bom;nonAscii=$nonAscii;encodingError=$encodingError})
    }
    if (!$inputs.Count) { throw 'At least one script file is required.' }
    [IO.File]::WriteAllText($requestPath,(@{paths=@($inputs | ForEach-Object path);report=$parserReport}|ConvertTo-Json -Depth 4),$utf8)
    $requestBase64=[Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($requestPath))
    # Paths are data loaded from JSON, never interpolated as PowerShell source.
    $child=@'
$ErrorActionPreference='Stop'
if ($PSVersionTable.PSEdition -ne 'Desktop' -or $PSVersionTable.PSVersion.Major -ne 5) { throw 'Expected real Windows PowerShell 5 Desktop.' }
$requestPath=[Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('__REQUEST_BASE64__'))
$request=[IO.File]::ReadAllText($requestPath,[Text.Encoding]::UTF8)|ConvertFrom-Json
$rows=@(foreach($path in $request.paths) {
    $tokens=$null;$parseErrors=$null
    $null=[Management.Automation.Language.Parser]::ParseFile($path,[ref]$tokens,[ref]$parseErrors)
    [pscustomobject]@{path=$path;errors=@($parseErrors|ForEach-Object {[pscustomobject]@{id=$_.ErrorId;message=$_.Message;line=$_.Extent.StartLineNumber;column=$_.Extent.StartColumnNumber}})}
})
$record=[ordered]@{version=$PSVersionTable.PSVersion.ToString();edition=$PSVersionTable.PSEdition;processId=$PID;results=$rows;targetScriptsExecuted=$false}
[IO.File]::WriteAllText($request.report,($record|ConvertTo-Json -Depth 8),[Text.UTF8Encoding]::new($false))
'@
    $child=$child.Replace('__REQUEST_BASE64__',$requestBase64)
    $encoded=[Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($child))
    $start=[Diagnostics.ProcessStartInfo]::new($powershell)
    $start.UseShellExecute=$false;$start.CreateNoWindow=$true;$start.WindowStyle=[Diagnostics.ProcessWindowStyle]::Hidden
    $start.WorkingDirectory=$work;$start.RedirectStandardOutput=$true;$start.RedirectStandardError=$true
    $start.Environment['TEMP']=$work;$start.Environment['TMP']=$work
    foreach ($argument in @('-NoLogo','-NoProfile','-NonInteractive','-WindowStyle','Hidden','-EncodedCommand',$encoded)) { $start.ArgumentList.Add($argument) }
    $process=[Diagnostics.Process]::Start($start)
    try {
        $stdout=$process.StandardOutput.ReadToEndAsync();$stderr=$process.StandardError.ReadToEndAsync()
        if (!$process.WaitForExit($TimeoutSeconds*1000)) { $process.Kill($true);$process.WaitForExit();throw 'Windows PowerShell 5 parsing timed out.' }
        $outText=$stdout.GetAwaiter().GetResult();$errText=$stderr.GetAwaiter().GetResult()
        if ($process.ExitCode -ne 0 -or !(Test-Path -LiteralPath $parserReport -PathType Leaf)) { throw ('Windows PowerShell 5 parser failed: '+$errText+$outText) }
    } finally { $process.Dispose() }
    $parsed=Get-Content -LiteralPath $parserReport -Raw -Encoding utf8 | ConvertFrom-Json
    if ($parsed.edition -ne 'Desktop' -or ([version]$parsed.version).Major -ne 5 -or @($parsed.results).Count -ne $inputs.Count) { throw 'Unexpected Windows PowerShell parser report.' }
    $rows=@(foreach ($inputFile in $inputs) {
        $match=@($parsed.results | Where-Object { $_.path -ceq $inputFile.path })
        if ($match.Count -ne 1) { throw 'Parser input/report mismatch.' }
        $after=(Get-FileHash -LiteralPath $inputFile.path -Algorithm SHA256).Hash
        if ($after -ne $inputFile.sha256) { throw 'A script changed while being checked.' }
        [pscustomobject]@{path=$inputFile.path;bytes=$inputFile.bytes;sha256=$after;utf8Bom=$inputFile.utf8Bom;nonAscii=$inputFile.nonAscii;encodingError=$inputFile.encodingError;parseErrors=@($match[0].errors);passed=(!$inputFile.encodingError -and @($match[0].errors).Count -eq 0)}
    })
    $failures=@($rows | Where-Object {!$_.passed}).Count
    $record=[pscustomobject][ordered]@{recordedAt=(Get-Date).ToString('o');passed=($failures -eq 0);failures=$failures;count=$rows.Count;scope='UTF-8/BOM policy and real Windows PowerShell 5 ParseFile only; no target script execution';parserExecutable=$powershell;parserVersion=$parsed.version;parserEdition=$parsed.edition;targetScriptsExecuted=$false;work=$work;parserReport=$parserReport;guardSha256=(Get-FileHash -LiteralPath $PSCommandPath -Algorithm SHA256).Hash;results=$rows}
    if ($ReportFile) {
        [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($ReportFile)) | Out-Null
        $output=[IO.File]::Open($ReportFile,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::Read)
        try { $json=$utf8.GetBytes(($record|ConvertTo-Json -Depth 10));$output.Write($json,0,$json.Length) } finally { $output.Dispose() }
    }
    if ($failures) { throw ("Windows PowerShell 5 contract failed for $failures script(s): "+(($rows|Where-Object {!$_.passed}|ForEach-Object {$_.path+' ['+$(if($_.encodingError){$_.encodingError}else{'syntax'})+']'})-join '; ')) }
    $record
} finally { foreach ($handle in $handles) { $handle.Dispose() } }
