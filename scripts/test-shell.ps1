param([string]$PayloadDirectory, [string]$Dotnet='E:\Codex\Programs\UNFOLVA-dotnet-10.0.404\dotnet.exe', [string]$MingwBin='E:\Codex\Programs\TIAVE-msys64-20261016\ucrt64\bin')
$ErrorActionPreference='Stop'
$projectRoot=Split-Path -Parent $PSScriptRoot
$env:DOTNET_ROOT=Split-Path -Parent $Dotnet; $env:DOTNET_ROOT_X64=$env:DOTNET_ROOT
$env:DOTNET_CLI_HOME='E:\Codex\Home\dotnet'; $env:NUGET_PACKAGES='E:\Codex\Cache\nuget'; $env:NUGET_HTTP_CACHE_PATH='E:\Codex\Cache\nuget-http'
$env:TEMP='E:\Codex\Temp'; $env:TMP=$env:TEMP; $env:PATH=$MingwBin+';'+$env:PATH
$area=Join-Path $env:TEMP ('Unfolva-Shell-'+[guid]::NewGuid().ToString('N'))
$env:UNFOLVA_SHELL_TEST_RESULT=$area
New-Item -ItemType Directory -Path $area|Out-Null
& $Dotnet publish (Join-Path $projectRoot 'tests\ShellTransportReceiver\ShellTransportReceiver.csproj') -c Release --self-contained false -o $area
if($LASTEXITCODE){throw 'Receiver build failed'}
Copy-Item -LiteralPath (Join-Path $PayloadDirectory 'Unfolva.Shell.dll') -Destination $area
$sample=Join-Path $area '中文 路径 & Unicode😀.zip'; [IO.File]::WriteAllText($sample,'Synthetic selection transport fixture; never opened as an archive.')
$smoke=Join-Path $area 'ShellSmoke.exe'
& (Join-Path $MingwBin 'g++.exe') -O2 -std=c++17 -static -municode (Join-Path $projectRoot 'tests\ShellSmoke.cpp') -o $smoke -lole32 -luuid -lshell32
if($LASTEXITCODE){throw 'COM test compilation failed'}
& $smoke --dll (Join-Path $area 'Unfolva.Shell.dll') $sample --all
if($LASTEXITCODE){throw 'Native invocation failed'}
$commands=@('open','extract-here','extract-to','create-zip','create')
$deadline=[DateTime]::UtcNow.AddSeconds(15)
while(@($commands|Where-Object{!(Test-Path -LiteralPath (Join-Path $area ($_+'.json')))}).Count -and [DateTime]::UtcNow -lt $deadline){Start-Sleep -Milliseconds 100}
$results=foreach($command in $commands){
 $received=Get-Content -LiteralPath (Join-Path $area ($command+'.json')) -Raw|ConvertFrom-Json
 if($received.command -ne '--'+$command -or $received.paths.Count -ne 1 -or $received.paths[0] -cne $sample){throw 'Selection protocol mismatch'}
 [ordered]@{command=$command;passed=$true;receivedUnicodePath=$true}
}
[ordered]@{recordedAt=(Get-Date).ToString('o');method='Native DLL + actual IShellItemArray + isolated protocol receiver, not WPF or Explorer UI';dllSha256=(Get-FileHash -LiteralPath (Join-Path $area 'Unfolva.Shell.dll')).Hash;results=$results}|ConvertTo-Json -Depth 6|Set-Content -LiteralPath (Join-Path $projectRoot 'docs\test-results\shell-transport.json') -Encoding utf8
Write-Output '5/5 native pipe commands passed.'
