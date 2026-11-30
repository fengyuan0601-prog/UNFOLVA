param([string]$Dotnet = 'E:\Codex\Programs\UNFOLVA-dotnet-10.0.404\dotnet.exe')
$ErrorActionPreference='Stop'
$projectRoot=Split-Path -Parent $PSScriptRoot
$env:DOTNET_ROOT=Split-Path -Parent $Dotnet
$env:DOTNET_CLI_HOME='E:\Codex\Home\dotnet'; $env:DOTNET_CLI_TELEMETRY_OPTOUT='1'
$env:NUGET_PACKAGES='E:\Codex\Cache\nuget'; $env:NUGET_HTTP_CACHE_PATH='E:\Codex\Cache\nuget-http'
$env:TEMP='E:\Codex\Temp'; $env:TMP=$env:TEMP
$destination=Join-Path $env:TEMP ('Unfolva-Client-'+[guid]::NewGuid().ToString('N')+'\app-protocol-tests')
& $Dotnet publish (Join-Path $projectRoot 'src\Archiver.Worker\Archiver.Worker.csproj') -c Release -o $destination --self-contained true
if ($LASTEXITCODE) { throw 'Worker test publish failed' }
& $Dotnet publish (Join-Path $projectRoot 'tests\Archiver.App.Protocol.Tests\Archiver.App.Protocol.Tests.csproj') -c Release -o $destination --self-contained true
if ($LASTEXITCODE) { throw 'Client test publish failed' }
$lines = & (Join-Path $destination 'Archiver.App.Protocol.Tests.exe')
$result=$LASTEXITCODE
$lines | Write-Output
$report = $lines | Where-Object { $_ -match '^E:\\.*client-protocol\.json$' } | Select-Object -Last 1
if ($report) { Copy-Item -LiteralPath $report -Destination (Join-Path $projectRoot 'docs\test-results\client-protocol.json') -Force }
if ($result) { throw 'Client protocol tests failed' }
