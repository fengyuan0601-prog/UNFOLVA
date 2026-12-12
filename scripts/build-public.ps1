param([string]$Work,[string]$Vendor,[string]$Dotnet,[string]$MingwBin,[string]$Nsis)
$ErrorActionPreference='Stop'
$root=Split-Path $PSScriptRoot -Parent
$env:PATH="$MingwBin;$env:PATH"
$env:TEMP=$env:TMP=$Work
$env:DOTNET_CLI_HOME=$Work
$payload=Join-Path $Work ('payload-'+[guid]::NewGuid().ToString('N'))
$licenses=Join-Path $payload 'licenses'
$engine=Join-Path $payload 'engine'
$source=Join-Path $payload 'source'
$bridge=Join-Path $source 'ArchiveBridge'
New-Item -ItemType Directory -Force $licenses,$engine,$bridge | Out-Null
$expected=@{
    '7z.dll'='500DB9EB17F3C21B729BA41DD02ECFE1823DA05028C7E4BA129084CC74CC364E'
    '7z.exe'='DC0493429FE28136FCB177A0E77C9875CBB3B0BFF5F2F8EEBA4DF302E98CEF76'
    '7z2606-src.7z'='E0364D39E8208557D939472C9A12D02ED1C12F45CA402E3B408BCAA63B36DD93'
}
foreach ($file in $expected.Keys) {
    if ((Get-FileHash -LiteralPath "$Vendor\$file").Hash -ne $expected[$file]) { throw "Unexpected upstream checksum: $file" }
}
# One list of archive extensions, ArchiveFormats.Extensions, serves the application, the Explorer menu and the uninstaller.
$formats=Get-Content -LiteralPath "$root\src\Archiver.Core\ArchiveFormats.cs" -Raw
if ($formats -notmatch "string\[\] Extensions = \[([^\]]+)\]") { throw "Could not read the archive extensions" }
$extensions=@([regex]::Matches($Matches[1],"""(\.[a-z0-9]+)""") | ForEach-Object { $_.Groups[1].Value })
if ($extensions.Count -lt 10) { throw "Unexpected archive extension list" }
$generated=Join-Path $Work "generated"
New-Item -ItemType Directory -Force $generated | Out-Null
"static const wchar_t* const archiveExtensions[] = {" + (($extensions | ForEach-Object { "L`"$_`"" }) -join ",") + "};" | Set-Content -LiteralPath "$generated\ArchiveExtensions.h" -Encoding ascii
$extensions | ForEach-Object { "  DeleteRegValue HKCU `"Software\Classes\$_\OpenWithProgids`" `"Unfolva.Public.Archive`"" } | Set-Content -LiteralPath "$Work\open-with-extensions.nsh" -Encoding ascii
# Earlier builds with other settings can leave intermediates that publish reuses as up to date.
# Start every release build from clean project outputs so identical sources give identical files.
foreach ($project in 'Archiver.Core','Archiver.Worker','Archiver.App') {
    foreach ($output in 'bin','obj') {
        $path = Join-Path "$root\src\$project" $output
        if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path -Recurse -Force }
    }
}
foreach ($project in 'Archiver.Worker','Archiver.App') {
    & $Dotnet publish "$root\src\$project" -c Release -o $payload --self-contained false --disable-build-servers -p:UseSharedCompilation=false -p:RestoreLockedMode=true -p:ArchiveBrowserCandidate=false -p:DebugType=none -p:DebugSymbols=false
    if ($LASTEXITCODE) { throw "Could not publish $project" }
}
& "$root\src\Archiver.SevenZip\build-bridge.ps1" -SourceRoot "$Vendor\7zip-source" -MingwBin $MingwBin -Output "$payload\ArchiveBridge.dll"
& "$MingwBin\g++.exe" -shared -O2 -std=c++17 -s -static -static-libgcc -static-libstdc++ -municode "-Wl,--no-insert-timestamp" "-Wl,--disable-auto-image-base" "-ffile-prefix-map=$root=src" "-I$generated" "$root\src\Archiver.Shell\ShellCommand.cpp" -o "$payload\Unfolva.Public.Shell.dll" -lole32 -lshlwapi -luuid -lshell32 -ladvapi32
if ($LASTEXITCODE) { throw 'Could not compile the Explorer menu' }
# Sparse identity package for the Windows 11 context menu. It must match the hash the application checks before registering it.
$integration=Join-Path $payload 'integration'
New-Item -ItemType Directory -Force $integration | Out-Null
$identityHash=& "$PSScriptRoot\build-identity.ps1" -Manifest "$root\installer\identity\AppxManifest.xml" -Output "$integration\Unfolva.Public.Identity.msix"
$menuSource=Get-Content -LiteralPath "$root\src\Archiver.App\Win11Menu.cs" -Raw
if ($menuSource -notmatch 'PackageSha256 = "([0-9A-F]{64})"' -or $Matches[1] -ne $identityHash) { throw "Identity package hash $identityHash does not match Win11Menu.PackageSha256" }
Copy-Item -LiteralPath "$Vendor\7z.exe","$Vendor\7z.dll" -Destination $engine
Copy-Item -LiteralPath "$Vendor\7z2606-src.7z" -Destination $source
Copy-Item -LiteralPath "$root\src\Archiver.SevenZip\ArchiveBridge.cpp","$root\src\Archiver.SevenZip\build-bridge.ps1" -Destination $bridge
Copy-Item -LiteralPath "$root\LICENSE","$root\THIRD-PARTY-NOTICES.md","$root\README.md" -Destination $payload
Copy-Item -LiteralPath "$Vendor\License.txt" -Destination "$licenses\7-Zip-26.06.txt"
Copy-Item -LiteralPath "$Vendor\7zip-source\DOC\copying.txt" -Destination "$licenses\LGPL-2.1.txt"
Copy-Item -LiteralPath "$Vendor\dotnet-MIT.txt","$Vendor\dotnet-THIRD-PARTY-NOTICES.txt" -Destination $licenses
Copy-Item -LiteralPath "$root\assets\unfolva-icons\LICENSE-ARTWORK.txt" -Destination "$licenses\CC0-ARTWORK.txt"
Copy-Item -LiteralPath (Join-Path (Split-Path $Nsis -Parent) 'COPYING') -Destination "$licenses\NSIS-COPYING.txt"
$mingw=Join-Path (Split-Path $MingwBin -Parent) 'share\licenses'
Copy-Item -LiteralPath "$mingw\crt\COPYING.MinGW-w64-runtime.txt" -Destination $licenses
Copy-Item -LiteralPath "$mingw\libwinpthread\COPYING" -Destination "$licenses\winpthreads-COPYING.txt"
Copy-Item -LiteralPath "$mingw\libgcc\COPYING3" -Destination "$licenses\GCC-GPL-3.txt"
Copy-Item -LiteralPath "$mingw\libgcc\COPYING.RUNTIME" -Destination "$licenses\GCC-Exception.txt"
$files=Get-ChildItem $payload -Recurse -File | Sort-Object FullName
if ($files | Where-Object Name -Match '^(SharpCompress|coreclr|hostfxr|hostpolicy|PresentationNative|wpfgfx|vcruntime140|Microsoft\.Windows)') { throw 'Unexpected bundled component' }
$files | ForEach-Object { '{0}  {1}' -f (Get-FileHash -LiteralPath $_.FullName).Hash,[IO.Path]::GetRelativePath($payload,$_.FullName) } |
    Set-Content -LiteralPath "$Work\payload.sha256" -Encoding ascii
$deletes=$files | ForEach-Object { 'Delete "$INSTDIR\'+[IO.Path]::GetRelativePath($payload,$_.FullName)+'"' }
$folders=Get-ChildItem $payload -Recurse -Directory | Sort-Object {$_.FullName.Length} -Descending |
    ForEach-Object { 'RMDir "$INSTDIR\'+[IO.Path]::GetRelativePath($payload,$_.FullName)+'"' }
@($deletes)+@($folders) | Set-Content -LiteralPath "$Work\uninstall-files.nsh" -Encoding utf8
# NSIS stores each file's write time. Use the source commit time (or a fixed date outside a
# repository) so that the installer depends only on its inputs, not on when it was built.
$stamp=[DateTime]::new(2026,1,1,0,0,0,[DateTimeKind]::Utc)
$commitTime=& git -C $root log -1 --format=%ct 2>$null
if ($LASTEXITCODE -eq 0 -and $commitTime -match '^\d+$') { $stamp=[DateTimeOffset]::FromUnixTimeSeconds([long]$commitTime).UtcDateTime }
Get-ChildItem $payload -Recurse -Force | ForEach-Object { $_.LastWriteTimeUtc=$stamp }
# The wizard bitmaps are embedded as files too; their checkout time would otherwise differ per clone.
Get-Item -LiteralPath "$root\assets\installer-header.bmp","$root\assets\installer-sidebar.bmp" | ForEach-Object { $_.LastWriteTimeUtc=$stamp }
$setup=Join-Path $Work 'Unfolva-1.1.3-Public-Setup.exe'
& $Nsis "/DPAYLOAD_DIR=$payload" "/DOUTPUT_FILE=$setup" "/DUNINSTALL_FILES=$Work\uninstall-files.nsh" "/DOPEN_WITH_EXTENSIONS=$Work\open-with-extensions.nsh" "$root\installer\Public.nsi"
if ($LASTEXITCODE) { throw 'Public installer compilation failed' }
[pscustomobject]@{setup=$setup;payload=$payload;sha256=(Get-FileHash -LiteralPath $setup).Hash} |
    ConvertTo-Json | Set-Content -LiteralPath "$Work\build.json" -Encoding utf8
