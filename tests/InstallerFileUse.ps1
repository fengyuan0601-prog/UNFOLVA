# SPDX-License-Identifier: MIT
# Read-only production diagnostics, plus isolated file-lock and process fixtures.
param([string]$Report,[string]$InstalledDirectory)
$ErrorActionPreference='Stop'
$env:TEMP='E:\Codex\Temp';$env:TMP=$env:TEMP
$source=Join-Path (Split-Path -Parent $PSScriptRoot) 'installer\InstallerSupport.ps1'
$tokens=$null;$parseErrors=$null
$ast=[Management.Automation.Language.Parser]::ParseFile($source,[ref]$tokens,[ref]$parseErrors)
if($parseErrors.Count){throw ($parseErrors|Out-String)}
foreach($name in @('EqualPath','ExplorerShellUsers','FileUseMessage','CheckTree')){
 $node=$ast.Find({param($candidate) $candidate -is [Management.Automation.Language.FunctionDefinitionAst] -and $candidate.Name -eq $name},$true)
 if(!$node){throw "Missing production function: $name"}
 . ([scriptblock]::Create($node.Extent.Text))
}
$fixture=Join-Path $env:TEMP ('Unfolva-FileUse-'+[guid]::NewGuid().ToString('N'))
$install=Join-Path $fixture 'Install';[IO.Directory]::CreateDirectory($install)|Out-Null
$shell=Join-Path $install 'Unfolva.Shell.dll';[IO.File]::WriteAllText($shell,'Isolated file-lock fixture; not an executable.')
$originalHash=(Get-FileHash -LiteralPath $shell).Hash
$rows=[Collections.Generic.List[object]]::new()
function Check([string]$name,[bool]$pass){$rows.Add([pscustomobject]@{name=$name;passed=$pass});if(!$pass){throw $name}}
function HasRecovery([string]$text){return $text.Contains('Windows 资源管理器仍在使用') -and $text.Contains('任务管理器') -and $text.Contains('短暂刷新') -and $text.Contains('未结束任何进程')}
function FakeProcess([int]$id,[string]$image,[string]$module){
 $p=[pscustomobject]@{Id=$id;MainModule=[pscustomobject]@{FileName=$image};Modules=@([pscustomobject]@{FileName=$module});Disposed=$false}
 $p|Add-Member -MemberType ScriptMethod -Name Dispose -Value {$this.Disposed=$true}
 return $p
}
$windowsExplorer=Join-Path ([Environment]::GetFolderPath('Windows')) 'explorer.exe'
$script:processes=@();$script:queryError=$false;$script:queries=0
function Get-Process {param($Name,$ErrorAction) $script:queries++;if($script:queryError){throw 'Synthetic process query denied'};$script:processes}
Check 'No Explorer holder retains the original generic failure' (!(HasRecovery (FileUseMessage $shell)))
$script:processes=@(FakeProcess 101 $windowsExplorer $shell)
Check 'Exact Windows Explorer and exact module offer the recovery instructions' ((HasRecovery (FileUseMessage $shell)) -and $script:processes[0].Disposed)
$script:processes=@(FakeProcess 102 (Join-Path $fixture 'explorer.exe') $shell)
Check 'An unrelated executable named explorer is not classified as Windows Explorer' (!(HasRecovery (FileUseMessage $shell)))
$script:processes=@(FakeProcess 103 $windowsExplorer (Join-Path $fixture 'Unfolva.Shell.dll'))
Check 'A same-named component in another directory is not matched' (!(HasRecovery (FileUseMessage $shell)))
$beforeQueries=$script:queries
Check 'An unrelated locked application file never receives the Explorer advice' (!(HasRecovery (FileUseMessage (Join-Path $install 'Ideorin.Archiver.dll'))) -and $beforeQueries -eq $script:queries)
$script:queryError=$true
Check 'A process-query error leaves the generic failure intact' (!(HasRecovery (FileUseMessage $shell)))
$script:queryError=$false
$unreadable=FakeProcess 104 $windowsExplorer $shell
$unreadable.PSObject.Properties.Remove('MainModule')
$unreadable|Add-Member -MemberType ScriptProperty -Name MainModule -Value {throw 'Synthetic process exited or access denied'}
$script:processes=@($unreadable)
Check 'An inaccessible or exited process is tolerated and disposed' (!(HasRecovery (FileUseMessage $shell)) -and $unreadable.Disposed)
$script:processes=@((FakeProcess 105 $windowsExplorer $shell),(FakeProcess 106 $windowsExplorer $shell))
Check 'Multiple exact Explorer holders are identified without modifying them' ((FileUseMessage $shell).Contains('105, 106'))
$held=[IO.File]::Open($shell,[IO.FileMode]::Open,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None)
try {
 $message='';try{CheckTree}catch{$message=$_.Exception.Message}
 Check 'The production file precheck stops on a real file lock and emits the diagnosed recovery' (HasRecovery $message)
} finally {$held.Dispose()}
Check 'The blocked precheck preserved the exact file bytes' ((Get-FileHash -LiteralPath $shell).Hash -eq $originalHash)
$script:processes=@()
$held=[IO.File]::Open($shell,[IO.FileMode]::Open,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None)
try {
 $message='';try{CheckTree}catch{$message=$_.Exception.Message}
 Check 'A real lock without a verified Explorer holder stays generic' ($message.Contains('文件正被使用或不可写') -and !(HasRecovery $message))
} finally {$held.Dispose()}
CheckTree
Check 'Precheck resumes when the file is released, without a cleanup task' ((Get-FileHash -LiteralPath $shell).Hash -eq $originalHash)
$switch=$ast.Find({param($candidate) $candidate -is [Management.Automation.Language.SwitchStatementAst]},$true)
foreach($action in @('PreflightInstall','PrepareUpgrade','RollbackUpgrade','PreflightRemove')){
 $body=@($switch.Clauses|Where-Object{$_.Item1.Value -eq $action})[0].Item2
 Check "$action retains the shared non-mutating file precheck" ([bool]$body.Find({param($n) $n -is [Management.Automation.Language.CommandAst] -and $n.GetCommandName() -eq 'CheckTree'},$true))
}
Remove-Item Function:\Get-Process
$native=$null
if($InstalledDirectory){
 $install=[IO.Path]::GetFullPath($InstalledDirectory).TrimEnd('\')
 $path=Join-Path $install 'Unfolva.Shell.dll';$hash=(Get-FileHash -LiteralPath $path).Hash
 $holders=@(ExplorerShellUsers $path);$message=FileUseMessage $path
 $processSnapshot=@(Get-Process -Name explorer -ErrorAction SilentlyContinue|ForEach-Object {try{[pscustomobject]@{pid=$_.Id;image=$_.MainModule.FileName}}finally{$_.Dispose()}})
 $native=[ordered]@{path=$path;sha256=$hash;explorerPids=$holders;explorerProcessSnapshot=$processSnapshot;message=$message;readOnly=$true}
 Check 'Actual installed module diagnosis leaves its bytes unchanged' ((Get-FileHash -LiteralPath $path).Hash -eq $hash)
 Check 'Actual Explorer detection and displayed guidance agree' ((HasRecovery $message) -eq ($holders.Count -gt 0))
}
$result=[ordered]@{recordedAt=(Get-Date).ToString('o');passed=$true;scope='Production functions with isolated locks/process fixtures, plus optional real read-only module lookup; no registry/package/process mutations';sourceSha256=(Get-FileHash -LiteralPath $source).Hash;fixture=$fixture;native=$native;results=@($rows)}
if($Report){$result|ConvertTo-Json -Depth 6|Set-Content -LiteralPath $Report -Encoding UTF8}
$result|ConvertTo-Json -Depth 6
