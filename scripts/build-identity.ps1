param(
    [string]$SdkBin = 'E:\Codex\Programs\Shijing-MSIX-Tools\10.0.28000.2705\bin\10.0.28000.0\x64',
    [string]$CertificateThumbprint,
    [string]$TimestampUrl,
    [ValidateSet('Trusted','Personal')][string]$Kind = 'Trusted',
    [string]$OutputPath
)
$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
$env:TEMP = 'E:\Codex\Temp'; $env:TMP = $env:TEMP
if ($Kind -eq 'Personal' -and $CertificateThumbprint) { throw 'The personal identity package must remain unsigned.' }
if (!$OutputPath) { $OutputPath = Join-Path $projectRoot $(if($Kind -eq 'Personal'){'artifacts\Unfolva.Shell.personal-menu-host-1.0.0.8.msix'}else{'artifacts\Unfolva.Shell.identity.msix'}) }
if (Test-Path -LiteralPath $OutputPath) { throw 'Choose a fresh OutputPath; an existing signed package must not be replaced silently.' }
$makeappx = Join-Path $SdkBin 'makeappx.exe'
if (!(Test-Path -LiteralPath $makeappx)) { throw 'Windows SDK MakeAppx is required. Supply its existing E: installation.' }
$manifestDirectory=Join-Path $projectRoot $(if($Kind -eq 'Personal'){'installer\identity-personal'}else{'installer\identity'})
# Sparse identity references binaries/assets in ExternalLocation. /nv skips those
# in-package file-existence semantics; MakeAppx still validates manifest schema.
& $makeappx pack /d $manifestDirectory /p $OutputPath /nv
if ($LASTEXITCODE) { throw 'Identity package build failed.' }
if ($CertificateThumbprint) {
    $thumbprint = $CertificateThumbprint.Replace(' ', '')
    if ($thumbprint -notmatch '^[0-9A-Fa-f]{40}$') { throw 'Invalid certificate thumbprint.' }
    $certificate = Get-Item -LiteralPath "Cert:\CurrentUser\My\$thumbprint"
    if ($certificate.Subject -ne 'CN=IDEORIN') { throw 'Certificate subject must match AppxManifest Publisher and the application manifest.' }
    if (!$certificate.HasPrivateKey) { throw 'Certificate private key is unavailable.' }
    $arguments = @('sign','/fd','SHA256','/sha1',$thumbprint)
    if ($TimestampUrl) { $arguments += @('/tr',$TimestampUrl,'/td','SHA256') }
    $arguments += $OutputPath
    & (Join-Path $SdkBin 'signtool.exe') @arguments
    if ($LASTEXITCODE) { throw 'Signing failed.' }
    & (Join-Path $SdkBin 'signtool.exe') verify /pa /v $OutputPath
    if ($LASTEXITCODE) { throw 'Signature trust verification failed. Do not release this package.' }
} else { Write-Warning 'Unsigned identity package: build artifact only; Windows 11 menu registration is not verified or enabled.' }
Get-FileHash -LiteralPath $OutputPath -Algorithm SHA256
