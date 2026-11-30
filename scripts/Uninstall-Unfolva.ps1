# Start the installed uninstaller with E: temporary storage before the NSIS bootstrap runs.
param([switch]$Silent)
$ErrorActionPreference='Stop'
$uninstaller=Join-Path $PSScriptRoot 'Uninstall.exe'
if(!(Test-Path -LiteralPath $uninstaller)){throw 'Run this copy from the installed UNFOLVA directory.'}
$env:TEMP='E:\Codex\Temp';$env:TMP=$env:TEMP
New-Item -ItemType Directory -Force -Path $env:TEMP|Out-Null
if($Silent){$process=Start-Process -FilePath $uninstaller -ArgumentList '/S' -WindowStyle Hidden -Wait -PassThru}
else{$process=Start-Process -FilePath $uninstaller -WindowStyle Hidden -Wait -PassThru}
exit $process.ExitCode
