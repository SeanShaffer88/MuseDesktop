# Test-PortableUpgrade.ps1 — prove the portable upgrade keeps Data on a CI runner.
#
# The PortableApps.com package promises one upgrade rule, written out in
# App\AppInfo\installer.ini: App and Other are replaced, Data is
# preserved. Until this proof, that rule stood on paper only — no run had
# laid a new portable build over an old portable copy and checked what
# survived.
#
# The PA.c installer does not install silently outside the
# PortableApps Platform, so the proof does not fight it: it takes each
# package's payload by inert extraction (7-Zip) and applies the
# installer.ini rule by hand — replace App and Other, keep Data.
#
# This script runs the upgrade for real:
#   1. Extract the "old" package (the current release) into a scratch
#      folder, in the package layout.
#   2. Create the Data folder (an installer archive never carries a
#      usable one) and write a marker file with known text. Start the
#      old portable copy once, headless (--smoke-test).
#   3. Extract the "new" package (built from the tree) and lay it over
#      the scratch folder: App and Other replaced, Data untouched.
#   4. Judge four legs by machine state:
#      extract — the old payload laid out: the app exe stands under
#                App\MuseDesktop and the launcher exe stands at the root;
#      start   — the old portable copy starts headless and exits 0;
#      data    — the marker file stands after the upgrade, text whole;
#      replace — the app exe on disk hashes to the new package's exe,
#                and not to the old package's exe.
# One line per leg goes to the console and to the job summary.
#
# Usage: pwsh -File scripts/Test-PortableUpgrade.ps1 `
#          -OldPafPath proof/old-portable.paf.exe `
#          -NewPafPath proof/new-portable.paf.exe
# Exit 0 = all four legs pass. Exit 1 = a leg failed; the lines say which.

param(
    [Parameter(Mandatory = $true)]
    [string] $OldPafPath,

    [Parameter(Mandatory = $true)]
    [string] $NewPafPath
)

$ErrorActionPreference = 'Stop'

$legs = [ordered]@{
    extract = @{ Pass = $false; Note = 'not reached' }
    start   = @{ Pass = $false; Note = 'not reached' }
    data    = @{ Pass = $false; Note = 'not reached' }
    replace = @{ Pass = $false; Note = 'not reached' }
}

$markerText = 'MuseDesktop portable upgrade proof marker. This file must survive the upgrade whole.'
$work = Join-Path ([IO.Path]::GetTempPath()) "musedesktop-portable-proof-$([guid]::NewGuid().ToString('N'))"

function Find-7Zip {
    $known = Join-Path $env:ProgramFiles '7-Zip\7z.exe'
    if (Test-Path -LiteralPath $known) { return $known }
    $cmd = Get-Command '7z' -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    throw '7-Zip is not on this runner.'
}

function Expand-Package([string] $PafPath, [string] $DestDir) {
    New-Item -ItemType Directory -Force $DestDir | Out-Null
    $seven = Find-7Zip
    & $seven x -y "-o$DestDir" $PafPath | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "7-Zip extraction failed for $PafPath (exit $LASTEXITCODE)." }
    # The tree root is the folder that holds the launcher exe. A package
    # may nest it one level down; find it instead of assuming.
    $launcher = Get-ChildItem -LiteralPath $DestDir -Recurse -Depth 2 -Filter 'MuseDesktopPortable.exe' -File |
        Select-Object -First 1
    if (-not $launcher) { throw "No MuseDesktopPortable.exe stands in the extraction of $PafPath." }
    return $launcher.Directory.FullName
}

function Get-Sha256([string] $Path) {
    (Get-FileHash -Algorithm SHA256 -LiteralPath $Path).Hash.ToLowerInvariant()
}

function Write-Result {
    $lines = [System.Collections.Generic.List[string]]::new()
    $lines.Add('## Portable upgrade proof')
    foreach ($name in $legs.Keys) {
        $state = if ($legs[$name].Pass) { 'PASS' } else { 'FAIL' }
        $lines.Add("- ${name}: $state — $($legs[$name].Note)")
    }
    foreach ($line in $lines) { Write-Host $line }
    if ($env:GITHUB_STEP_SUMMARY) {
        $lines | Add-Content -Path $env:GITHUB_STEP_SUMMARY -Encoding utf8
    }
}

try {
    if (-not (Test-Path -LiteralPath $OldPafPath)) { throw "Old portable package not found: $OldPafPath" }
    if (-not (Test-Path -LiteralPath $NewPafPath)) { throw "New portable package not found: $NewPafPath" }

    # 1. Lay out the old portable copy in the scratch folder.
    $scratch = Join-Path $work 'portable'
    $oldRoot = Expand-Package $OldPafPath (Join-Path $work 'old-extract')
    Copy-Item -LiteralPath $oldRoot -Destination $scratch -Recurse
    $appDir = Join-Path $scratch 'App\MuseDesktop'
    $appExe = Join-Path $appDir 'MuseDesktop.exe'
    $launcherExe = Join-Path $scratch 'MuseDesktopPortable.exe'
    if ((Test-Path -LiteralPath $appExe) -and (Test-Path -LiteralPath $launcherExe)) {
        $legs.extract = @{ Pass = $true; Note = 'the old payload stands in the package layout: launcher at the root, app exe under App\MuseDesktop' }
    } else {
        throw 'The old extraction does not hold the package layout (launcher at root, app exe under App\MuseDesktop).'
    }
    $oldExeHash = Get-Sha256 $appExe
    Write-Host "Old portable copy stands at: $scratch"

    # 2. Data first, then one headless start of the old copy.
    $dataDir = Join-Path $scratch 'Data'
    New-Item -ItemType Directory -Force $dataDir | Out-Null
    $markerPath = Join-Path $dataDir 'portable-upgrade-marker.txt'
    Set-Content -LiteralPath $markerPath -Value $markerText -Encoding utf8 -NoNewline

    $smoke = Start-Process -FilePath $appExe -ArgumentList '--smoke-test' `
        -WorkingDirectory $appDir -PassThru
    if (-not $smoke.WaitForExit(120000)) {
        try { $smoke.Kill() } catch { }
        $legs.start = @{ Pass = $false; Note = 'the old portable copy did not end its headless start in 120 s' }
    } elseif ($smoke.ExitCode -eq 0) {
        $legs.start = @{ Pass = $true; Note = 'the old portable copy started headless (--smoke-test) and exited 0' }
    } else {
        $legs.start = @{ Pass = $false; Note = "the old portable copy exited its headless start with code $($smoke.ExitCode)" }
    }
    Get-Process -Name 'MuseDesktop' -ErrorAction SilentlyContinue |
        Stop-Process -Force -ErrorAction SilentlyContinue

    # 3. Lay the new package over the old copy, by the installer.ini
    # rule: App and Other are replaced, Data is preserved.
    $newRoot = Expand-Package $NewPafPath (Join-Path $work 'new-extract')
    $newExe = Join-Path $newRoot 'App\MuseDesktop\MuseDesktop.exe'
    if (-not (Test-Path -LiteralPath $newExe)) { throw 'The new extraction holds no app exe under App\MuseDesktop.' }
    $newExeHash = Get-Sha256 $newExe
    foreach ($dir in @('App', 'Other')) {
        $from = Join-Path $newRoot $dir
        $to = Join-Path $scratch $dir
        if (Test-Path -LiteralPath $to) { Remove-Item -LiteralPath $to -Recurse -Force }
        if (Test-Path -LiteralPath $from) { Copy-Item -LiteralPath $from -Destination $to -Recurse }
    }
    foreach ($file in (Get-ChildItem -LiteralPath $newRoot -File)) {
        Copy-Item -LiteralPath $file.FullName -Destination (Join-Path $scratch $file.Name) -Force
    }
    Write-Host 'The new package stands over the old copy. Data was not touched.'

    # 4. Judge the data and replace legs by state.
    if ((Test-Path -LiteralPath $markerPath) -and
        ((Get-Content -LiteralPath $markerPath -Raw) -eq $markerText)) {
        $legs.data = @{ Pass = $true; Note = 'the marker file in Data stands after the upgrade, text whole' }
    } else {
        $legs.data = @{ Pass = $false; Note = 'the marker file in Data is gone or its text changed after the upgrade' }
    }

    $diskHash = Get-Sha256 $appExe
    if ($diskHash -eq $newExeHash -and $diskHash -ne $oldExeHash) {
        $legs.replace = @{ Pass = $true; Note = 'the app exe on disk hashes to the new package exe, and not to the old one' }
    } elseif ($diskHash -eq $oldExeHash) {
        $legs.replace = @{ Pass = $false; Note = 'the app exe on disk is still the old build' }
    } else {
        $legs.replace = @{ Pass = $false; Note = 'the app exe on disk matches neither the old nor the new package exe' }
    }
} catch {
    Write-Host "Proof setup failed: $($_.Exception.Message)"
    foreach ($name in $legs.Keys) {
        if (-not $legs[$name].Pass -and $legs[$name].Note -eq 'not reached') {
            $legs[$name].Note = "not reached — $($_.Exception.Message)"
        }
    }
} finally {
    Write-Result
    Get-Process -Name 'MuseDesktop' -ErrorAction SilentlyContinue |
        Stop-Process -Force -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue
}

if ($legs.extract.Pass -and $legs.start.Pass -and $legs.data.Pass -and $legs.replace.Pass) { exit 0 }
exit 1
