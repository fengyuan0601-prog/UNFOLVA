param(
    [Parameter(Mandatory)][string]$SourceRoot,
    [Parameter(Mandatory)][string]$MingwBin,
    [Parameter(Mandatory)][string]$Output
)
$ErrorActionPreference = 'Stop'
$env:PATH = "$MingwBin;$env:PATH"
$flags = @('-shared', '-O2', '-std=c++17', '-s', '-static', '-static-libgcc', '-static-libstdc++')
& (Join-Path $MingwBin 'g++.exe') @flags -I (Join-Path $SourceRoot 'CPP') (Join-Path $PSScriptRoot 'ArchiveBridge.cpp') -o $Output -lole32 -loleaut32 -luuid
if ($LASTEXITCODE) { throw '7-Zip adapter compilation failed.' }
