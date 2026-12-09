# Test-FirstRun.ps1 — prove the first-run path on a CI runner: a
# fresh profile's first launch fires the path and writes its
# completion to disk; a second launch skips the path.
#
# The first-run flow stood Unverified: the trigger (the shell reads
# !FirstRunCompleted at startup) and the completion (the wizard's
# exit records the flag and saves) had no CI proof, because the
# wizard is a modal window — a headless run can neither show it nor
# click Save or Skip, and the normal launch reads the trigger only
# after the main window stands. So the app runs with
# --first-run-test: the same load, the same trigger decision, and
# CompleteFirstRun — the code the wizard's exit runs — on a straight
# line, one run.log line per step, then exit. The proof reads the
# lines and the settings file.
#
# The data root is a fresh, empty folder, handed to the app through
# MUSEDESKTOP_HOME (the AppPaths test hook, which outranks every
# other root rule): no settings file stands in it before the first
# run, so the first run is a true first run. The driver deletes the
# folder first if a prior attempt left one, so the fresh leg never
# passes on leftovers.
#
# Legs, each judged by machine state:
#   fresh  — no settings.json stands in the fresh home before run 1;
#   first  — run 1 exits 0, and run.log names the first-run path
#            firing;
#   done   — settings.json stands after run 1, at schema 2 with
#            firstRunCompleted true, and run.log names the
#            completion standing on disk;
#   second — run 2 exits 0, run.log's new lines name the path NOT
#            firing, and the settings file still reads schema 2
#            with firstRunCompleted true.
# One line per leg goes to the console and to the job summary.
#
# Usage: pwsh -File scripts/Test-FirstRun.ps1 `
#          -ExePath stage/MuseDesktop.exe -HomeDir <fresh folder>
# Exit 0 = all four legs pass. Exit 1 = a leg failed; the lines say which.

param(
    [Parameter(Mandatory = $true)]
    [string] $ExePath,

    [Parameter(Mandatory = $true)]
    [string] $HomeDir
)

$ErrorActionPreference = 'Stop'

$legs = [ordered]@{
    fresh  = @{ Pass = $false; Note = 'not reached' }
    first  = @{ Pass = $false; Note = 'not reached' }
    done   = @{ Pass = $false; Note = 'not reached' }
    second = @{ Pass = $false; Note = 'not reached' }
}

function Read-Settings([string] $Path) {
    if (-not (Test-Path -LiteralPath $Path)) { return $null }
    try {
        return Get-Content -LiteralPath $Path -Raw | ConvertFrom-Json
    } catch {
        return $null
    }
}

function Write-Result {
    $lines = [System.Collections.Generic.List[string]]::new()
    $lines.Add('## First run proof')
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
    if (-not (Test-Path -LiteralPath $ExePath)) { throw "Exe not found: $ExePath" }
    $exe = (Resolve-Path -LiteralPath $ExePath).Path
    $MdHome = [System.IO.Path]::GetFullPath($HomeDir)

    # 0. A truly fresh home: drop any prior attempt's folder, so the
    # fresh leg judges this run's state, never leftovers.
    if (Test-Path -LiteralPath $MdHome) {
        Remove-Item -LiteralPath $MdHome -Recurse -Force
    }
    $settingsPath = Join-Path $MdHome 'settings.json'
    $logPath = Join-Path $MdHome 'logs\run.log'

    # 1. Fresh: no settings file stands before the first run.
    if (-not (Test-Path -LiteralPath $settingsPath)) {
        $legs.fresh = @{ Pass = $true; Note = 'no settings file stands in the fresh app data root before the first run' }
    } else {
        throw "A settings file already stands at $settingsPath before the first run."
    }

    # Both runs aim at the fresh home through the AppPaths test hook.
    $env:MUSEDESKTOP_HOME = $MdHome
    $exeDir = Split-Path -Parent $exe

    # 2. First: run 1 fires the path and exits clean.
    $run1 = Start-Process -FilePath $exe -ArgumentList '--first-run-test' `
        -WorkingDirectory $exeDir -PassThru
    if (-not $run1.WaitForExit(300000)) {
        $run1.Kill()
        throw 'The first headless run did not exit within 300 seconds.'
    }
    Write-Host "The first run exited with code $($run1.ExitCode)."
    if (-not (Test-Path -LiteralPath $logPath)) { throw "No run.log stands at $logPath after the first run." }
    $logLines1 = @(Get-Content -LiteralPath $logPath)
    $logText1 = $logLines1 -join "`n"
    if ($run1.ExitCode -eq 0 -and
        $logText1.Contains('First-run test:') -and
        $logText1.Contains('the first-run path fires')) {
        $legs.first = @{ Pass = $true; Note = 'the first run exits 0 and run.log names the first-run path firing' }
    } else {
        $legs.first = @{ Pass = $false; Note = "the first run exited $($run1.ExitCode) and run.log holds no line naming the path firing — the log names the cause" }
    }

    # 3. Done: the completion stands on disk — the file the run
    # created reads schema 2 with the flag true, and the mode's
    # read-back line stands in run.log.
    $after1 = Read-Settings $settingsPath
    if ($after1 -and $after1.schemaVersion -eq 2 -and $after1.firstRunCompleted -eq $true -and
        $logText1.Contains('completion stands on disk')) {
        $legs.done = @{ Pass = $true; Note = 'the settings file the first run created reads schema 2 with firstRunCompleted true, and run.log names the completion standing on disk' }
    } elseif (-not $after1) {
        $legs.done = @{ Pass = $false; Note = 'no readable settings file stands after the first run' }
    } else {
        $legs.done = @{ Pass = $false; Note = "the settings file reads schema $($after1.schemaVersion) with firstRunCompleted $($after1.firstRunCompleted) after the first run" }
    }

    # 4. Second: run 2 skips the path; the flag stands.
    $run2 = Start-Process -FilePath $exe -ArgumentList '--first-run-test' `
        -WorkingDirectory $exeDir -PassThru
    if (-not $run2.WaitForExit(300000)) {
        $run2.Kill()
        throw 'The second headless run did not exit within 300 seconds.'
    }
    Write-Host "The second run exited with code $($run2.ExitCode)."
    $logLines2 = @(Get-Content -LiteralPath $logPath)
    $newText = ($logLines2[$logLines1.Count..($logLines2.Count - 1)]) -join "`n"
    $after2 = Read-Settings $settingsPath
    if ($run2.ExitCode -eq 0 -and
        $newText.Contains('the first-run path does not fire') -and
        $after2 -and $after2.schemaVersion -eq 2 -and $after2.firstRunCompleted -eq $true) {
        $legs.second = @{ Pass = $true; Note = 'the second run exits 0, run.log names the first-run path not firing, and the settings file still reads schema 2 with firstRunCompleted true' }
    } else {
        $legs.second = @{ Pass = $false; Note = "the second run exited $($run2.ExitCode); its new log lines name no skip, or the settings file no longer reads schema 2 with firstRunCompleted true" }
    }
} catch {
    Write-Host "Proof setup failed: $($_.Exception.Message)"
    foreach ($name in $legs.Keys) {
        if (-not $legs[$name].Pass -and $legs[$name].Note -eq 'not reached') {
            $legs[$name].Note = "not reached — $($_.Exception.Message)"
        }
    }
} finally {
    Remove-Item Env:MUSEDESKTOP_HOME -ErrorAction SilentlyContinue
    Write-Result
    Get-Process -Name 'MuseDesktop' -ErrorAction SilentlyContinue |
        Stop-Process -Force -ErrorAction SilentlyContinue
}

if ($legs.fresh.Pass -and $legs.first.Pass -and $legs.done.Pass -and
    $legs.second.Pass) { exit 0 }
exit 1
