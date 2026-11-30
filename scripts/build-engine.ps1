param(
    [string]$MingwBin = 'E:\Codex\Programs\TIAVE-msys64-20261016\ucrt64\bin',
    [string]$SevenZip = 'E:\Codex\Programs\7zr.exe',
    [string]$ArchivePath,
    [string]$Destination,
    [string]$BuildRoot = 'E:\Codex\Temp\Unfolva-7zip-26.06'
)
$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
if (!$ArchivePath) { $ArchivePath = Join-Path $projectRoot 'third_party\7z2606-src.7z' }
if (!$Destination) { $Destination = Join-Path $projectRoot 'third_party\engine\7za.exe' }
if (Test-Path -LiteralPath $BuildRoot) { throw 'Use a new empty BuildRoot to preserve existing work.' }
New-Item -ItemType Directory -Force -Path $BuildRoot | Out-Null
& $SevenZip x $ArchivePath "-o$BuildRoot" -y
if ($LASTEXITCODE) { throw 'Source extraction failed' }
$env:PATH = $MingwBin + ';' + $env:PATH
$env:TEMP = 'E:\Codex\Temp'
$env:TMP = $env:TEMP
Push-Location (Join-Path $BuildRoot 'CPP\7zip\Bundles\Alone')
try {
    New-Item -ItemType Directory -Force -Path bideorin | Out-Null
    & (Join-Path $MingwBin 'mingw32-make.exe') -f makefile.gcc -j8 IS_X64=1 IS_MINGW=1 O=bideorin LDFLAGS_STATIC_2=-static | Tee-Object -FilePath (Join-Path $BuildRoot 'build.log')
    if ($LASTEXITCODE) { throw 'Native build failed' }
    $inventory = & '.\bideorin\7za.exe' i
    if ($inventory -match '\bRar\b') { throw 'Unexpected RAR codec in reduced build' }
    $inventory | Set-Content -LiteralPath (Join-Path $BuildRoot 'formats.txt')
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $Destination) | Out-Null
    Copy-Item -LiteralPath '.\bideorin\7za.exe' -Destination $Destination
} finally { Pop-Location }
