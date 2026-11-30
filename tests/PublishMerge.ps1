# SPDX-License-Identifier: MIT
param([string]$WorkRoot='E:\Codex\Temp',[string]$ReportFile)
$ErrorActionPreference='Stop'
$merge=Join-Path (Split-Path -Parent $PSScriptRoot) 'scripts\merge-publish.ps1'
$root=Join-Path ([IO.Path]::GetFullPath($WorkRoot)) ('Unfolva-MergeTests-'+[guid]::NewGuid().ToString('N'))
if(![IO.Path]::GetPathRoot($root).Equals('E:\',[StringComparison]::OrdinalIgnoreCase)){throw 'Tests must stay on E:.'}
New-Item -ItemType Directory -Path $root|Out-Null
$results=[Collections.Generic.List[object]]::new()
function WriteText([string]$Path,[string]$Text){New-Item -ItemType Directory -Path (Split-Path -Parent $Path) -Force|Out-Null;[IO.File]::WriteAllText($Path,$Text)}
function Fixture([string]$Name){
    $area=Join-Path $root $Name;$app=Join-Path $area 'app';$worker=Join-Path $area 'worker';$output=Join-Path $area 'output'
    foreach($pair in @(@($app,'Ideorin.Archiver'),@($worker,'Ideorin.Archiver.Worker'))){
        $directory=$pair[0];$id=$pair[1]
        foreach($suffix in @('.exe','.dll')){WriteText (Join-Path $directory ($id+$suffix)) ($id+$suffix)}
        WriteText (Join-Path $directory 'Shared.dll') 'shared'
        $deps=@{runtimeTarget=@{name='test/win-x64'};targets=@{'test/win-x64'=@{$id=@{runtime=@{($id+'.dll')=@{};'Shared.dll'=@{}}}}}}
        WriteText (Join-Path $directory ($id+'.deps.json')) ($deps|ConvertTo-Json -Depth 10)
        $frameworks=@(@{name='Microsoft.NETCore.App';version='10.0.13'})
        if($id -eq 'Ideorin.Archiver'){$frameworks+=@{name='Microsoft.WindowsDesktop.App';version='10.0.13'}}
        WriteText (Join-Path $directory ($id+'.runtimeconfig.json')) (@{runtimeOptions=@{frameworks=$frameworks}}|ConvertTo-Json -Depth 5)
    }
    return @{app=$app;worker=$worker;output=$output}
}
function Run($Fixture,[string]$Report){& $merge -AppDirectory $Fixture.app -WorkerDirectory $Fixture.worker -OutputDirectory $Fixture.output -ReportFile $Report|Out-Null}
function Rejected($Fixture,[string]$Pattern,[string]$Report){
    $rejected=$false
    try{Run $Fixture $Report}catch{if($_.Exception.Message -notmatch $Pattern){throw};$rejected=$true}
    if(!$rejected){throw 'Invalid merge was accepted'}
    if(Test-Path -LiteralPath $Fixture.output){throw 'Preflight failure modified destination'}
}
function Case([string]$Name,[scriptblock]$Body){
    try{& $Body;$results.Add([pscustomobject]@{name=$Name;passed=$true});Write-Output "PASS $Name"}
    catch{$results.Add([pscustomobject]@{name=$Name;passed=$false;error=$_.Exception.Message});Write-Output "FAIL $Name`: $($_.Exception.Message)"}
}
Case 'Worker-only dependency and localized resource survive shared publish merge' {
    $f=Fixture 'union';$path=Join-Path $f.worker 'Ideorin.Archiver.Worker.deps.json';$deps=Get-Content $path -Raw|ConvertFrom-Json -AsHashtable
    $library=$deps.targets['test/win-x64']['Ideorin.Archiver.Worker'];$library.runtime['WorkerOnly.dll']=@{};$library.resources=@{'lib/net10.0/fr/WorkerOnly.resources.dll'=@{locale='fr'}}
    WriteText $path ($deps|ConvertTo-Json -Depth 10);WriteText (Join-Path $f.worker 'WorkerOnly.dll') 'worker-only';WriteText (Join-Path $f.worker 'fr\WorkerOnly.resources.dll') 'resource'
    Run $f (Join-Path $f.output 'docs\merge.json')
    foreach($name in @('WorkerOnly.dll','fr\WorkerOnly.resources.dll','Ideorin.Archiver.Worker.exe','Ideorin.Archiver.exe','Shared.dll')){if(!(Test-Path -LiteralPath (Join-Path $f.output $name))){throw "Lost $name"}}
    if([IO.File]::ReadAllText((Join-Path $f.output 'WorkerOnly.dll')) -ne 'worker-only'){throw 'Worker dependency bytes changed'}
}
Case 'Different common dependencies fail before output creation' {$f=Fixture 'conflict';WriteText (Join-Path $f.worker 'Shared.dll') 'different';Rejected $f 'Different publish files' ''}
Case 'Missing Worker dependency fails before output creation' {$f=Fixture 'missing';Remove-Item -LiteralPath (Join-Path $f.worker 'Shared.dll');Rejected $f 'Worker stage dependency missing' ''}
Case 'Unrecognized WindowsBase conflict is not silently preferred' {$f=Fixture 'fake-wpf';WriteText (Join-Path $f.app 'WindowsBase.dll') 'app';WriteText (Join-Path $f.worker 'WindowsBase.dll') 'worker';Rejected $f 'Different publish files' ''}
Case 'File-directory collision fails before copying' {$f=Fixture 'parent-collision';WriteText (Join-Path $f.app 'component') 'file';WriteText (Join-Path $f.worker 'component\plugin.dll') 'nested';Rejected $f 'file/directory path collision' ''}
Case 'Report cannot replace a planned output DLL' {$f=Fixture 'report-dll';Rejected $f 'report overlaps' (Join-Path $f.output 'Shared.dll')}
Case 'Report cannot replace an input file' {$f=Fixture 'report-input';$file=Join-Path $f.app 'Shared.dll';$before=(Get-FileHash $file).Hash;Rejected $f 'report must be a new file' $file;if((Get-FileHash $file).Hash -ne $before){throw 'Input overwritten'}}
Case 'Report parent cannot be a planned file' {$f=Fixture 'report-parent';Rejected $f 'report overlaps' (Join-Path $f.output 'Shared.dll\result.json')}
Case 'Report cannot use an alternate data stream' {$f=Fixture 'report-ads';Rejected $f 'invalid or reserved' (Join-Path $f.output 'Shared.dll:report')}
Case 'Report cannot use a trailing-dot path alias' {$f=Fixture 'report-dot';Rejected $f 'invalid or reserved' (Join-Path $f.output 'Shared.dll.')}
Case 'Report cannot use a trailing-space directory alias' {$f=Fixture 'report-space';Rejected $f 'invalid or reserved' (Join-Path $f.output 'docs \report.json')}
Case 'Report cannot use a Windows device name' {$f=Fixture 'report-device';Rejected $f 'invalid or reserved' (Join-Path $f.output 'docs\CON.json')}
Case 'Framework version mismatch is rejected' {$f=Fixture 'framework';$file=Join-Path $f.worker 'Ideorin.Archiver.Worker.runtimeconfig.json';$config=Get-Content $file -Raw|ConvertFrom-Json -AsHashtable;$config.runtimeOptions.frameworks[0].version='11.0.0';WriteText $file ($config|ConvertTo-Json -Depth 5);Rejected $f 'runtime frameworks do not match' ''}
Case 'Nested output cannot modify publish input' {$f=Fixture 'nested';$f.output=Join-Path $f.app 'output';Rejected $f 'separate, non-nested' ''}
Case 'Nonempty output is never overlaid' {
    $f=Fixture 'nonempty';WriteText (Join-Path $f.output 'keep.txt') 'keep';$rejected=$false
    try{Run $f ''}catch{if($_.Exception.Message -notmatch 'must be empty'){throw};$rejected=$true}
    if(!$rejected -or [IO.File]::ReadAllText((Join-Path $f.output 'keep.txt')) -ne 'keep' -or @(Get-ChildItem -LiteralPath $f.output -File).Count -ne 1){throw 'Existing output changed'}
}
$failures=@($results|Where-Object{!$_.passed}).Count
$report=[ordered]@{recordedAt=(Get-Date).ToString('o');root=$root;count=$results.Count;failures=$failures;passed=($failures -eq 0);scope='Isolated build-merge fixtures; no installed application or system integration changes';results=@($results)}
if($ReportFile){$report|ConvertTo-Json -Depth 6|Set-Content -LiteralPath $ReportFile -Encoding utf8}
if($failures){throw "$failures publish-merge regression(s) failed"}
$report|ConvertTo-Json -Depth 6
