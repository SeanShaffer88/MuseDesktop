# Test-PortableUpdateOffer.ps1 — prove a portable copy offers the new
# portable package, and only that, on a CI runner.
#
# A portable copy checks for updates at launch and is notify-only: it
# offers the newer release's portable package (.paf.exe) in the browser
# and never downloads or runs the Setup installer. Until this proof,
# that offer stood on Core tests of the decision alone — no run had
# stood a portable copy in front of a real newer release and read the
# decision back.
#
# The launch check cannot serve as the proof: it fires from the main
# window's Loaded handler as fire-and-forget, and the offer ends in a
# modal prompt a headless run can neither show nor wait for. So the
# copy runs with --update-check-test: one headless check, the same
# Core offer decision, one run.log line naming the offered package,
# then exit. The proof reads that line.
#
# The "old" copy is the tree build stamped as v2.6.8 (publish
# -p:Version=2.6.8, package -Version 2.6.8 — the rollback proof's
# stamp route): the seam under test ships in the tree, so the old
# copy must be built from it, while its version must be the old one.
# The check reads the real repo, whose Latest release is v2.6.9, so
# the copy has a newer release to find. The check is unauthenticated,
# as it is for every user; if GitHub rate-limits the runner, the offer
# leg fails and its line names the cause — the proof never fakes a pass.
#
# The PA.c installer does not install silently outside the
# PortableApps Platform, so the proof takes the package by inert
# extraction (7-Zip), as the portable upgrade proof does.
#
# Legs, each judged by machine state:
#   stand — the old payload laid out: launcher at the root, app exe
#           under App\MuseDesktop, Data created with the marker in it;
#   offer — the headless check exits 0 and run.log holds the offer
#           line naming the expected portable package, and no line
#           names a Setup installer;
#   quiet — no Setup file stands anywhere under the portable tree,
#           and no downloaded file (.exe or .paf.exe) stands in Data;
#   data  — the marker file stands after the run, text whole.
# One line per leg goes to the console and to the job summary.
#
# Usage: pwsh -File scripts/Test-PortableUpdateOffer.ps1 `
#          -OldPafPath proof/old-portable.paf.exe
# Exit 0 = all four legs pass. Exit 1 = a leg failed; the lines say which.

param(
    [Parameter(Mandatory = $true)]
    [string] $OldPafPath,

    [string] $ExpectedPackageName = ''
)

$ErrorActionPreference = 'Stop'

# The check under test offers whatever release is Latest today, so read
# that tag rather than hardcode one that the next release makes stale.
function Get-LatestTag {
    $r = Invoke-WebRequest 'https://github.com/SeanShaffer88/MuseDesktop/releases/latest' -Method Head -TimeoutSec 60
    $tag = $r.BaseResponse.RequestMessage.RequestUri.Segments[-1]
    if ($tag -notmatch '^v\d+\.\d+\.\d+$') { throw "Could not read the latest release tag (got '$tag')." }
    return $tag
}
if (-not $ExpectedPackageName) { $ExpectedPackageName = "MuseDesktopPortable_$((Get-LatestTag).TrimStart('v')).paf.exe" }

$legs = [ordered]@{
    stand = @{ Pass = $false; Note = 'not reached' }
    offer = @{ Pass = $false; Note = 'not reached' }
    quiet = @{ Pass = $false; Note = 'not reached' }
    data  = @{ Pass = $false; Note = 'not reached' }
}

$markerText = 'MuseDesktop portable update offer proof marker. This file must survive the check whole.'
$work = Join-Path ([IO.Path]::GetTempPath()) "musedesktop-portable-offer-$([guid]::NewGuid().ToString('N'))"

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
    $launcher = Get-ChildItem -LiteralPath $DestDir -Recurse -Depth 2 -Filter 'MuseDesktopPortable.exe' -File |
        Select-Object -First 1
    if (-not $launcher) { throw "No MuseDesktopPortable.exe stands in the extraction of $PafPath." }
    return $launcher.Directory.FullName
}

function Write-Result {
    $lines = [System.Collections.Generic.List[string]]::new()
    $lines.Add('## Portable update offer proof')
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

    # 1. Lay out the old portable copy; Data and the marker come first.
    $scratch = Join-Path $work 'portable'
    $oldRoot = Expand-Package $OldPafPath (Join-Path $work 'old-extract')
    Copy-Item -LiteralPath $oldRoot -Destination $scratch -Recurse
    $appDir = Join-Path $scratch 'App\MuseDesktop'
    $appExe = Join-Path $appDir 'MuseDesktop.exe'
    $launcherExe = Join-Path $scratch 'MuseDesktopPortable.exe'
    $dataDir = Join-Path $scratch 'Data'
    New-Item -ItemType Directory -Force $dataDir | Out-Null
    $markerPath = Join-Path $dataDir 'portable-update-offer-marker.txt'
    Set-Content -LiteralPath $markerPath -Value $markerText -Encoding utf8 -NoNewline
    if ((Test-Path -LiteralPath $appExe) -and (Test-Path -LiteralPath $launcherExe) -and
        ((Get-Content -LiteralPath $markerPath -Raw) -eq $markerText)) {
        $legs.stand = @{ Pass = $true; Note = 'the old payload stands in the package layout: launcher at the root, app exe under App\MuseDesktop, marker in Data' }
    } else {
        throw 'The old extraction does not hold the package layout (launcher at root, app exe under App\MuseDesktop).'
    }
    Write-Host "Old portable copy stands at: $scratch"

    # 2. One headless update check against the real repo.
    $proc = Start-Process -FilePath $appExe -ArgumentList '--update-check-test' `
        -WorkingDirectory $appDir -PassThru
    if (-not $proc.WaitForExit(120000)) {
        $proc.Kill()
        throw 'The headless update check did not exit within 120 seconds.'
    }
    $logFile = Get-ChildItem -LiteralPath $scratch -Recurse -Filter 'run.log' -File |
        Select-Object -First 1
    if (-not $logFile) { throw 'No run.log stands under the portable tree after the check.' }
    $logText = Get-Content -LiteralPath $logFile.FullName -Raw
    if ($proc.ExitCode -eq 0 -and $logText -match 'portable update offered' -and
        $logText.Contains($ExpectedPackageName) -and $logText -notmatch 'MuseDesktop-Setup') {
        $legs.offer = @{ Pass = $true; Note = "the check names the offer as $ExpectedPackageName, and no line names a Setup installer" }
    } elseif ($logText -match 'HTTP 403') {
        $legs.offer = @{ Pass = $false; Note = 'GitHub rate-limited the unauthenticated check (HTTP 403 in run.log); the offer could not be read on this run' }
    } elseif ($proc.ExitCode -ne 0) {
        $legs.offer = @{ Pass = $false; Note = "the headless check exited $($proc.ExitCode) with no offer — run.log names the cause" }
    } else {
        $legs.offer = @{ Pass = $false; Note = 'run.log holds no offer line naming the expected portable package' }
    }

    # 3. Quiet: the app downloaded and ran nothing.
    $setupFiles = Get-ChildItem -LiteralPath $scratch -Recurse -File |
        Where-Object { $_.Name -like 'MuseDesktop-Setup-*.exe' }
    $dataDownloads = Get-ChildItem -LiteralPath $dataDir -Recurse -File |
        Where-Object { $_.Extension -in '.exe', '.paf.exe' }
    if (-not $setupFiles -and -not $dataDownloads) {
        $legs.quiet = @{ Pass = $true; Note = 'no Setup file stands under the portable tree, and no downloaded file stands in Data' }
    } else {
        $legs.quiet = @{ Pass = $false; Note = 'a Setup file or a downloaded file stands in the portable tree after the check' }
    }

    # 4. Data: the marker stands whole.
    if ((Test-Path -LiteralPath $markerPath) -and
        ((Get-Content -LiteralPath $markerPath -Raw) -eq $markerText)) {
        $legs.data = @{ Pass = $true; Note = 'the marker file in Data stands after the check, text whole' }
    } else {
        $legs.data = @{ Pass = $false; Note = 'the marker file in Data is gone or its text changed after the check' }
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

if ($legs.stand.Pass -and $legs.offer.Pass -and $legs.quiet.Pass -and $legs.data.Pass) { exit 0 }
exit 1
