param(
    [Parameter(Mandatory)][string]$SourceRoot,
    [Parameter(Mandatory)][string]$MingwBin,
    [Parameter(Mandatory)][string]$Output
)
$ErrorActionPreference = 'Stop'
$env:PATH = "$MingwBin;$env:PATH"
# No link timestamp, no path-derived image base and no build-folder paths, so the same sources give the same DLL.
$flags = @('-shared', '-O2', '-std=c++17', '-s', '-static', '-static-libgcc', '-static-libstdc++', '-Wl,--no-insert-timestamp', '-Wl,--disable-auto-image-base', "-ffile-prefix-map=$SourceRoot=7zip", "-ffile-prefix-map=$PSScriptRoot=bridge")
& (Join-Path $MingwBin 'g++.exe') @flags -I (Join-Path $SourceRoot 'CPP') (Join-Path $PSScriptRoot 'ArchiveBridge.cpp') -o $Output -lole32 -loleaut32 -luuid
if ($LASTEXITCODE) { throw '7-Zip adapter compilation failed.' }
