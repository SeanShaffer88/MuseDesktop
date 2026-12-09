# Test-Rollback.ps1 — prove the Diagnostics rollback path on a CI runner.
#
# What the app does today (src/MuseDesktop/MainWindow.Diagnostics.cs,
# ReinstallPreviousVersion; src/MuseDesktop/UpdateService.cs,
# PrepareRollback):
#   - Before a verified new installer launches, the updater keeps the
#     prior installer in the updates folder's "previous" slot, under
#     its release file name; the new installer goes to the "current"
#     slot. Settings record the previous version and file name.
#   - Diagnostics offers the rollback when that file stands. On a plain
#     confirm, the app starts the kept installer with NO arguments
#     (shell execute) and exits so setup can take over. The kept
#     installer is a CrimsonInstall Setup: with no arguments it opens
#     its window and the user clicks Install. The app checks nothing
#     after the launch — the end state of a rollback is the installed
#     version on the machine.
#
# This script proves what a runner can prove, in four legs judged by
# machine state, not by installer output:
#   current — the current release installs silently, and the installed
#             exe reads as the current version;
#   keep    — the prior Setup stands in the previous slot under its
#             release file name, byte-identical to the downloaded
#             file — the state PrepareRollback leaves;
#   launch  — the kept installer starts with the Diagnostics form (no
#             arguments, shell execute) and its process stays up. The
#             Install click inside that window is the user's step; a
#             runner cannot click it, so this leg proves the launch
#             only, and its line says so;
#   restore — the same kept installer, run in its silent form
#             (--install --silent), exits 0, and the installed exe and
#             the Apps & Features entry read as the prior version.
# The app's own steps before the launch (open Diagnostics, read the
# offer, click OK on the confirm) are UI work; no leg here claims them.
# One line per leg goes to the console and to the job summary.
#
# Usage: pwsh -File scripts/Test-Rollback.ps1 `
#          -CurrentSetupPath proof/current-setup.exe `
#          -PreviousSetupPath proof/previous-setup.exe `
#          -CurrentVersion 2.6.9 -PreviousVersion 2.6.8
# Exit 0 = all four legs pass. Exit 1 = a leg failed; the lines say which.

param(
    [Parameter(Mandatory = $true)]
    [string] $CurrentSetupPath,

    [Parameter(Mandatory = $true)]
    [string] $PreviousSetupPath,

    [Parameter(Mandatory = $true)]
    [string] $CurrentVersion,

    [Parameter(Mandatory = $true)]
    [string] $PreviousVersion
)

$ErrorActionPreference = 'Stop'

$legs = [ordered]@{
    current = @{ Pass = $false; Note = 'not reached' }
    keep    = @{ Pass = $false; Note = 'not reached' }
    launch  = @{ Pass = $false; Note = 'not reached' }
    restore = @{ Pass = $false; Note = 'not reached' }
}

function Find-InstalledExe {
    # The installer registers the app under Apps & Features; its
    # InstallLocation is the robust pointer. Fall back to the two
    # per-user roots the installer can pick. (Same rule as
    # Test-UpdateLoop.ps1.)
    $keys = Get-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\*' `
        -ErrorAction SilentlyContinue |
        Where-Object { $_.DisplayName -eq 'MuseDesktop' -and $_.InstallLocation }
    foreach ($key in $keys) {
        $candidate = Join-Path $key.InstallLocation 'MuseDesktop.exe'
        if (Test-Path -LiteralPath $candidate) { return $candidate }
    }
    foreach ($candidate in @(
            (Join-Path $env:LOCALAPPDATA 'Programs\MuseDesktop\MuseDesktop.exe'),
            (Join-Path $env:LOCALAPPDATA 'MuseDesktop\MuseDesktop.exe'))) {
        if (Test-Path -LiteralPath $candidate) { return $candidate }
    }
    return $null
}

function Wait-ForInstalledExe([int] $TimeoutSeconds) {
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while ((Get-Date) -lt $deadline) {
        $exe = Find-InstalledExe
        if ($exe) { return $exe }
        Start-Sleep -Seconds 5
    }
    return $null
}

function Get-InstalledState {
    $exe = Find-InstalledExe
    if (-not $exe) { return $null }
    $displayVersion = $null
    $keys = Get-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\*' `
        -ErrorAction SilentlyContinue |
        Where-Object { $_.DisplayName -eq 'MuseDesktop' -and $_.InstallLocation }
    foreach ($key in $keys) {
        if ($key.DisplayVersion) { $displayVersion = [string] $key.DisplayVersion }
    }
    return @{
        Exe            = $exe
        FileVersion    = [string] (Get-Item -LiteralPath $exe).VersionInfo.FileVersion
        DisplayVersion = $displayVersion
    }
}

function Test-VersionIs([string] $Raw, [string] $Expected) {
    if ([string]::IsNullOrWhiteSpace($Raw)) { return $false }
    try {
        $v = [version] $Raw.Trim()
        $e = [version] $Expected.Trim()
        return ($v.Major -eq $e.Major -and $v.Minor -eq $e.Minor -and $v.Build -eq $e.Build)
    } catch { return $false }
}

function Test-StateIsVersion($State, [string] $Expected) {
    if (-not $State) { return $false }
    return (Test-VersionIs $State.FileVersion $Expected) -or
           (Test-VersionIs $State.DisplayVersion $Expected)
}

function Wait-ForInstalledVersion([string] $Expected, [int] $TimeoutSeconds) {
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while ((Get-Date) -lt $deadline) {
        $state = Get-InstalledState
        if (Test-StateIsVersion $state $Expected) { return $state }
        Start-Sleep -Seconds 5
    }
    return Get-InstalledState
}

function Write-Result {
    $lines = [System.Collections.Generic.List[string]]::new()
    $lines.Add('## Rollback proof')
    foreach ($name in $legs.Keys) {
        $state = if ($legs[$name].Pass) { 'PASS' } else { 'FAIL' }
        $lines.Add("- ${name}: $state — $($legs[$name].Note)")
    }
    foreach ($line in $lines) { Write-Host $line }
    if ($env:GITHUB_STEP_SUMMARY) {
        $lines | Add-Content -Path $env:GITHUB_STEP_SUMMARY -Encoding utf8
    }
}

$launchProcess = $null

try {
    if (-not (Test-Path -LiteralPath $CurrentSetupPath)) { throw "Current Setup not found: $CurrentSetupPath" }
    if (-not (Test-Path -LiteralPath $PreviousSetupPath)) { throw "Previous Setup not found: $PreviousSetupPath" }

    # 1. current — install the current release with the installer's own
    # silent form, as the update-loop proof does.
    Write-Host "Installing the current Setup: $CurrentSetupPath"
    $install = Start-Process -FilePath $CurrentSetupPath `
        -ArgumentList '--install', '--silent' -PassThru
    $installedExe = Wait-ForInstalledExe 300
    if (-not $installedExe) {
        throw 'The current install did not produce an installed MuseDesktop.exe.'
    }
    if (-not $install.HasExited) {
        $install.WaitForExit(120000) | Out-Null
    }
    if ($install.HasExited -and $install.ExitCode -ne 0) {
        throw "The current Setup exited with code $($install.ExitCode)."
    }
    $state = Wait-ForInstalledVersion $CurrentVersion 120
    if (Test-StateIsVersion $state $CurrentVersion) {
        $legs.current = @{ Pass = $true; Note = "the current release installs and the installed exe reads $CurrentVersion (file $($state.FileVersion), Apps & Features $($state.DisplayVersion))" }
    } else {
        $legs.current = @{ Pass = $false; Note = "the installed version does not read $CurrentVersion (file $($state.FileVersion), Apps & Features $($state.DisplayVersion))" }
    }

    # 2. keep — leave the prior Setup in the previous slot exactly as
    # PrepareRollback leaves it: updates\previous\<release file name>.
    # The rotation keeps the kept installer's own file name, and the
    # release file name is MuseDesktop-Setup-v<version>-x64.exe.
    $previousDir = Join-Path $env:APPDATA 'MuseDesktop\updates\previous'
    New-Item -ItemType Directory -Force $previousDir | Out-Null
    $keptName = "MuseDesktop-Setup-v$PreviousVersion-x64.exe"
    $keptPath = Join-Path $previousDir $keptName
    Copy-Item -LiteralPath $PreviousSetupPath -Destination $keptPath -Force
    $downloadHash = (Get-FileHash -LiteralPath $PreviousSetupPath -Algorithm SHA256).Hash
    $keptHash = (Get-FileHash -LiteralPath $keptPath -Algorithm SHA256).Hash
    if ($downloadHash -eq $keptHash) {
        $legs.keep = @{ Pass = $true; Note = "the prior Setup stands in the previous slot as $keptName, byte-identical to the downloaded file" }
    } else {
        $legs.keep = @{ Pass = $false; Note = 'the kept file in the previous slot differs from the downloaded prior Setup' }
    }

    # 3. launch — start the kept installer the way Diagnostics starts
    # it: shell execute, no arguments. The installer window opens and
    # waits for the user's Install click; the leg passes when the
    # process starts and stays up, and the driver then ends it.
    Write-Host "Launching the kept installer with no arguments: $keptPath"
    $launchProcess = Start-Process -FilePath $keptPath -PassThru
    Start-Sleep -Seconds 20
    if ($launchProcess -and -not $launchProcess.HasExited) {
        $legs.launch = @{ Pass = $true; Note = "the kept installer starts with no arguments, as Diagnostics starts it; its window waits for the user's Install click, which a runner cannot make" }
    } elseif ($launchProcess) {
        $legs.launch = @{ Pass = $false; Note = "the kept installer exited at once with code $($launchProcess.ExitCode); its window did not open" }
    }
    if ($launchProcess -and -not $launchProcess.HasExited) {
        Stop-Process -Id $launchProcess.Id -Force -ErrorAction SilentlyContinue
        $launchProcess.WaitForExit(30000) | Out-Null
    }
    $launchProcess = $null

    # 4. restore — run the same kept installer in its silent form and
    # judge the end state the rollback exists for: the installed
    # version is the prior release again.
    if ($legs.keep.Pass) {
        Write-Host "Running the kept installer silently: $keptPath --install --silent"
        $restore = Start-Process -FilePath $keptPath `
            -ArgumentList '--install', '--silent' -PassThru
        $restore.WaitForExit(300000) | Out-Null
        if (-not $restore.HasExited) {
            $legs.restore = @{ Pass = $false; Note = 'the kept installer did not finish in the window' }
        } elseif ($restore.ExitCode -ne 0) {
            $legs.restore = @{ Pass = $false; Note = "the kept installer exited with code $($restore.ExitCode)" }
        } else {
            $state = Wait-ForInstalledVersion $PreviousVersion 120
            if (Test-StateIsVersion $state $PreviousVersion) {
                $legs.restore = @{ Pass = $true; Note = "the kept installer exits 0 and the installed version reads $PreviousVersion again (file $($state.FileVersion), Apps & Features $($state.DisplayVersion))" }
            } else {
                $legs.restore = @{ Pass = $false; Note = "the installed version does not read $PreviousVersion after the restore (file $($state.FileVersion), Apps & Features $($state.DisplayVersion))" }
            }
        }
    } else {
        $legs.restore = @{ Pass = $false; Note = 'not reached — the keep leg failed' }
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
    # Leave nothing running on the runner.
    if ($launchProcess -and -not $launchProcess.HasExited) {
        Stop-Process -Id $launchProcess.Id -Force -ErrorAction SilentlyContinue
    }
    Get-Process -Name 'MuseDesktop' -ErrorAction SilentlyContinue |
        Stop-Process -Force -ErrorAction SilentlyContinue
}

if ($legs.current.Pass -and $legs.keep.Pass -and $legs.launch.Pass -and $legs.restore.Pass) { exit 0 }
exit 1
