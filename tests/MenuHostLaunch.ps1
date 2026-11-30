# SPDX-License-Identifier: MIT
param([Parameter(Mandatory=$true)][string]$HostExecutable,[Parameter(Mandatory=$true)][string]$Report,[string]$MingwBin='E:\Codex\Programs\TIAVE-msys64-20261016\ucrt64\bin')
$ErrorActionPreference='Stop'
foreach($path in $HostExecutable,$Report){if(![IO.Path]::GetPathRoot([IO.Path]::GetFullPath($path)).Equals('E:\',[StringComparison]::OrdinalIgnoreCase)){throw 'Test files must stay on E:.'}}
$env:PATH=$MingwBin+';'+$env:PATH;$env:TEMP='E:\Codex\Temp';$env:TMP=$env:TEMP
$work=Join-Path $env:TEMP ('Unfolva menu host 中文 '+[guid]::NewGuid().ToString('N'))
$caller=Join-Path $work 'different caller'
New-Item -ItemType Directory -Path $caller|Out-Null
$hostPath=Join-Path $work 'Unfolva.MenuHost.exe'
Copy-Item -LiteralPath $HostExecutable -Destination $hostPath
$main=Join-Path $work 'Ideorin.Archiver.exe'
$compiled=Join-Path $env:TEMP ('Unfolva-MenuHost-Probe-'+[guid]::NewGuid().ToString('N')+'.exe')
& (Join-Path $MingwBin 'g++.exe') -O2 -std=c++17 -static -static-libgcc -static-libstdc++ -municode -mwindows '-Wl,--no-insert-timestamp' (Join-Path $PSScriptRoot 'MenuHostProbe.cpp') -o $compiled
if($LASTEXITCODE){throw 'Native test probe build failed.'}
Copy-Item -LiteralPath $compiled -Destination $main
Push-Location $caller
try{$process=Start-Process -FilePath $hostPath -WorkingDirectory $caller -WindowStyle Hidden -Wait -PassThru}finally{Pop-Location}
$marker=Join-Path $work 'host-launch-marker.txt'
$until=(Get-Date).AddSeconds(5)
while(!(Test-Path -LiteralPath $marker) -and (Get-Date) -lt $until){Start-Sleep -Milliseconds 100}
$text=if(Test-Path -LiteralPath $marker){[IO.File]::ReadAllText($marker,[Text.Encoding]::Unicode)}else{''}
$expected='"'+$main+'"'+"`n"+$work
$rows=@(
 [pscustomobject]@{name='Dedicated host exits successfully';passed=$process.ExitCode -eq 0}
 [pscustomobject]@{name='Correct neighbouring executable receives a quoted Unicode path and intended working directory';passed=$text -ceq $expected}
 [pscustomobject]@{name='Caller directory remains untouched';passed=!(Test-Path -LiteralPath (Join-Path $caller 'host-launch-marker.txt'))}
)
$result=[ordered]@{recordedAt=(Get-Date).ToString('o');scope='Native menu-identity host with a non-UI probe only; no package registration or default-app acceptance';passed=@($rows|Where-Object{!$_.passed}).Count -eq 0;hostSha256=(Get-FileHash -LiteralPath $HostExecutable).Hash;fixture=$work;results=$rows}
$result|ConvertTo-Json -Depth 5|Set-Content -LiteralPath $Report -Encoding utf8
$result|ConvertTo-Json -Depth 5
if(!$result.passed){exit 1}
