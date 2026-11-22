# Builds Galley for Windows x64: a self-contained folder (no .NET install needed), a zip of it, and the installer.
# Output: artifacts/galley-win-x64/ (Galley.Desktop.exe, galley.exe), artifacts/galley-win-x64.zip,
#         artifacts/releases/Galley-win-Setup.exe plus the update packages (Velopack).
# -Upload also publishes the release on GitHub (needs gh to be logged in); installed copies then update from it.
param([string]$Configuration = "Release", [switch]$Upload)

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

# The installer and update packages. The version comes from Galley.Desktop.csproj; raise it there for a new release.
$repo = "https://github.com/bartoszclapinski/Galley"
$version = ([xml](Get-Content (Join-Path $root "src/Galley.Desktop/Galley.Desktop.csproj"))).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
$releases = Join-Path $root "artifacts/releases"
Push-Location $root
try {
    dotnet tool restore | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "dotnet tool restore failed (vpk is listed in dotnet-tools.json)" }
    # Start from what is published (so this release also gets a small "delta" package), not from an earlier local build.
    if (Test-Path $releases) { Remove-Item -Recurse -Force $releases }
    if ($Upload) {
        # The repository is public, so no token here. Nothing to download yet is fine for the very first release.
        dotnet vpk download github --repoUrl $repo --outputDir $releases
        if ($LASTEXITCODE -ne 0) { Write-Warning "No earlier release could be downloaded; this one is built without a delta package." }
    }

    dotnet vpk pack --packId Galley --packVersion $version --runtime win-x64 --packDir $out --mainExe Galley.Desktop.exe --packTitle Galley --packAuthors "Bartosz Clapinski" --outputDir $releases
    if ($LASTEXITCODE -ne 0) { throw "vpk pack failed" }
    "Installer: {0}" -f (Join-Path $releases "Galley-win-Setup.exe")

    if ($Upload) {
        # vpk takes the token only as an argument: for the seconds the upload runs it is visible in the process list of this computer.
        $token = gh auth token
        if ($LASTEXITCODE -ne 0 -or -not $token) { throw "gh is not logged in (gh auth login)" }
        dotnet vpk upload github --repoUrl $repo --outputDir $releases --publish --releaseName "Galley $version" --tag "v$version" --token $token
        if ($LASTEXITCODE -ne 0) { throw "vpk upload failed" }
    }
}
finally { Pop-Location }
