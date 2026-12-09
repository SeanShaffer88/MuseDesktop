# Run-LaunchBaseline.ps1 - the launch-baseline driver.
#
# Starts the published app headless (--smoke-test) a fixed number of
# times against the current profile. Each start writes one launch
# measurement line to run.log. The script then runs tools/BaselineTool
# on that log and prints the summary block to the job log and, under
# GitHub Actions, to the job summary.
#
# The job never fails on the numbers themselves. It fails only when
# the harness breaks: the app exits nonzero, a start times out, or a
# start writes no measurement line. A baseline over fewer launches
# than the count below would be a false record, so the line count is
# a hard check.
#
# Usage:
#   pwsh -File scripts/Run-LaunchBaseline.ps1 -ExePath publish/win-x64/MuseDesktop.exe
#   [-LogPath <run.log>] [-ToolProject tools/BaselineTool]

[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$ExePath,
    [string]$LogPath = (Join-Path $env:APPDATA "MuseDesktop\logs\run.log"),
    [string]$ToolProject = "tools/BaselineTool"
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

# The launch count lives here and nowhere else. The baseline doc and
# the workflow both take the count from this run.
$LaunchCount = 10
$LaunchTimeoutMs = 120000

function Get-MeasurementLineCount([string]$Path) {
    if (-not (Test-Path $Path)) { return 0 }
    return @(Get-Content $Path | Where-Object { $_ -match "Launch measurement:" }).Count
}

if (-not (Test-Path $ExePath)) { throw "The published exe does not stand at $ExePath." }

$before = Get-MeasurementLineCount $LogPath
for ($i = 1; $i -le $LaunchCount; $i++) {
    $p = Start-Process -FilePath $ExePath -ArgumentList "--smoke-test" -PassThru
    if (-not $p.WaitForExit($LaunchTimeoutMs)) {
        $p.Kill()
        throw "Launch $i of $LaunchCount timed out."
    }
    if ($p.ExitCode -ne 0) { throw "Launch $i of $LaunchCount exited with code $($p.ExitCode)." }
    Write-Host "Launch $i of $LaunchCount done."
}

$after = Get-MeasurementLineCount $LogPath
$gained = $after - $before
if ($gained -ne $LaunchCount) {
    throw "The log gained $gained launch measurement lines, not $LaunchCount. The baseline would rest on the wrong count."
}

$block = dotnet run --project $ToolProject -- $LogPath
if ($LASTEXITCODE -ne 0) { throw "The baseline tool failed on $LogPath." }
$block | Write-Host
if ($env:GITHUB_STEP_SUMMARY) {
    "## Launch baseline (CI, $LaunchCount launches)" >> $env:GITHUB_STEP_SUMMARY
    $block >> $env:GITHUB_STEP_SUMMARY
}
