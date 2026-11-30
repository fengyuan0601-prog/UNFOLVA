# SPDX-License-Identifier: MIT
# Executes the production Register switch, final outcome handling, and identity
# subprocess capture against isolated files and fake registry/package operations.
param([string]$Report)
$ErrorActionPreference='Stop'
$env:TEMP='E:\Codex\Temp';$env:TMP=$env:TEMP
$source=Join-Path (Split-Path -Parent $PSScriptRoot) 'installer\InstallerSupport.ps1'
$tokens=$null;$parseErrors=$null
$ast=[Management.Automation.Language.Parser]::ParseFile($source,[ref]$tokens,[ref]$parseErrors)
if($parseErrors.Count){throw ($parseErrors|Out-String)}
$definitions=@()
foreach($name in @('InvokePersonalIdentityStage','CompleteOptionalPersonalMenu','SavePendingMenuDiagnostic')){
 $node=$ast.Find({param($candidate) $candidate -is [Management.Automation.Language.FunctionDefinitionAst] -and $candidate.Name -eq $name},$true)
 if(!$node){throw "Missing production function: $name"};$definitions+=$node.Extent.Text
}
$productionTry=@($ast.EndBlock.Statements|Where-Object{$_ -is [Management.Automation.Language.TryStatementAst]})[-1].Extent.Text
$fixture=Join-Path $env:TEMP ('Unfolva-OptionalMenuOutcome-'+[guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($fixture)|Out-Null
$harnessPath=Join-Path $fixture 'production-register-harness.ps1'
$harness=@'
param([string]$InstallDirectory)
$ErrorActionPreference='Stop'
$env:TEMP='E:\Codex\Temp';$env:TMP=$env:TEMP
$install=$InstallDirectory;$Action='Register'
$scenario=Get-Content -LiteralPath (Join-Path $install 'integration\scenario.json') -Raw|ConvertFrom-Json
$Menu=[int]$scenario.menu;$OpenWith=[int]$scenario.openWith;$Modern=[int]$scenario.modern
$StateFile=Join-Path $install 'absent-state.json';$ResultFile=Join-Path $install 'result.txt'
$base='synthetic-base';$app='synthetic-app';$prog='synthetic-prog';$cap='synthetic-cap';$cls='synthetic-cls';$menus=@('synthetic-menu')
$modernMenuPending=$null;$installerDiagnosticRoot=Join-Path $install 'logs'
$hive=[pscustomobject]@{};$hive|Add-Member ScriptMethod Dispose {}
function Owned($path){return $false}
function Available($path){if($scenario.normalFailure){throw 'Synthetic ordinary ownership conflict'}}
function Put($path,$name,$value){if($scenario.normalFailure){throw 'Synthetic ordinary registration write failure'};[IO.File]::AppendAllText((Join-Path $install 'ordinary-writes.txt'),($name+[Environment]::NewLine))}
function NotifyShellAssociations{if($scenario.notifyFailure){throw 'Synthetic notification failure'};[IO.File]::WriteAllText((Join-Path $install 'shell-notified.txt'),'notified')}
function SyncPersonalClassicMenus{} # Production sync has its own isolated ownership/binding cases.
'@
[IO.File]::WriteAllText($harnessPath,($harness+[Environment]::NewLine+($definitions -join [Environment]::NewLine)+[Environment]::NewLine+$productionTry),[Text.UTF8Encoding]::new($true))
$identityFixture=@'
param([string]$Action,[string]$InstallDirectory)
$ErrorActionPreference='Stop'
[Console]::OutputEncoding=[Text.UTF8Encoding]::new($false)
$scenario=Get-Content -LiteralPath (Join-Path $PSScriptRoot 'scenario.json') -Raw|ConvertFrom-Json
$trace=Join-Path $PSScriptRoot 'calls.txt'
$previous=if(Test-Path -LiteralPath $trace){[IO.File]::ReadAllLines($trace)}else{@()}
[IO.File]::AppendAllText($trace,($Action+[Environment]::NewLine))
if($Action -eq 'PrepareInstall'){
 if($previous -contains 'Install' -and $scenario.afterPrepareFailure){[Console]::Error.WriteLine('Synthetic changed ownership or missing required input');exit 1}
 if($previous -contains 'Install' -and $scenario.afterPrepareUnknown){Write-Output 'Unknown post-attempt preparation status';exit 0}
 if($scenario.prepareFailure){[Console]::Error.WriteLine('Synthetic preparation ownership or file failure');exit 1}
 if($scenario.alreadyRegistered){Write-Output '当前安装目录已启用个人版新菜单（1.0.0.7）。请在资源管理器中检查实际操作。';exit 0}
 if($scenario.prepareWarning){[Console]::Error.WriteLine('检查提示：这是一条独立的诊断警告。')}
 if($scenario.customPrepareOutput){Write-Output ([string]$scenario.prepareOutput);exit 0}
 Write-Output 'UNFOLVA_IDENTITY_INSTALL_REQUIRED';exit 0
}
if($Action -eq 'Install'){
 if($scenario.deploymentFailure){[Console]::Error.WriteLine([string]$scenario.failureDetail);exit 1}
 Write-Output 'Synthetic registration complete';exit 0
}
exit 9
'@
$rows=[Collections.Generic.List[object]]::new()
function RunCase([string]$label,[hashtable]$scenario,[int]$expectedExit,[int]$expectedCalls,[bool]$expectPending){
 $directory=Join-Path $fixture ('case-'+$rows.Count)
 [IO.Directory]::CreateDirectory((Join-Path $directory 'integration'))|Out-Null
 $defaults=@{menu=0;openWith=0;modern=1;prepareFailure=$false;afterPrepareFailure=$false;alreadyRegistered=$false;deploymentFailure=$false;normalFailure=$false;notifyFailure=$false;failureDetail='Synthetic deployment not completed'}
 foreach($key in $scenario.Keys){$defaults[$key]=$scenario[$key]}
 [IO.File]::WriteAllText((Join-Path $directory 'integration\scenario.json'),($defaults|ConvertTo-Json),[Text.UTF8Encoding]::new($true))
 [IO.File]::WriteAllText((Join-Path $directory 'integration\register-personal-identity.ps1'),$identityFixture,[Text.UTF8Encoding]::new($true))
 [IO.File]::WriteAllText((Join-Path $directory 'Unfolva.Shell.personal.msix'),'Synthetic package sentinel; never deployed.')
 [IO.File]::WriteAllText((Join-Path $directory 'main-file-sentinel.txt'),'Keep installed main files.')
 $packageBefore=(Get-FileHash -LiteralPath (Join-Path $directory 'Unfolva.Shell.personal.msix')).Hash
 $mainBefore=(Get-FileHash -LiteralPath (Join-Path $directory 'main-file-sentinel.txt')).Hash
 $previousPreference=$ErrorActionPreference
 try{$ErrorActionPreference='Continue'; & "$env:WINDIR\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $harnessPath -InstallDirectory $directory > (Join-Path $directory 'host-output.txt') 2>&1;$code=$LASTEXITCODE}finally{$ErrorActionPreference=$previousPreference}
 $result=[IO.File]::ReadAllText((Join-Path $directory 'result.txt'))
 $trace=Join-Path $directory 'integration\calls.txt';$calls=@();if(Test-Path -LiteralPath $trace){$calls=@([IO.File]::ReadAllLines($trace))}
 $diagnostics=@(Get-ChildItem -LiteralPath (Join-Path $directory 'logs') -Filter '*.json' -Recurse -ErrorAction SilentlyContinue)
 $passed=$code -eq $expectedExit -and $calls.Count -eq $expectedCalls
 if($expectPending){
  $passed=$passed -and $result.StartsWith("MODERN_MENU_PENDING`r`n") -and $diagnostics.Count -eq 1 -and (Test-Path -LiteralPath (Join-Path $directory 'shell-notified.txt'))
  if($diagnostics.Count -eq 1){$record=Get-Content -LiteralPath $diagnostics[0].FullName -Raw|ConvertFrom-Json;$passed=$passed -and $record.status -eq 'MODERN_MENU_PENDING' -and $record.exitCode -eq 2 -and $record.ordinaryIntegrationCompleted -eq $true -and $record.modernMenuAccepted -eq $false -and $record.detail.Contains($defaults.failureDetail) -and $result.Contains($diagnostics[0].FullName)}
 }else{$passed=$passed -and !$result.StartsWith('MODERN_MENU_PENDING') -and $diagnostics.Count -eq 0;if($expectedExit -eq 0){$passed=$passed -and $result -eq 'OK'}}
 $passed=$passed -and $packageBefore -eq (Get-FileHash -LiteralPath (Join-Path $directory 'Unfolva.Shell.personal.msix')).Hash -and $mainBefore -eq (Get-FileHash -LiteralPath (Join-Path $directory 'main-file-sentinel.txt')).Hash
 $rows.Add([pscustomobject]@{name=$label;passed=$passed;exitCode=$code;identityCalls=$calls;pendingDiagnosticCount=$diagnostics.Count;result=$result;fixture=$directory})
 if(!$passed){throw ('Failed outcome case: '+$label+'; exit='+$code+'; calls='+($calls -join ',')+'; result='+$result)}
}
RunCase 'Already verified identity completes without another elevation attempt' @{alreadyRegistered=$true} 0 1 $false
RunCase 'All selected components complete normally' @{} 0 2 $false
RunCase 'Cancelled final elevation preserves files and reports persistent pending result' @{deploymentFailure=$true;failureDetail='Synthetic UAC cancelled'} 2 3 $true
RunCase 'Final deployment error is pending only while preparation still validates' @{deploymentFailure=$true;failureDetail='Synthetic AppX deployment error'} 2 3 $true
RunCase 'Prepare marker plus stderr warning still performs the requested install' @{prepareWarning=$true} 0 2 $false
RunCase 'Prepare warning cannot hide cancellation and UTF8 error diagnostics remain readable' @{prepareWarning=$true;deploymentFailure=$true;failureDetail='管理员确认已取消，菜单仍待启用。'} 2 3 $true
RunCase 'Unknown successful preparation output is rejected instead of claiming registration' @{customPrepareOutput=$true;prepareOutput='Unexpected output'} 1 1 $false
RunCase 'Empty successful preparation output is rejected instead of claiming registration' @{customPrepareOutput=$true;prepareOutput=''} 1 1 $false
RunCase 'Initial identity ownership or required-file check remains fatal' @{prepareFailure=$true} 1 1 $false
RunCase 'Ownership or inputs changed during the attempt remain fatal' @{deploymentFailure=$true;afterPrepareFailure=$true} 1 3 $false
RunCase 'Unknown post-attempt preparation output stays fatal instead of becoming pending' @{deploymentFailure=$true;afterPrepareUnknown=$true} 1 3 $false
RunCase 'Ordinary metadata write failure never reaches optional identity step' @{normalFailure=$true} 1 0 $false
RunCase 'Ordinary candidate ownership failure never reaches optional identity step' @{normalFailure=$true;openWith=1} 1 0 $false
RunCase 'Ordinary traditional-menu ownership failure never reaches optional identity step' @{normalFailure=$true;menu=1} 1 0 $false
RunCase 'No modern menu selected is normal success with no identity invocation' @{modern=0} 0 0 $false
RunCase 'Ordinary completion notification failure is not mislabeled as optional pending' @{deploymentFailure=$true;notifyFailure=$true} 1 3 $false
$reportObject=[ordered]@{recordedAt=(Get-Date).ToString('o');passed=$true;scope='Actual production Register and result handling under Windows PowerShell 5.1 with isolated fake registry/package endpoints; no real integration changes, UAC, installation or GUI';sourceSha256=(Get-FileHash -LiteralPath $source).Hash;fixture=$fixture;results=@($rows)}
if($Report){$reportObject|ConvertTo-Json -Depth 7|Set-Content -LiteralPath $Report -Encoding UTF8}
$reportObject|ConvertTo-Json -Depth 7
