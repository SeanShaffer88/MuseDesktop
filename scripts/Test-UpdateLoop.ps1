# Test-UpdateLoop.ps1 — prove the silent update loop on a CI runner.
#
# The loop under test is the one the in-app updater drives: it starts the
# downloaded Setup program with `--install --silent --launch` (Core:
# UpdateInstallerLaunch.SilentInstallArguments) while MuseDesktop runs.
# The installer's close_running step must close the running copy, the
# install must complete over the old copy, and --launch must reopen the
# app. Until this proof, that run was Unverified: the pieces were pinned
# by tests, but no run had executed the whole loop.
#
# This script runs the loop for real:
#   1. Install the "old" Setup (the current release) silently.
#   2. Start the installed app and note its process ids.
#   3. Run the "new" Setup (built from the tree) with the exact updater
#      arguments: --install --silent --launch.
#   4. Judge three legs by machine state, not by installer output:
#      close   — every old process id is gone;
#      install — the new Setup exits 0 and the installed exe stands;
#      launch  — a MuseDesktop process with a new id runs afterwards.
# One line per leg goes to the console and to the job summary.
#
# Usage: pwsh -File scripts/Test-UpdateLoop.ps1 `
#          -OldSetupPath proof/old-setup.exe -NewSetupPath proof/new-setup.exe
# Exit 0 = all three legs pass. Exit 1 = a leg failed; the lines say which.

param(
    [Parameter(Mandatory = $true)]
    [string] $OldSetupPath,

    [Parameter(Mandatory = $true)]
    [string] $NewSetupPath
)

$ErrorActionPreference = 'Stop'

$legs = [ordered]@{
    close   = @{ Pass = $false; Note = 'not reached' }
    install = @{ Pass = $false; Note = 'not reached' }
    launch  = @{ Pass = $false; Note = 'not reached' }
}

function Get-AppProcessIds {
    @(Get-Process -Name 'MuseDesktop' -ErrorAction SilentlyContinue | ForEach-Object { $_.Id })
}

function Find-InstalledExe {
    # The installer registers the app under Apps & Features; its
    # InstallLocation is the robust pointer. Fall back to the two
    # per-user roots the installer can pick.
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

function Write-Result {
    $lines = [System.Collections.Generic.List[string]]::new()
    $lines.Add('## Silent update loop proof')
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
    if (-not (Test-Path -LiteralPath $OldSetupPath)) { throw "Old Setup not found: $OldSetupPath" }
    if (-not (Test-Path -LiteralPath $NewSetupPath)) { throw "New Setup not found: $NewSetupPath" }

    # 1. Install the old release with the installer's own silent form.
    Write-Host "Installing the old Setup: $OldSetupPath"
    $oldInstall = Start-Process -FilePath $OldSetupPath `
        -ArgumentList '--install', '--silent' -PassThru
    $installedExe = Wait-ForInstalledExe 300
    if (-not $installedExe) {
        throw 'The old install did not produce an installed MuseDesktop.exe.'
    }
    if (-not $oldInstall.HasExited) {
        $oldInstall.WaitForExit(120000) | Out-Null
    }
    if ($oldInstall.HasExited -and $oldInstall.ExitCode -ne 0) {
        throw "The old Setup exited with code $($oldInstall.ExitCode)."
    }
    Write-Host "Old install stands at: $installedExe"

    # 2. Start the installed app. The proof needs a running copy whose
    # exe lives in the install folder — that is what close_running finds.
    Start-Process -FilePath $installedExe
    $oldIds = @()
    $deadline = (Get-Date).AddSeconds(120)
    while ((Get-Date) -lt $deadline -and $oldIds.Count -eq 0) {
        $oldIds = Get-AppProcessIds
        if ($oldIds.Count -eq 0) { Start-Sleep -Seconds 3 }
    }
    if ($oldIds.Count -eq 0) { throw 'The installed app did not start.' }
    Write-Host "The app runs. Process ids: $($oldIds -join ', ')"

    # 3. The update run, with the exact arguments the in-app updater uses.
    Write-Host "Running the new Setup with the updater arguments: $NewSetupPath --install --silent --launch"
    $update = Start-Process -FilePath $NewSetupPath `
        -ArgumentList '--install', '--silent', '--launch' -PassThru

    # 4. Judge the legs by state. The close happens inside the install,
    # and the launch follows it, so poll until all three settle or the
    # window closes.
    $deadline = (Get-Date).AddSeconds(420)
    $setupGoneAt = $null
    while ((Get-Date) -lt $deadline) {
        $nowIds = Get-AppProcessIds
        $oldGone = @($oldIds | Where-Object { $nowIds -contains $_ }).Count -eq 0
        $newUp = @($nowIds | Where-Object { $oldIds -notcontains $_ }).Count -gt 0

        if ($oldGone -and -not $legs.close.Pass) {
            $legs.close = @{ Pass = $true; Note = 'the running copy ended during the update install' }
        }
        if ($update.HasExited -and $null -eq $setupGoneAt) { $setupGoneAt = Get-Date }
        if ($update.HasExited -and $oldGone -and -not $legs.install.Pass) {
            $exeNow = Find-InstalledExe
            if ($update.ExitCode -eq 0 -and $exeNow) {
                $legs.install = @{ Pass = $true; Note = 'the new Setup exited 0 and the installed exe stands' }
            } elseif ($update.ExitCode -ne 0) {
                $legs.install = @{ Pass = $false; Note = "the new Setup exited with code $($update.ExitCode)" }
            }
        }
        if ($legs.close.Pass -and $newUp -and -not $legs.launch.Pass) {
            $legs.launch = @{ Pass = $true; Note = 'a MuseDesktop process with a new id runs after the install' }
        }
        if ($legs.close.Pass -and $legs.install.Pass -and $legs.launch.Pass) { break }
        # If the Setup is long gone and no launch came, stop waiting.
        if ($setupGoneAt -and ((Get-Date) - $setupGoneAt).TotalSeconds -gt 120 -and -not $legs.launch.Pass) { break }
        Start-Sleep -Seconds 5
    }

    if (-not $legs.close.Pass) {
        $legs.close.Note = 'a process from the first run still lived at the end of the window'
    }
    if (-not $legs.install.Pass -and $legs.install.Note -eq 'not reached') {
        $legs.install.Note = 'the new Setup did not reach a clean finish in the window'
    }
    if (-not $legs.launch.Pass) {
        $legs.launch.Note = 'no MuseDesktop process with a new id ran after the install'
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
    # Leave no app running on the runner.
    Get-Process -Name 'MuseDesktop' -ErrorAction SilentlyContinue |
        Stop-Process -Force -ErrorAction SilentlyContinue
}

if ($legs.close.Pass -and $legs.install.Pass -and $legs.launch.Pass) { exit 0 }
exit 1
