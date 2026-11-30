param(
    [string]$Dotnet = 'E:\Codex\Programs\UNFOLVA-dotnet-10.0.404\dotnet.exe',
    [string]$FixtureRoot = 'E:\Codex\Temp\Archiver\sharpcompress-0.50.7\tests\TestArchives',
    [string]$ReportRoot,
    [string]$ProductionCorePath
)
$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
if (!$ReportRoot) { $ReportRoot = Join-Path $projectRoot 'docs\test-results\gzip-headers' }
if (![IO.Path]::GetFullPath($ReportRoot).StartsWith('E:\', [StringComparison]::OrdinalIgnoreCase)) { throw 'Reports must stay on E:' }
$env:DOTNET_ROOT = Split-Path -Parent $Dotnet
$env:DOTNET_CLI_HOME = 'E:\Codex\Home\dotnet'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'
$env:NUGET_PACKAGES = 'E:\Codex\Cache\nuget'
$env:NUGET_HTTP_CACHE_PATH = 'E:\Codex\Cache\nuget-http'
$env:TEMP = 'E:\Codex\Temp'; $env:TMP = $env:TEMP
if (!(Test-Path -LiteralPath $FixtureRoot)) {
    $archive = Join-Path $projectRoot 'third_party\sharpcompress-0.50.7.zip'
    if ((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ne 'AC1CDBC864DE6CC0DBAAD44758F537CF84C2A80B553607C2263B7B5FC5B8F06F') { throw 'Upstream fixture source hash mismatch' }
    $extractRoot = Join-Path $env:TEMP ('Unfolva-GzipFixtures-' + [guid]::NewGuid().ToString('N'))
    Expand-Archive -LiteralPath $archive -DestinationPath $extractRoot
    $FixtureRoot = Join-Path $extractRoot 'sharpcompress-0.50.7\tests\TestArchives'
}
$testProject = Join-Path $projectRoot 'tests\Archiver.GzipHeader.Tests\Archiver.GzipHeader.Tests.csproj'
$buildOptions = @('-m:1', '-nr:false', '-p:UseSharedCompilation=false')
if ($ProductionCorePath) {
    if (!(Test-Path -LiteralPath $ProductionCorePath)) { throw 'ProductionCorePath does not exist' }
    $buildOptions += "-p:ProductionCorePath=$([IO.Path]::GetFullPath($ProductionCorePath))"
}
& $Dotnet build $testProject -c Release @buildOptions
if ($LASTEXITCODE) { throw 'GZip header regression build failed' }
& $Dotnet run --project $testProject -c Release --no-build -- $ReportRoot $FixtureRoot
if ($LASTEXITCODE) { throw 'GZip header regression failed; inspect gzip-header-regression.json' }
