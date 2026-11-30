param([string]$ProjectRoot=(Split-Path -Parent $PSScriptRoot))
$ErrorActionPreference='Stop'
$env:TEMP='E:\Codex\Temp';$env:TMP=$env:TEMP
$root=Join-Path $env:TEMP ('Unfolva-Preflight-'+[guid]::NewGuid().ToString('N'));New-Item -ItemType Directory -Path $root|Out-Null
$helper=Join-Path $ProjectRoot 'installer\InstallerSupport.ps1';$results=[Collections.Generic.List[object]]::new()
function Check($name,$action,$path,$expected){
 $result=Join-Path $root ('result-'+$results.Count+'.txt');$state=Join-Path $root ('state-'+$results.Count+'.json')
 & "$env:WINDIR\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $helper -Action $action -InstallDirectory $path -StateFile $state -ResultFile $result -RequireDesktopRuntime 0 2>&1|Out-Null
 $code=$LASTEXITCODE;$message=[IO.File]::ReadAllText($result)
 $results.Add([pscustomobject]@{name=$name;passed=($code -eq $expected);exitCode=$code;message=$message})
 if($code -ne $expected){throw "Unexpected preflight result: $name $code $message"}
}
Check 'Reject volume root' PreflightInstall 'E:\' 1
$foreign=Join-Path $root 'foreign';New-Item -ItemType Directory -Path $foreign|Out-Null;[IO.File]::WriteAllText((Join-Path $foreign 'keep.txt'),'original')
Check 'Reject non-product nonempty directory' PreflightInstall $foreign 1
if([IO.File]::ReadAllText((Join-Path $foreign 'keep.txt')) -ne 'original'){throw 'Foreign data changed'}
Check 'Allow unused dedicated directory' PreflightInstall (Join-Path $root 'new') 0
$target=Join-Path $root 'junction-target';$link=Join-Path $root 'junction';New-Item -ItemType Directory -Path $target|Out-Null;New-Item -ItemType Junction -Path $link -Target $target|Out-Null
Check 'Reject reparse ancestor' PreflightInstall (Join-Path $link 'child') 1
$file=Join-Path $foreign 'keep.txt';$held=[IO.File]::Open($file,[IO.FileMode]::Open,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None)
try{Check 'Reject locked file without killing its owner' PreflightRemove $foreign 1}finally{$held.Dispose()}
Check 'Removal preflight resumes after lock closes' PreflightRemove $foreign 0
$report=@{runAt=[DateTimeOffset]::Now;environment=[Environment]::OSVersion.VersionString;scratch=$root;registryMutations=$false;results=$results}
$report|ConvertTo-Json -Depth 5|Set-Content -LiteralPath (Join-Path $ProjectRoot 'docs\test-results\installer-preflight.json') -Encoding UTF8
$results|Select-Object name,passed,exitCode
