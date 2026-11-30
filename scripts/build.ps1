param(
    [string]$Dotnet = 'E:\Codex\Programs\UNFOLVA-dotnet-10.0.404\dotnet.exe',
    [string]$CacheRoot = 'E:\Codex\Cache',
    [string]$OutputDirectory,
    [string]$PersonalIdentityPackage,
    [string]$TrustedIdentityPackage,
    [ValidateSet('FrameworkDependent','SelfContained')][string]$Deployment = 'FrameworkDependent',
    [switch]$SkipTests
)
$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
if (!$PersonalIdentityPackage) { $PersonalIdentityPackage = Join-Path $projectRoot 'artifacts\Unfolva.Shell.personal-menu-host-1.0.0.8.msix' }
if (!$TrustedIdentityPackage) { $TrustedIdentityPackage = Join-Path $projectRoot 'artifacts\Unfolva.Shell.identity-win32-1.0.0.5.msix' }
function Assert-IdentityVersion([string]$Package,[string]$Manifest) {
    if (!(Test-Path -LiteralPath $Package)) { return }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zip=[IO.Compression.ZipFile]::OpenRead($Package)
    try {
        $entry=$zip.GetEntry('AppxManifest.xml');if(!$entry){throw 'Identity package manifest missing.'}
        $reader=[IO.StreamReader]::new($entry.Open())
        try {[xml]$actual=$reader.ReadToEnd()} finally {$reader.Dispose()}
        [xml]$expected=Get-Content -LiteralPath $Manifest -Raw
        foreach($field in @('Name','Publisher','Version')) {
            if($actual.Package.Identity.$field -cne $expected.Package.Identity.$field){throw "Stale identity package ($field): rebuild $Package from $Manifest."}
        }
        Add-Type -AssemblyName System.Xml.Linq
        if(![System.Xml.Linq.XNode]::DeepEquals([System.Xml.Linq.XDocument]::Parse($actual.OuterXml),[System.Xml.Linq.XDocument]::Parse($expected.OuterXml))){throw "Identity manifest content differs: rebuild $Package from $Manifest."}
    } finally {$zip.Dispose()}
}
Assert-IdentityVersion $PersonalIdentityPackage (Join-Path $projectRoot 'installer\identity-personal\AppxManifest.xml')
Assert-IdentityVersion $TrustedIdentityPackage (Join-Path $projectRoot 'installer\identity\AppxManifest.xml')
$env:DOTNET_ROOT = Split-Path -Parent $Dotnet
$env:DOTNET_CLI_HOME = 'E:\Codex\Home\dotnet'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'
$env:NUGET_PACKAGES = Join-Path $CacheRoot 'nuget'
$env:NUGET_HTTP_CACHE_PATH = Join-Path $CacheRoot 'nuget-http'
$env:TEMP = 'E:\Codex\Temp'
$env:TMP = $env:TEMP
New-Item -ItemType Directory -Force -Path $env:TEMP | Out-Null
if (!$OutputDirectory) { $OutputDirectory = Join-Path $projectRoot ('artifacts\build-' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '-' + $Deployment) }
$releasePath = [IO.Path]::GetFullPath($OutputDirectory)
if (![IO.Path]::GetPathRoot($releasePath).Equals('E:\',[StringComparison]::OrdinalIgnoreCase)) { throw 'This workspace builds only on E:.' }
if ((Test-Path -LiteralPath $releasePath) -and @(Get-ChildItem -LiteralPath $releasePath -Force).Count) { throw 'OutputDirectory must be empty. Stale binaries must never leak into a new package.' }
Push-Location $projectRoot
try {
    & $Dotnet restore Ideorin.Archiver.slnx --locked-mode
    if ($LASTEXITCODE) { throw 'Restore failed' }
    if (!$SkipTests) {
        & (Join-Path $PSScriptRoot 'test.ps1') -Dotnet $Dotnet
    }
    $selfContained = ($Deployment -eq 'SelfContained').ToString().ToLowerInvariant()
    $identityKind = if (Test-Path -LiteralPath $PersonalIdentityPackage) { 'Personal' } else { 'Trusted' }
    $publishWork=Join-Path $env:TEMP ('Unfolva-Publish-'+[guid]::NewGuid().ToString('N'))
    $appStage=Join-Path $publishWork 'app';$workerStage=Join-Path $publishWork 'worker'
    & $Dotnet publish src\Archiver.App\Archiver.App.csproj -c Release -r win-x64 --self-contained $selfContained -o $appStage -p:PublishTrimmed=false "-p:UnfolvaIdentityKind=$identityKind" --no-restore
    if ($LASTEXITCODE) { throw 'App publish failed' }
    & (Join-Path $PSScriptRoot 'verify-app-manifest.ps1') -Executable (Join-Path $appStage 'Ideorin.Archiver.exe')
    & $Dotnet publish src\Archiver.Worker\Archiver.Worker.csproj -c Release -r win-x64 --self-contained $selfContained -o $workerStage -p:PublishTrimmed=false --no-restore
    if ($LASTEXITCODE) { throw 'Worker publish failed' }
    & (Join-Path $PSScriptRoot 'merge-publish.ps1') -AppDirectory $appStage -WorkerDirectory $workerStage -OutputDirectory $releasePath -ReportFile (Join-Path $releasePath 'docs\publish-merge.json')
    New-Item -ItemType Directory -Force -Path (Join-Path $releasePath 'engine'),(Join-Path $releasePath 'licenses'),(Join-Path $releasePath 'third-party-source'),(Join-Path $releasePath 'integration') | Out-Null
    Copy-Item -LiteralPath 'third_party\engine\7za.exe' -Destination (Join-Path $releasePath 'engine\7za.exe')
    if (!(Test-Path -LiteralPath 'artifacts\Unfolva.Shell.dll')) { throw 'Build the native shell extension first.' }
    Copy-Item -LiteralPath 'artifacts\Unfolva.Shell.dll' -Destination $releasePath
    Copy-Item -LiteralPath 'LICENSE' -Destination $releasePath
    Copy-Item -Path 'third_party\licenses\*.txt' -Destination (Join-Path $releasePath 'licenses')
    foreach ($name in @('crt','headers','libgcc','libstdc++','libwinpthread','winpthreads')) {
        Copy-Item -LiteralPath (Join-Path 'third_party\licenses' $name) -Destination (Join-Path $releasePath 'licenses') -Recurse -Force
    }
    Copy-Item -Path 'third_party\*-src.7z','third_party\sharpcompress-0.50.12.zip' -Destination (Join-Path $releasePath 'third-party-source')
    Copy-Item -LiteralPath 'scripts\build-engine.ps1' -Destination (Join-Path $releasePath 'third-party-source')
    Copy-Item -LiteralPath 'third_party\SharpCompress\PATCHES.md' -Destination (Join-Path $releasePath 'third-party-source')
    Copy-Item -LiteralPath 'third_party\SharpCompress\unfolva-rar.patch','third_party\SharpCompress\patch-files.json' -Destination (Join-Path $releasePath 'third-party-source')
    Copy-Item -LiteralPath 'scripts\register-identity.ps1' -Destination (Join-Path $releasePath 'integration')
    if (Test-Path -LiteralPath $PersonalIdentityPackage) {
        & (Join-Path $PSScriptRoot 'build-menu-host.ps1')
        Copy-Item -LiteralPath (Join-Path $projectRoot 'artifacts\Unfolva.MenuHost.exe') -Destination $releasePath
        Copy-Item -LiteralPath $PersonalIdentityPackage -Destination (Join-Path $releasePath 'Unfolva.Shell.personal.msix')
        Copy-Item -LiteralPath 'scripts\register-personal-identity.ps1' -Destination (Join-Path $releasePath 'integration')
        Copy-Item -LiteralPath 'scripts\update-personal-identity.ps1' -Destination (Join-Path $releasePath 'integration')
        & (Join-Path $PSScriptRoot 'build-identity-helper.ps1') -PayloadDirectory $releasePath
    }
    if (Test-Path -LiteralPath $TrustedIdentityPackage) { Copy-Item -LiteralPath $TrustedIdentityPackage -Destination (Join-Path $releasePath 'Unfolva.Shell.identity.msix') }
    Copy-Item -LiteralPath 'docs\KNOWN-ISSUES.md','docs\FORMATS.md','docs\FORMAT-EXPANSION-R26.md','docs\GZIP-HEADER-FIX-20261101.md','docs\LICENSE-AUDIT.md','docs\SECURITY-AUDIT.md','THIRD-PARTY-NOTICES.md' -Destination $releasePath
    New-Item -ItemType Directory -Force -Path (Join-Path $releasePath 'docs\test-results') | Out-Null
    Copy-Item -LiteralPath 'README.md' -Destination $releasePath
    Copy-Item -LiteralPath 'AGENTS.md' -Destination $releasePath
    Copy-Item -Path 'docs\*.md' -Destination (Join-Path $releasePath 'docs')
    Copy-Item -LiteralPath 'docs\R26-validation' -Destination (Join-Path $releasePath 'docs') -Recurse
    Copy-Item -LiteralPath 'docs\R26-installer-fix1' -Destination (Join-Path $releasePath 'docs') -Recurse
    Copy-Item -LiteralPath 'docs\R26-acceptance-20261102' -Destination (Join-Path $releasePath 'docs') -Recurse
    New-Item -ItemType Directory -Force -Path (Join-Path $releasePath 'docs\history') | Out-Null
    Copy-Item -LiteralPath 'docs\history\r26-before-r27-20261102' -Destination (Join-Path $releasePath 'docs\history') -Recurse
    Copy-Item -Path 'docs\test-results\*.json','docs\test-results\*.txt' -Destination (Join-Path $releasePath 'docs\test-results')
    if ($Deployment -eq 'SelfContained') {
        foreach($runtimeLicense in @('microsoft.netcore.app.runtime.win-x64-10.0.15','microsoft.windowsdesktop.app.runtime.win-x64-10.0.15')) { Copy-Item -LiteralPath (Join-Path 'third_party\licenses' $runtimeLicense) -Destination (Join-Path $releasePath 'licenses') -Recurse }
    }
    Copy-Item -LiteralPath 'scripts\Start-Unfolva.ps1','scripts\Uninstall-Unfolva.ps1' -Destination $releasePath
    if ($Deployment -eq 'FrameworkDependent' -and (Test-Path -LiteralPath (Join-Path $releasePath 'coreclr.dll'))) { throw 'Framework-dependent payload accidentally includes runtime binaries.' }
    if (Get-ChildItem -LiteralPath $releasePath -Filter 'Microsoft.UI*.dll') { throw 'Removed WinUI files remain in this payload.' }
    @{ version='1.0.0'; edition='Personal'; revision='R29'; repairRevision='security-maintenance'; packagingRevision='r29-maintenance'; releaseChannel='personal-unsigned'; acceptance='Exact installer, source and runtime acceptance is recorded in the matching delivery report; see docs/PERSONAL-R29.md'; deployment=$Deployment; identityKind=$identityKind; builtAt=(Get-Date).ToString('o'); isFormalRelease=$false; publicDistributionApproved=$false } | ConvertTo-Json | Set-Content (Join-Path $releasePath 'build-info.json') -Encoding utf8
    Write-Output "Build complete: $releasePath"
} finally { Pop-Location }
