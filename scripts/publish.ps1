# Builds Galley for Windows x64 as one self-contained folder (no .NET install needed) and zips it.
# Output: artifacts/galley-win-x64/ (Galley.Desktop.exe, galley.exe) and artifacts/galley-win-x64.zip
param([string]$Configuration = "Release")

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$out = Join-Path $root "artifacts/galley-win-x64"
$zip = "$out.zip"

if (Test-Path $out) { Remove-Item -Recurse -Force $out }
if (Test-Path $zip) { Remove-Item -Force $zip }

dotnet publish (Join-Path $root "src/Galley.Desktop") -c $Configuration -r win-x64 --self-contained true -p:DebugType=none -o $out -nologo
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed" }

# Whisper ships native libraries for every platform; keep only Windows x64 (CPU and Vulkan).
$runtimes = Join-Path $out "runtimes"
Get-ChildItem $runtimes -Directory | Where-Object { $_.Name -notin @("win-x64", "vulkan") } | Remove-Item -Recurse -Force
Get-ChildItem (Join-Path $runtimes "vulkan") -Directory | Where-Object { $_.Name -ne "win-x64" } | Remove-Item -Recurse -Force

Compress-Archive -Path "$out/*" -DestinationPath $zip
$size = (Get-ChildItem $out -Recurse -File | Measure-Object Length -Sum).Sum / 1MB
$zipSize = (Get-Item $zip).Length / 1MB
"Galley for Windows x64: {0:N0} MB in {1}, {2:N0} MB zipped." -f $size, $out, $zipSize
