# Builds Galley for Windows x64: a self-contained folder (no .NET install needed), a zip of it, and the installer.
# Output: artifacts/galley-win-x64/ (Galley.Desktop.exe, galley.exe), artifacts/galley-win-x64.zip,
#         artifacts/releases/Galley-Setup-<version>.exe (a wizard with a folder choice; NSIS, installer/galley.nsi).
# The version comes from Galley.Desktop.csproj; raise it there for a new release.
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

# The list of the files this version installs. The installer ships it into the install folder, and an update or
# the uninstaller removes exactly these files later: never a folder with whatever else is in it.
$list = Join-Path $out ".galley-files"
$base = (Resolve-Path $out).Path.TrimEnd('\') + '\'
$files = Get-ChildItem $out -Recurse -File | ForEach-Object { $_.FullName.Substring($base.Length) } | Where-Object { $_ -ne ".galley-files" }
$dirs = Get-ChildItem $out -Recurse -Directory | ForEach-Object { $_.FullName.Substring($base.Length) } | Sort-Object { ($_ -split '\\').Count } -Descending
$lines = @($files | ForEach-Object { "F|$_" }) + @($dirs | ForEach-Object { "D|$_" })
if ($lines | Where-Object { $_ -match '[^\x20-\x7E]' }) { throw "A published file has a name that is not plain ASCII; the installer's file list cannot carry it." }
[System.IO.File]::WriteAllLines($list, [string[]]$lines, [System.Text.Encoding]::ASCII)
"File list: {0} files, {1} folders." -f @($files).Count, @($dirs).Count

# The installer. NSIS (makensis) is looked for on the PATH, in its usual folder, and where electron-builder keeps its copy.
$version = ([xml](Get-Content (Join-Path $root "src/Galley.Desktop/Galley.Desktop.csproj"))).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
$releases = Join-Path $root "artifacts/releases"
$setup = Join-Path $releases "Galley-Setup-$version.exe"
$makensis = @(
    (Get-Command makensis -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source -First 1),
    (Join-Path ${env:ProgramFiles(x86)} "NSIS\makensis.exe"),
    (Get-ChildItem (Join-Path $env:LOCALAPPDATA "electron-builder\Cache\nsis") -Filter makensis.exe -Recurse -Depth 1 -ErrorAction SilentlyContinue | Select-Object -ExpandProperty FullName -First 1)
) | Where-Object { $_ -and (Test-Path $_) } | Select-Object -First 1
if (-not $makensis) { throw "NSIS (makensis.exe) was not found. Install it, e.g. winget install NSIS.NSIS" }

if (Test-Path $releases) { Remove-Item -Recurse -Force $releases }
New-Item -ItemType Directory -Force $releases | Out-Null
& $makensis /V2 "/DVERSION=$version" "/DSOURCE=$out" "/DOUTPUT=$setup" (Join-Path $root "installer/galley.nsi")
if ($LASTEXITCODE -ne 0) { throw "makensis failed" }
"Installer: {0} ({1:N0} MB)" -f $setup, ((Get-Item $setup).Length / 1MB)

if ($Upload) {
    gh auth status 2>$null | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "gh is not logged in (gh auth login)" }
    Push-Location $root
    try {
        # What is uploaded must be what the tag points at: nothing uncommitted, nothing unpushed.
        if (git status --porcelain) { throw "The working tree has uncommitted changes: the installer would hold code that is in no commit. Commit first." }
        $commit = (git rev-parse HEAD).Trim()
        git fetch --quiet origin
        if (-not (git branch -r --contains $commit)) { throw "Commit $commit is not on origin yet. Push first." }
        # A draft: installed copies start downloading a release as soon as it is published, so publishing is a
        # second, deliberate step on GitHub (or: gh release edit v$version --draft=false).
        gh release create "v$version" $setup --title "Galley $version" --generate-notes --target $commit --draft
        if ($LASTEXITCODE -ne 0) { throw "gh release create failed" }
        "Uploaded as a draft release v$version. Publish it on GitHub when you want installed copies to offer it."
    }
    finally { Pop-Location }
}
