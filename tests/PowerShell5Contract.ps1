#requires -Version 7.0
# SPDX-License-Identifier: MIT
param([string]$WorkRoot='E:\Codex\Temp',[string]$ReportFile)
$ErrorActionPreference='Stop'
$guard=Join-Path (Split-Path -Parent $PSScriptRoot) 'scripts\verify-powershell5.ps1'
$root=Join-Path ([IO.Path]::GetFullPath($WorkRoot)) ('Unfolva-PowerShell5Tests-'+[guid]::NewGuid().ToString('N'))
if (![IO.Path]::GetPathRoot($root).Equals('E:\',[StringComparison]::OrdinalIgnoreCase)) { throw 'Contract tests must stay on E:.' }
if ($ReportFile) {
    $ReportFile=[IO.Path]::GetFullPath($ReportFile)
    if (![IO.Path]::GetPathRoot($ReportFile).Equals('E:\',[StringComparison]::OrdinalIgnoreCase) -or (Test-Path -LiteralPath $ReportFile)) { throw 'Contract report must be a new file on E:.' }
}
[IO.Directory]::CreateDirectory($root) | Out-Null
$results=[Collections.Generic.List[object]]::new()
function Fixture([string]$Name,[byte[]]$Bytes) {
    $path=Join-Path $root ($Name+'.ps1');[IO.File]::WriteAllBytes($path,$Bytes);return $path
}
function Utf8Bytes([string]$Text,[bool]$Bom=$false) {
    $utf8=[Text.UTF8Encoding]::new($Bom)
    return ,([byte[]]($utf8.GetPreamble()+$utf8.GetBytes($Text)))
}
function Case([string]$Name,[string]$Path,[bool]$Accept,[string]$FailureKind,[string]$MustNotExist) {
    $evidence=Join-Path $root ($Name+'.json');$before=(Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash
    try {
        $failure=$null
        try { $null=& $guard -ScriptPath $Path -WorkRoot $root -ReportFile $evidence } catch { $failure=$_.Exception.Message }
        if (!(Test-Path -LiteralPath $evidence)) { throw ('Guard did not finish parsing: '+$failure) }
        $parsed=Get-Content -LiteralPath $evidence -Raw | ConvertFrom-Json
        if (([version]$parsed.parserVersion).Major -ne 5 -or $parsed.parserEdition -ne 'Desktop' -or $parsed.targetScriptsExecuted -ne $false) { throw 'Wrong parser host or execution policy.' }
        if ($Accept) { if ($failure -or !$parsed.passed) { throw ('Valid script rejected: '+$failure) } }
        else {
            if (!$failure -or $parsed.passed) { throw 'Invalid script was accepted.' }
            if ($FailureKind -eq 'syntax') { if (@($parsed.results[0].parseErrors).Count -eq 0) { throw 'Expected real PS5 syntax errors.' } }
            elseif ($parsed.results[0].encodingError -ne $FailureKind) { throw ('Wrong encoding rejection: '+$parsed.results[0].encodingError) }
        }
        if ((Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash -ne $before) { throw 'Input fixture was modified.' }
        if ($MustNotExist -and (Test-Path -LiteralPath $MustNotExist)) { throw 'Target script was executed and wrote its sentinel.' }
        $results.Add([pscustomobject]@{name=$Name;passed=$true;script=$Path;scriptSha256=$before;guardReport=$evidence;guardReportSha256=(Get-FileHash -LiteralPath $evidence -Algorithm SHA256).Hash;parserVersion=$parsed.parserVersion;targetScriptsExecuted=$false})
    } catch { $results.Add([pscustomobject]@{name=$Name;passed=$false;error=$_.Exception.Message;guardReport=$evidence}) }
}
$ascii=Fixture 'ascii' (Utf8Bytes '$value = 1; Write-Output $value')
Case 'ascii-without-bom-passes' $ascii $true '' ''
$chinese='$value = "'+[char]0x4e2d+[char]0x6587+'"; Write-Output $value'
$bom=Fixture 'utf8-bom' (Utf8Bytes $chinese $true)
Case 'chinese-utf8-bom-passes' $bom $true '' ''
$missingBom=Fixture 'missing-bom' (Utf8Bytes $chinese)
Case 'chinese-without-bom-rejected' $missingBom $false 'missing-utf8-bom' ''
$syntax=Fixture 'syntax-error' (Utf8Bytes 'function Broken {')
Case 'syntax-error-rejected' $syntax $false 'syntax' ''
$invalid=Fixture 'invalid-utf8' ([byte[]]@(0xef,0xbb,0xbf,0x23,0xc3,0x28))
Case 'invalid-utf8-rejected' $invalid $false 'invalid-utf8' ''
$sentinel=Join-Path $root 'MUST-NOT-BE-WRITTEN.txt'
$sideEffect=Fixture 'must-not-execute' (Utf8Bytes ("[IO.File]::WriteAllText('"+$sentinel.Replace("'","''")+"','target executed')") $true)
Case 'write-file-statement-is-never-executed' $sideEffect $true '' $sentinel
$ps7Only=Fixture 'ps7-only-syntax' (Utf8Bytes '$value = $null ?? 1')
Case 'ps7-syntax-rejected-by-real-ps5' $ps7Only $false 'syntax' ''
$failures=@($results|Where-Object {!$_.passed}).Count
$record=[ordered]@{recordedAt=(Get-Date).ToString('o');passed=($failures -eq 0);count=$results.Count;failures=$failures;scope='Seven isolated encoding/parser/non-execution checks; no product scripts, installation, registry or GUI';root=$root;guardSha256=(Get-FileHash -LiteralPath $guard -Algorithm SHA256).Hash;testSha256=(Get-FileHash -LiteralPath $PSCommandPath -Algorithm SHA256).Hash;sideEffectSentinelAbsent=(!(Test-Path -LiteralPath $sentinel));results=@($results)}
if ($ReportFile) {
    [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($ReportFile)) | Out-Null
    $stream=[IO.File]::Open($ReportFile,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::Read)
    try { $bytes=[Text.Encoding]::UTF8.GetBytes(($record|ConvertTo-Json -Depth 8));$stream.Write($bytes,0,$bytes.Length) } finally { $stream.Dispose() }
}
if ($failures) { throw "$failures Windows PowerShell 5 contract regression(s) failed." }
$record|ConvertTo-Json -Depth 8
