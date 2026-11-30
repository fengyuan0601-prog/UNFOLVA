param([string]$MingwBin = 'E:\Codex\Programs\TIAVE-msys64-20261016\ucrt64\bin')
$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
$env:PATH = $MingwBin + ';' + $env:PATH
$env:TEMP = 'E:\Codex\Temp'
New-Item -ItemType Directory -Force -Path (Join-Path $projectRoot 'artifacts') | Out-Null
& (Join-Path $MingwBin 'g++.exe') -shared -O2 -std=c++17 -static -static-libgcc -static-libstdc++ -municode -Wall -Wextra -Wno-misleading-indentation (Join-Path $projectRoot 'src\Archiver.Shell\ShellCommand.cpp') -o (Join-Path $projectRoot 'artifacts\Unfolva.Shell.dll') -lole32 -lshlwapi -luuid -lshell32 -ladvapi32
if ($LASTEXITCODE) { throw 'Shell build failed' }
