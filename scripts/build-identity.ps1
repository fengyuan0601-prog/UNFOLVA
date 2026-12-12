# Builds the unsigned sparse identity package (MSIX) from installer/identity/AppxManifest.xml.
# The package holds only its manifest, so it is written here directly instead of with the
# Windows SDK's MakeAppx: a ZIP with stored (uncompressed) entries and a fixed timestamp,
# AppxBlockMap.xml listing the SHA-256 of each 64 KiB block of the manifest, and
# [Content_Types].xml. The output is byte-for-byte reproducible.
param(
    [Parameter(Mandatory)][string]$Manifest,
    [Parameter(Mandatory)][string]$Output
)
$ErrorActionPreference = 'Stop'
if (Test-Path -LiteralPath $Output) { throw "Output exists: $Output" }
[xml]$parsed = Get-Content -LiteralPath $Manifest -Raw -Encoding UTF8   # reject malformed XML early
if ($parsed.Package.Identity.Publisher -notlike '*OID.2.25.311729368913984317654407730594956997722=1') { throw 'Unsigned identity packages need the unsigned-package publisher OID.' }

$manifestBytes = [IO.File]::ReadAllBytes($Manifest)
$utf8 = [Text.UTF8Encoding]::new($false)
$sha = [Security.Cryptography.SHA256]::Create()
$blocks = for ($offset = 0; $offset -lt $manifestBytes.Length; $offset += 65536) {
    $count = [Math]::Min(65536, $manifestBytes.Length - $offset)
    '<Block Hash="{0}"/>' -f [Convert]::ToBase64String($sha.ComputeHash($manifestBytes, $offset, $count))
}
$name = 'AppxManifest.xml'
$lfhSize = 30 + $name.Length   # local file header without extra field
$blockMap = '<?xml version="1.0" encoding="UTF-8" standalone="no"?><BlockMap xmlns="http://schemas.microsoft.com/appx/2010/blockmap" HashMethod="http://www.w3.org/2001/04/xmlenc#sha256">' +
    ('<File Name="{0}" Size="{1}" LfhSize="{2}">' -f $name, $manifestBytes.Length, $lfhSize) + ($blocks -join '') + '</File></BlockMap>'
$contentTypes = '<?xml version="1.0" encoding="UTF-8"?><Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="xml" ContentType="application/vnd.ms-appx.manifest+xml" /><Override PartName="/AppxBlockMap.xml" ContentType="application/vnd.ms-appx.blockmap+xml" /></Types>'
$entries = @(
    @{ Name = $name; Data = $manifestBytes },
    @{ Name = 'AppxBlockMap.xml'; Data = $utf8.GetBytes($blockMap) },
    @{ Name = '[Content_Types].xml'; Data = $utf8.GetBytes($contentTypes) }
)

$crcTable = [uint32[]]::new(256)
for ($n = 0; $n -lt 256; $n++) { $c = [uint32]$n; for ($k = 0; $k -lt 8; $k++) { if ($c -band 1) { $c = [uint32](0xEDB88320 -bxor ($c -shr 1)) } else { $c = $c -shr 1 } }; $crcTable[$n] = $c }
function Get-Crc32([byte[]]$data) { $c = [uint32]::MaxValue; foreach ($b in $data) { $c = $crcTable[($c -bxor $b) -band 0xFF] -bxor ($c -shr 8) }; [uint32]($c -bxor [uint32]::MaxValue) }

# 2026-01-01 00:00 in MS-DOS format.
$dosTime = [uint16]0; $dosDate = [uint16]((2026 - 1980) -shl 9 -bor (1 -shl 5) -bor 1)
$stream = [IO.MemoryStream]::new(); $w = [IO.BinaryWriter]::new($stream)
$central = [IO.MemoryStream]::new(); $cw = [IO.BinaryWriter]::new($central)
foreach ($e in $entries) {
    $nameBytes = [Text.Encoding]::ASCII.GetBytes($e.Name); $crc = Get-Crc32 $e.Data; $offset = [uint32]$stream.Position
    $w.Write([uint32]0x04034b50); $w.Write([uint16]20); $w.Write([uint16]0); $w.Write([uint16]0); $w.Write($dosTime); $w.Write($dosDate)
    $w.Write([uint32]$crc); $w.Write([uint32]$e.Data.Length); $w.Write([uint32]$e.Data.Length); $w.Write([uint16]$nameBytes.Length); $w.Write([uint16]0)
    $w.Write($nameBytes); $w.Write($e.Data)
    $cw.Write([uint32]0x02014b50); $cw.Write([uint16]20); $cw.Write([uint16]20); $cw.Write([uint16]0); $cw.Write([uint16]0); $cw.Write($dosTime); $cw.Write($dosDate)
    $cw.Write([uint32]$crc); $cw.Write([uint32]$e.Data.Length); $cw.Write([uint32]$e.Data.Length); $cw.Write([uint16]$nameBytes.Length)
    $cw.Write([uint16]0); $cw.Write([uint16]0); $cw.Write([uint16]0); $cw.Write([uint16]0); $cw.Write([uint32]0); $cw.Write([uint32]$offset); $cw.Write($nameBytes)
}
$cw.Flush(); $centralOffset = [uint32]$stream.Position; $w.Write($central.ToArray())
$w.Write([uint32]0x06054b50); $w.Write([uint16]0); $w.Write([uint16]0); $w.Write([uint16]$entries.Count); $w.Write([uint16]$entries.Count)
$w.Write([uint32]$central.Length); $w.Write($centralOffset); $w.Write([uint16]0); $w.Flush()
[IO.File]::WriteAllBytes($Output, $stream.ToArray())
(Get-FileHash -LiteralPath $Output).Hash
