param(
    [string]$OutputDirectory = (Join-Path $PSScriptRoot 'bin')
)

$ErrorActionPreference = 'Stop'
$compilerPath = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path -LiteralPath $compilerPath -PathType Leaf)) {
    throw 'Install or enable .NET Framework 4.8 with the 64-bit C# compiler.'
}
$outputRoot = [System.IO.Path]::GetFullPath($OutputDirectory)
New-Item -ItemType Directory -Path $outputRoot -Force | Out-Null
$outputPath = Join-Path $outputRoot 'GravityRushTrainer-v5.exe'
Push-Location -LiteralPath (Join-Path $PSScriptRoot 'src')
try {
    & $compilerPath /nologo /optimize+ /platform:x64 /target:winexe "/out:$outputPath" /win32manifest:app.manifest /reference:System.Windows.Forms.dll /reference:System.Drawing.dll TrainerEngine.cs TrainerForm.cs SpecialMoveInput.cs BattleshipFreeze.cs BattleshipEngine.cs
    if ($LASTEXITCODE -ne 0) { throw 'Trainer v5 compilation failed.' }
} finally { Pop-Location }
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'README.md') -Destination (Join-Path $outputRoot 'README.md')
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'LICENSE') -Destination (Join-Path $outputRoot 'LICENSE')
Write-Output "Built $outputPath"
