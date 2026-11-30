param(
 [string]$Dotnet='E:\Codex\Programs\UNFOLVA-dotnet-10.0.404\dotnet.exe',
 [string]$ReportRoot,
 [string]$FixtureRoot='E:\Codex\Temp\Archiver\sharpcompress-0.50.7\tests\TestArchives'
)
$ErrorActionPreference='Stop'
$project=Split-Path -Parent $PSScriptRoot
if(!$ReportRoot){$ReportRoot=Join-Path $project ('artifacts\format-tests-'+[guid]::NewGuid().ToString('N'))}
if(-not [IO.Path]::GetFullPath($ReportRoot).StartsWith('E:\',[StringComparison]::OrdinalIgnoreCase)){throw 'Test output must stay on E:'}
$env:DOTNET_ROOT=Split-Path -Parent $Dotnet
$env:DOTNET_CLI_HOME='E:\Codex\Home\dotnet';$env:DOTNET_CLI_TELEMETRY_OPTOUT='1'
$env:NUGET_PACKAGES='E:\Codex\Cache\nuget';$env:NUGET_HTTP_CACHE_PATH='E:\Codex\Cache\nuget-http'
$env:TEMP='E:\Codex\Temp';$env:TMP=$env:TEMP
if(!(Test-Path -LiteralPath $FixtureRoot -PathType Container)){
 $archive=Join-Path $project 'third_party\sharpcompress-0.50.7.zip'
 if((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ne 'AC1CDBC864DE6CC0DBAAD44758F537CF84C2A80B553607C2263B7B5FC5B8F06F'){throw 'Upstream fixture source hash mismatch'}
 $extractRoot=Join-Path $env:TEMP ('Unfolva-FormatFixtures-'+[guid]::NewGuid().ToString('N'))
 Expand-Archive -LiteralPath $archive -DestinationPath $extractRoot
 $FixtureRoot=Join-Path $extractRoot 'sharpcompress-0.50.7\tests\TestArchives'
}
$test=Join-Path $project 'tests\Archiver.FormatExpansion.Tests\Archiver.FormatExpansion.Tests.csproj'
& $Dotnet build $test -c Release -p:RestoreLockedMode=true -m:1 -nr:false -p:UseSharedCompilation=false
if($LASTEXITCODE){throw 'Format expansion test build failed'}
& $Dotnet run --project $test -c Release --no-build -- $ReportRoot (Join-Path $project 'third_party\engine\7za.exe') $FixtureRoot
if($LASTEXITCODE){throw 'Format expansion regression failed; inspect the JSON report'}
