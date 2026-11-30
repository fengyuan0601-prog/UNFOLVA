$ErrorActionPreference = 'Stop'
$env:TEMP = 'E:\Codex\Temp'; $env:TMP = $env:TEMP
$runtime = 'E:\Codex\Programs\dotnet'
if (Test-Path -LiteralPath (Join-Path $runtime 'dotnet.exe')) {
    $env:DOTNET_ROOT = $runtime; $env:DOTNET_ROOT_X64 = $runtime
}
Start-Process -FilePath (Join-Path $PSScriptRoot 'Ideorin.Archiver.exe')
