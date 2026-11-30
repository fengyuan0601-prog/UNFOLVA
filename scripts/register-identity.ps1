param(
    [Parameter(Mandatory=$true)][ValidateSet('Install','Remove','Status')][string]$Action,
    [Parameter(Mandatory=$true)][string]$InstallDirectory
)
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
$env:TEMP = 'E:\Codex\Temp'; $env:TMP = $env:TEMP
$name = 'IDEORIN.Unfolva.Shell'
$install = [IO.Path]::GetFullPath($InstallDirectory).TrimEnd('\')
$packages = @(Get-AppxPackage -Name $name -ErrorAction Stop)
if ($Action -eq 'Status') {
    if ($packages.Count -eq 0) { Write-Output '尚未安装 Windows 11 新菜单身份包。启用需要可信数字签名。' }
    else { $packages | Select-Object Name,Version,PackageFullName,IsDevelopmentMode,SignatureKind | Format-List | Out-String | Write-Output }
    exit 0
}
if ($Action -eq 'Remove') {
    # Remove only this product's identity, and only for the registered owning install.
    $owner = Get-ItemPropertyValue -LiteralPath 'HKCU:\Software\IDEORIN\Unfolva' -Name 'IdentityOwner' -ErrorAction SilentlyContinue
    if ($owner -and $owner.Equals($install,[StringComparison]::OrdinalIgnoreCase)) {
        foreach ($package in $packages) { Remove-AppxPackage -Package $package.PackageFullName -ErrorAction Stop }
        Remove-ItemProperty -LiteralPath 'HKCU:\Software\IDEORIN\Unfolva' -Name 'IdentityOwner' -ErrorAction SilentlyContinue
    }
    exit 0
}
$packagePath = Join-Path $install 'Unfolva.Shell.identity.msix'
if (!(Test-Path -LiteralPath (Join-Path $install 'Ideorin.Archiver.exe'))) { throw 'Application executable is missing.' }
$signature = Get-AuthenticodeSignature -LiteralPath $packagePath
if ($signature.Status -ne 'Valid') { throw "Windows 11 integration requires a trusted signed package. Status: $($signature.Status). No trust settings were changed." }
if ($signature.SignerCertificate.Subject -ne 'CN=IDEORIN') { throw 'Unexpected identity package publisher.' }
Add-AppxPackage -Path $packagePath -ExternalLocation $install -ErrorAction Stop
if (!(Test-Path -LiteralPath 'HKCU:\Software\IDEORIN\Unfolva')) { New-Item -Path 'HKCU:\Software\IDEORIN\Unfolva' -Force | Out-Null }
Set-ItemProperty -LiteralPath 'HKCU:\Software\IDEORIN\Unfolva' -Name 'IdentityOwner' -Value $install
Get-AppxPackage -Name $name | Select-Object Name,Version,PackageFullName,SignatureKind
