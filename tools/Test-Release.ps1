param(
    [string]$BinaryPath = (Join-Path (Split-Path -Parent $PSScriptRoot) 'bin\GravityRushTrainer-v5.exe'),
    [string]$ReferenceExePath,
    [string]$ReportPath
)

$ErrorActionPreference = 'Stop'

function Get-NormalizedImage([string]$Path) {
    $resolved = [System.IO.Path]::GetFullPath($Path)
    $bytes = [System.IO.File]::ReadAllBytes($resolved)
    if ($bytes.Length -lt 256 -or $bytes[0] -ne 77 -or $bytes[1] -ne 90) { throw 'Expected a PE executable.' }
    $pe = [BitConverter]::ToInt32($bytes, 0x3c)
    if ([BitConverter]::ToUInt32($bytes, $pe) -ne 0x4550) { throw 'Invalid PE signature.' }
    if ([BitConverter]::ToUInt16($bytes, $pe + 4) -ne 0x8664) { throw 'Expected an x64 executable.' }
    if ([BitConverter]::ToUInt16($bytes, $pe + 24) -ne 0x20b) { throw 'Expected PE32+.' }
    if ([BitConverter]::ToUInt16($bytes, $pe + 24 + 68) -ne 2) { throw 'Expected the Windows GUI subsystem.' }
    # Read CLI metadata directly. Do not load or execute the managed assembly.
    $sectionCount = [BitConverter]::ToUInt16($bytes, $pe + 6)
    $sectionTable = $pe + 24 + [BitConverter]::ToUInt16($bytes, $pe + 20)
    $rvaToOffset = {
        param([uint32]$Rva)
        for ($si = 0; $si -lt $sectionCount; $si++) {
            $so = $sectionTable + 40*$si
            $va = [BitConverter]::ToUInt32($bytes, $so + 12)
            $length = [Math]::Max([BitConverter]::ToUInt32($bytes, $so + 8), [BitConverter]::ToUInt32($bytes, $so + 16))
            if ($Rva -ge $va -and $Rva -lt $va + $length) { return [int]([BitConverter]::ToUInt32($bytes, $so + 20) + $Rva - $va) }
        }
        throw 'RVA is outside PE sections.'
    }
    $cli = & $rvaToOffset ([BitConverter]::ToUInt32($bytes, $pe + 24 + 112 + 14*8))
    if ([BitConverter]::ToUInt32($bytes, $cli + 20) -eq 0) { throw 'Missing managed entry point.' }
    $metadata = & $rvaToOffset ([BitConverter]::ToUInt32($bytes, $cli + 8))
    if ([BitConverter]::ToUInt32($bytes, $metadata) -ne 0x424a5342) { throw 'Invalid CLI metadata.' }
    $versionLength = [BitConverter]::ToInt32($bytes, $metadata + 12)
    $cursor = $metadata + 16 + $versionLength
    $cursor = ($cursor + 3) -band -4
    $streams = [BitConverter]::ToUInt16($bytes, $cursor + 2)
    $cursor += 4
    $guidOffset = -1
    for ($si = 0; $si -lt $streams; $si++) {
        $relative = [BitConverter]::ToInt32($bytes, $cursor)
        $size = [BitConverter]::ToInt32($bytes, $cursor + 4)
        $start = $cursor + 8; $end = $start
        while ($bytes[$end] -ne 0) { $end++ }
        $name = [Text.Encoding]::ASCII.GetString($bytes, $start, $end-$start)
        if ($name -eq '#GUID') {
            if ($size -ne 16) { throw 'Expected exactly one module GUID; review metadata manually.' }
            $guidOffset = $metadata + $relative
        }
        $cursor = ($end + 4) -band -4
    }
    if ($guidOffset -lt 0) { throw 'Missing module GUID stream.' }
    $mvid = [Guid]::new([byte[]]$bytes[$guidOffset..($guidOffset+15)])
    $guidBytes = $mvid.ToByteArray()
    $guidText = [Text.Encoding]::ASCII.GetBytes($mvid.ToString().ToUpperInvariant())
    $normalized = [byte[]]$bytes.Clone()
    # Framework csc varies its PE timestamp, module GUID and generated private
    # data type's GUID. Normalize only those build identifiers, never IL/data.
    [Array]::Clear($normalized, $pe + 8, 4)
    $binaryGuidMatches = 0
    $textGuidMatches = 0
    for ($i = 0; $i -le $normalized.Length - $guidBytes.Length; $i++) {
        $equal = $true
        for ($j = 0; $j -lt $guidBytes.Length; $j++) { if ($normalized[$i + $j] -ne $guidBytes[$j]) { $equal = $false; break } }
        if ($equal) { [Array]::Clear($normalized, $i, $guidBytes.Length); $binaryGuidMatches++ }
    }
    for ($i = 0; $i -le $normalized.Length - $guidText.Length; $i++) {
        $equal = $true
        for ($j = 0; $j -lt $guidText.Length; $j++) { if ($normalized[$i + $j] -ne $guidText[$j]) { $equal = $false; break } }
        if ($equal) { [Array]::Clear($normalized, $i, $guidText.Length); $textGuidMatches++ }
    }
    if ($binaryGuidMatches -ne 1 -or $textGuidMatches -ne 1) { throw 'Unexpected module build-ID layout; review the binary manually.' }
    $sha = [Security.Cryptography.SHA256]::Create()
    try {
        $normalizedHash = ([BitConverter]::ToString($sha.ComputeHash($normalized))).Replace('-', '').ToLowerInvariant()
        $rawHash = ([BitConverter]::ToString($sha.ComputeHash($bytes))).Replace('-', '').ToLowerInvariant()
    }
    finally { $sha.Dispose() }
    return [pscustomobject]@{
        Bytes = $bytes.Length
        Sha256 = $rawHash
        NormalizedSha256 = $normalizedHash
        ModuleId = $mvid.ToString()
        X64WindowsGui = $true
        NormalizedBinaryGuidCount = $binaryGuidMatches
        NormalizedTextGuidCount = $textGuidMatches
    }
}

$result = [ordered]@{ Status = 'pass'; Binary = Get-NormalizedImage $BinaryPath; LaunchedTrainer = $false; AttachedToGame = $false }
if ($ReferenceExePath) {
    $result.Reference = Get-NormalizedImage $ReferenceExePath
    if ($result.Binary.NormalizedSha256 -ne $result.Reference.NormalizedSha256) { throw 'Binary differs from the reference beyond compiler build identifiers.' }
    $result.ReferenceEquivalentExceptCompilerBuildIdentifiers = $true
}
$json = $result | ConvertTo-Json -Depth 6
if ($ReportPath) { [System.IO.File]::WriteAllText([System.IO.Path]::GetFullPath($ReportPath), $json + [Environment]::NewLine) }
$json
