# build-paf.ps1 — the shared PortableApps.com package build.
#
# One build script for every project. Projects fetch this file from
# a pinned DevTools commit at build time and pass per-project config
# only (package folder, installer folder, banner, icon). No project
# forks this script: a fix here reaches every project at its next
# build. The failure classes it kills are listed in docs/24.
#
# Usage:
#   .\build-paf.ps1 -PackageDir <AppNamePortable folder> `
#       -InstallerDir <extracted PortableApps.com Installer folder> `
#       [-LauncherGeneratorDir <extracted Launcher folder>] `
#       [-Banner <banner.bmp>] [-Icon <app.ico>] `
#       [-SevenZip <path to 7z.exe>] [-Python <python command>] `
#       [-BuildTimeoutSec 600] [-AllowStockBanner]
#
# Steps, in order:
#   1. Read the pinned tool versions from tools-manifest.json (next
#      to this script) and check the installer tool against them:
#      the version of PortableApps.comInstaller.exe must match the
#      manifest pin. A build on a drifted tool stops here.
#   2. Run the shared preflight in release mode
#      (check-package.py --release). The build does not start on a
#      tree the preflight rejects.
#   3. If -LauncherGeneratorDir is given, generate the launcher.
#      The launcher exe is a build output, never a committed file
#      (docs/21 trap 2).
#   4. Copy the installer tool to a temp folder and brand the COPY:
#      the banner and icon go into the builder slot
#      (App\installer\PortableApps.comInstaller.bmp / .ico), each
#      hash-checked after the copy. The package tree is never the
#      branding place — the wizard strips tree-side branding
#      (docs/21 trap 1, docs/22 section 7). The stock banner hash is
#      logged before the swap, so a build record shows what was
#      replaced.
#   5. Run the branded installer copy against the package folder,
#      with a time cap. A hung wizard is killed and the step fails;
#      it never waits forever (docs/21, CrimsonInstall).
#   6. Normalize the output name with the preflight's output check:
#      a language suffix (for example _English) is renamed to the
#      documented <AppID>_<DisplayVersion>.paf.exe (docs/24,
#      failure class 10).
#   7. Run the read-back check on the built file
#      (check-package.py --check-built): extraction, compiled
#      banner hash, PE icon, Data preservation. The package is
#      verified only when this passes.
#
# Defaults: -Banner is the package's
# Other\Source\PortableApps.comInstaller.bmp; -Icon is the package's
# App\AppInfo\appicon.ico. With no custom banner the build fails —
# SEAN's releases always carry one; -AllowStockBanner is the
# explicit opt-out.
#
# Driving the tools by passing the package folder as the argument
# is the route docs/11 records. This script's own Windows run is
# Unverified until a project CI proof build runs it (docs/24).
param(
    [Parameter(Mandatory = $true)] [string] $PackageDir,
    [Parameter(Mandatory = $true)] [string] $InstallerDir,
    [string] $LauncherGeneratorDir,
    [string] $Banner,
    [string] $Icon,
    [string] $SevenZip = "7z.exe",
    [string] $Python = "python",
    [int] $BuildTimeoutSec = 600,
    [switch] $AllowStockBanner
)

$ErrorActionPreference = "Stop"

function Fail([string] $Message) {
    Write-Error $Message
    exit 1
}

function Get-IniValue([string] $Path, [string] $Key) {
    $line = Get-Content $Path | Select-String -Pattern "^\s*$Key\s*=" |
        Select-Object -First 1
    if (-not $line) { return $null }
    return ($line.Line -split "=", 2)[1].Trim()
}

$toolsDir = $PSScriptRoot
$preflight = Join-Path $toolsDir "check-package.py"
$manifestPath = Join-Path $toolsDir "tools-manifest.json"
if (-not (Test-Path $preflight)) { Fail "Shared preflight not found: $preflight" }
if (-not (Test-Path $manifestPath)) { Fail "Pinned-tool manifest not found: $manifestPath" }
$manifest = Get-Content -Raw $manifestPath | ConvertFrom-Json
$pinnedInstaller = $manifest.installer.version

$PackageDir = (Resolve-Path $PackageDir).Path
$appinfoPath = Join-Path $PackageDir "App\AppInfo\appinfo.ini"
if (-not (Test-Path $appinfoPath)) { Fail "appinfo.ini not found: $appinfoPath" }
$appId = Get-IniValue $appinfoPath "AppID"
$displayVersion = Get-IniValue $appinfoPath "DisplayVersion"
if (-not $appId -or -not $displayVersion) {
    Fail "appinfo.ini lacks AppID or DisplayVersion: $appinfoPath"
}

# --- Step 1: the installer tool must match the manifest pin -------
$installerExe = Join-Path $InstallerDir "PortableApps.comInstaller.exe"
if (-not (Test-Path $installerExe)) { Fail "Installer tool not found: $installerExe" }
$toolVersion = (Get-Item $installerExe).VersionInfo.FileVersion
if (-not $toolVersion) { Fail "Installer tool carries no file version: $installerExe. The pin cannot be checked; the build stops." }
$toolParts = ($toolVersion -split "\.") | Select-Object -First 3
if (($toolParts -join ".") -ne $pinnedInstaller) {
    Fail "Installer tool version $toolVersion does not match the manifest pin $pinnedInstaller (tools-manifest.json). Vendor the pinned tool and verify it by hash."
}
Write-Host "Installer pin OK: PortableApps.com Installer $pinnedInstaller"

# --- Step 2: shared preflight, release mode -----------------------
& $Python $preflight --release --installer-version $pinnedInstaller $PackageDir
if ($LASTEXITCODE -ne 0) { Fail "Preflight failed in release mode. The build does not start." }
Write-Host "Preflight OK (release mode)"

# --- Step 3: generate the launcher (a build output, never a file
# --- the build expects to find committed) --------------------------
if ($LauncherGeneratorDir) {
    $genExe = Join-Path $LauncherGeneratorDir "PortableApps.comLauncherGenerator.exe"
    if (-not (Test-Path $genExe)) { Fail "Launcher Generator not found: $genExe" }
    $gen = Start-Process -FilePath $genExe -ArgumentList "`"$PackageDir`"" -PassThru
    if (-not $gen.WaitForExit($BuildTimeoutSec * 1000)) {
        $gen.Kill()
        Fail "Launcher generation timed out after $BuildTimeoutSec s."
    }
    $launcherExe = Join-Path $PackageDir "$appId.exe"
    if (-not (Test-Path $launcherExe)) {
        Fail "Launcher generation produced no $appId.exe in the package root."
    }
    Write-Host "Launcher generated: $appId.exe"
}

# --- Step 4: brand a temp copy of the installer tool --------------
if (-not $Banner) {
    $treeBanner = Join-Path $PackageDir "Other\Source\PortableApps.comInstaller.bmp"
    if (Test-Path $treeBanner) { $Banner = $treeBanner }
}
if (-not $Banner -and -not $AllowStockBanner) {
    Fail "No custom banner found (pass -Banner or ship Other\Source\PortableApps.comInstaller.bmp). Pass -AllowStockBanner only for a build that is allowed to carry the stock banner."
}
if (-not $Icon) { $Icon = Join-Path $PackageDir "App\AppInfo\appicon.ico" }
if (-not (Test-Path $Icon)) { Fail "Icon not found: $Icon" }

$workDir = Join-Path ([System.IO.Path]::GetTempPath()) ("paf-build-" + [System.Guid]::NewGuid().ToString("N"))
Copy-Item -Recurse $InstallerDir $workDir
try {
    $slotBmp = Join-Path $workDir "App\installer\PortableApps.comInstaller.bmp"
    $slotIco = Join-Path $workDir "App\installer\PortableApps.comInstaller.ico"
    if (Test-Path $slotBmp) {
        $stockHash = (Get-FileHash $slotBmp -Algorithm SHA256).Hash
        Write-Host "Stock builder banner SHA-256 before swap: $stockHash"
    }
    if ($Banner) {
        Copy-Item $Banner $slotBmp -Force
        $slotHash = (Get-FileHash $slotBmp -Algorithm SHA256).Hash
        $srcHash = (Get-FileHash $Banner -Algorithm SHA256).Hash
        if ($slotHash -ne $srcHash) { Fail "Builder-slot banner hash mismatch after the copy." }
        Write-Host "Builder-slot banner set and hash-checked."
    }
    Copy-Item $Icon $slotIco -Force
    $slotIcoHash = (Get-FileHash $slotIco -Algorithm SHA256).Hash
    $iconHash = (Get-FileHash $Icon -Algorithm SHA256).Hash
    if ($slotIcoHash -ne $iconHash) { Fail "Builder-slot icon hash mismatch after the copy." }
    Write-Host "Builder-slot icon set and hash-checked."

    # --- Step 5: build, with a time cap ----------------------------
    $brandedExe = Join-Path $workDir "PortableApps.comInstaller.exe"
    $build = Start-Process -FilePath $brandedExe -ArgumentList "`"$PackageDir`"" -PassThru
    if (-not $build.WaitForExit($BuildTimeoutSec * 1000)) {
        $build.Kill()
        Fail "The installer wizard did not finish in $BuildTimeoutSec s and was killed. The usual cause is a tree piece the wizard logged an error for; the release-mode preflight in step 2 exists to catch those first."
    }
}
finally {
    Remove-Item -Recurse -Force $workDir -ErrorAction SilentlyContinue
}

# --- Step 6: normalize and verify the output name ------------------
$outDir = Split-Path $PackageDir -Parent
$canonical = Join-Path $outDir "${appId}_${displayVersion}.paf.exe"
& $Python $preflight --release --check-output $outDir --rename-output $PackageDir
if ($LASTEXITCODE -ne 0) { Fail "Output-name check failed." }
if (-not (Test-Path $canonical)) { Fail "Built output not found: $canonical" }
Write-Host "Output: $canonical"

# --- Step 7: read-back check on the built file ---------------------
$readbackArgs = @($preflight, "--check-built", $canonical, "--sevenzip", $SevenZip)
if ($Banner) { $readbackArgs += @("--banner", $Banner) }
& $Python @readbackArgs
if ($LASTEXITCODE -ne 0) { Fail "Read-back check failed. The package is not verified." }

Write-Host "PAF build verified: $canonical"
