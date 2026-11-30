param([Parameter(Mandatory=$true)][string]$PayloadDirectory,[string]$WorkerReport)
$ErrorActionPreference='Stop'
$projectRoot=Split-Path -Parent $PSScriptRoot
$payload=[IO.Path]::GetFullPath($PayloadDirectory)
& (Join-Path $PSScriptRoot 'verify-app-manifest.ps1') -Executable (Join-Path $payload 'Ideorin.Archiver.exe')
foreach($file in @('Ideorin.Archiver.exe','Ideorin.Archiver.Worker.exe','Archiver.Core.dll','SharpCompress.dll','Unfolva.Shell.dll','engine\7za.exe','docs\LICENSE-AUDIT.md','docs\RAR-ENGINE-ALTERNATIVES.md','docs\test-results\license-scan.json','licenses\MS-PL.txt','licenses\UnRAR-license.txt')) {
 if(!(Test-Path -LiteralPath (Join-Path $payload $file))){throw "Missing candidate component: $file"}
}
$build=Get-Content -LiteralPath (Join-Path $payload 'build-info.json') -Raw|ConvertFrom-Json
$runtimeBundled=Test-Path -LiteralPath (Join-Path $payload 'coreclr.dll')
if($runtimeBundled -ne ($build.deployment -eq 'SelfContained')){throw 'Runtime layout differs from build metadata'}
if($runtimeBundled){foreach($file in @('hostfxr.dll','hostpolicy.dll','PresentationFramework.dll','licenses\microsoft.netcore.app.runtime.win-x64-10.0.13\LICENSE.TXT')){if(!(Test-Path -LiteralPath (Join-Path $payload $file))){throw "Bundled runtime component or license missing: $file"}}}
if(Get-ChildItem -LiteralPath $payload -Filter 'Microsoft.UI*.dll'){throw 'Stale WinUI binary found'}
if(Test-Path -LiteralPath (Join-Path $payload 'Unfolva.Shell.personal.msix')){
 $transport=Get-Content -LiteralPath (Join-Path $payload 'integration\identity-transport.json') -Raw|ConvertFrom-Json
 if($transport.readOnlyProbe -ne $false -or $transport.helperSha256 -ne (Get-FileHash -LiteralPath (Join-Path $payload 'integration\Unfolva.IdentitySetup.exe')).Hash -or $transport.scriptFileSha256 -ne (Get-FileHash -LiteralPath (Join-Path $payload 'integration\register-personal-identity.ps1')).Hash -or $transport.packageSha256 -ne (Get-FileHash -LiteralPath (Join-Path $payload 'Unfolva.Shell.personal.msix')).Hash){throw 'Personal helper transport components differ.'}
 if(Test-Path -LiteralPath (Join-Path $payload 'integration\Unfolva.IdentityTransportProbe.exe')){throw 'Read-only native probe must not be shipped.'}
}
if(!$WorkerReport){$WorkerReport=Join-Path $projectRoot 'docs\test-results\mutation-smoke.json'}
$mutation=Get-Content -LiteralPath $WorkerReport -Raw|ConvertFrom-Json
if($mutation.failures -ne 0 -or $mutation.count -ne 64){throw 'Final worker checks failed or are incomplete'}
$storage=Get-Content -LiteralPath (Join-Path $projectRoot 'docs\test-results\app-storage.json') -Raw|ConvertFrom-Json
if(!$storage.passed){throw 'Settings storage validation failed'}
$security=Get-Content -LiteralPath (Join-Path $projectRoot 'docs\test-results\security-regression.json') -Raw|ConvertFrom-Json
if($security.coreSha256 -ne (Get-FileHash -LiteralPath (Join-Path $payload 'Archiver.Core.dll')).Hash){throw 'Security test Core differs from payload'}
foreach($binary in $mutation.binaries.PSObject.Properties){
 $actual=(Get-FileHash -LiteralPath (Join-Path $payload $binary.Name) -Algorithm SHA256).Hash
 if($actual -ne $binary.Value){throw "Final binary differs from tested worker: $($binary.Name)"}
}
$checks=foreach($pair in @(@('automated.json','results'),@('rar-patched.json','results'),@('extended.json','results'),@('security-regression.json','checks'),@('client-protocol.json','results'),@('shell-transport.json','results'))){
 $report=Get-Content -LiteralPath (Join-Path $projectRoot ('docs\test-results\'+$pair[0])) -Raw|ConvertFrom-Json
 $rows=@($report.($pair[1]))
 if(!$rows.Count -or @($rows|Where-Object{!$_.passed}).Count){throw "Failed or missing suite: $($pair[0])"}
 [ordered]@{report=$pair[0];passed=$rows.Count;failed=0}
}
$signatures=foreach($name in @('Ideorin.Archiver.exe','Ideorin.Archiver.Worker.exe','Unfolva.Shell.dll','Unfolva.Shell.identity.msix')){
 [ordered]@{file=$name;status=(Get-AuthenticodeSignature -LiteralPath (Join-Path $payload $name)).Status.ToString()}
}
$result=[ordered]@{version=$build.version;verifiedAt=(Get-Date).ToString('o');decision='automated-validation-only';formalReleaseAllowed=$false;payload=$payload;workerReport=[IO.Path]::GetFullPath($WorkerReport);testedWorkerHashesMatch=$true;runtimeBundled=$runtimeBundled;suites=$checks;signatures=$signatures;blockedGates=@('All-open-source licensing: active UnRAR restrictions and unresolved provenance','Trusted signing and clean Windows 10/11 acceptance','Final GUI, Explorer menu and scaling acceptance matrix')}
$result|ConvertTo-Json -Depth 8|Set-Content -LiteralPath (Join-Path $projectRoot 'docs\test-results\candidate-verification.json') -Encoding utf8
$result|ConvertTo-Json -Depth 8
