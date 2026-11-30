param([string]$Dotnet = 'E:\Codex\Programs\UNFOLVA-dotnet-10.0.404\dotnet.exe', [switch]$SkipLarge)
$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
$env:DOTNET_ROOT = Split-Path -Parent $Dotnet; $env:DOTNET_CLI_HOME = 'E:\Codex\Home\dotnet'
$env:DOTNET_CLI_TELEMETRY_OPTOUT='1'; $env:NUGET_PACKAGES='E:\Codex\Cache\nuget'; $env:NUGET_HTTP_CACHE_PATH='E:\Codex\Cache\nuget-http'
$env:TEMP='E:\Codex\Temp'; $env:TMP=$env:TEMP
# Extract the pinned upstream fixtures before suites that use them.
& (Join-Path $PSScriptRoot 'test-rar.ps1') -Dotnet $Dotnet
$projects = @('Archiver.Tests','SecurityRegression','Archiver.App.Controls.Tests')
if (!$SkipLarge) { $projects += 'Archiver.ExtendedTests' }
foreach ($name in $projects) {
    $path = Join-Path $projectRoot "tests\$name\$name.csproj"
    $argument = if ($name -eq 'SecurityRegression') { Join-Path $projectRoot 'docs\test-results\security-regression.json' } else { $projectRoot }
    & $Dotnet run --project $path -c Release -- $argument
    if ($LASTEXITCODE) { throw "Test suite failed: $name" }
}
