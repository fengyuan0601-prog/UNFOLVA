# SPDX-License-Identifier: MIT
param([string]$MingwBin='E:\Codex\Programs\TIAVE-msys64-20261016\ucrt64\bin')
$ErrorActionPreference='Stop'
$project=Split-Path -Parent $PSScriptRoot
$env:PATH=$MingwBin+';'+$env:PATH
$env:TEMP='E:\Codex\Temp';$env:TMP=$env:TEMP
$work=Join-Path $env:TEMP ('Unfolva-MenuHost-Build-'+[guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work|Out-Null
$resource=Join-Path $work 'MenuHost.o'
$output=Join-Path $project 'artifacts\Unfolva.MenuHost.exe'
Push-Location (Join-Path $project 'src\Archiver.Shell')
try {
 & (Join-Path $MingwBin 'windres.exe') --codepage=65001 -i MenuHost.rc -O coff -o $resource
 if($LASTEXITCODE){throw 'Menu-host resource build failed.'}
 & (Join-Path $MingwBin 'g++.exe') -O2 -std=c++17 -static -static-libgcc -static-libstdc++ -municode -mwindows '-Wl,--no-insert-timestamp' -Wall -Wextra MenuHost.cpp $resource -o $output -luser32
 if($LASTEXITCODE){throw 'Menu-host build failed.'}
 & (Join-Path $PSScriptRoot 'verify-app-manifest.ps1') -Executable $output
 Get-FileHash -LiteralPath $output -Algorithm SHA256
} finally {Pop-Location}
