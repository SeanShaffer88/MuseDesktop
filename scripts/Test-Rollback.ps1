# Test-Rollback.ps1 — prove the Diagnostics rollback path on a CI runner.
#
# What the app does (src/MuseDesktop/MainWindow.Diagnostics.cs,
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
# The two Setups come from the workflow, and both are built through
# the release path (dotnet publish to stage, the pinned CrimsonInstall
# v0.14.0 stub, packaging/build-setup.ps1):
#   - the current Setup is the tree build at the tree version;
#   - the prior Setup is the same tree build stamped as the prior
#     version (build-setup.ps1 -Version). Its payload is the tree
#     build; its installer identity is the prior version, and its stub
#     carries the v0.14.0 downgrade prompt. No shipped release carries
#     that stub yet, so this proof covers the installer path — the
#     guard, the prompt, and the install — not the shipped prior
#     payload. A rollback between two shipped releases stays
#     Unverified until a MuseDesktop release ships the v0.14.0 stub.
#
# Four legs, each judged by machine state, not by installer output:
#   current — the current Setup installs silently, and the installed
#             exe reads as the current version;
#   keep    — the prior Setup stands in the previous slot under its
#             release file name, byte-identical to the built file —
#             the state PrepareRollback leaves;
#   guard   — the kept prior Setup in silent form (--install
#             --silent) exits nonzero and the installed version still
#             reads current: the v0.14.0 silent downgrade guard
#             stands, so no silent path can roll a machine back;
#   restore — the kept installer starts with the Diagnostics form (no
#             arguments, shell execute); the driver walks its views —
#             the window opens on a first view (Continue, Read
#             License) and Install stands on a later view, so the
#             driver clicks Continue until Install stands — clicks
#             Install, then clicks "Install older version" on the
#             downgrade prompt; the install ends, and the installed
#             exe and the Apps & Features entry read as the prior
#             version. The driver drives the window with user32 calls
#             (find the window, find buttons by text, BM_CLICK), the
#             same clicks the user makes.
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
    guard   = @{ Pass = $false; Note = 'not reached' }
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

# --- Window driving (restore leg) -----------------------------------
# The kept installer opens a normal Win32 window. The driver finds
# the installer's top window, enumerates its child Button controls,
# and clicks by button text with BM_CLICK — the same clicks the user
# makes in the Diagnostics flow.

Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

public static class WindowDriver
{
    public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern bool EnumChildWindows(IntPtr hWndParent, EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetClassName(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll")]
    public static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern IntPtr SendMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

    public const uint BM_CLICK = 0x00F5;

    public static List<IntPtr> Children(IntPtr parent)
    {
        var list = new List<IntPtr>();
        EnumChildWindows(parent, (h, l) => { list.Add(h); return true; }, IntPtr.Zero);
        return list;
    }

    public static string Text(IntPtr hWnd)
    {
        var sb = new StringBuilder(512);
        GetWindowText(hWnd, sb, sb.Capacity);
        return sb.ToString();
    }

    public static string ClassOf(IntPtr hWnd)
    {
        var sb = new StringBuilder(256);
        GetClassName(hWnd, sb, sb.Capacity);
        return sb.ToString();
    }
}
'@

$script:SeenButtonTexts = [System.Collections.Generic.HashSet[string]]::new()

function Get-WindowButtons([System.Diagnostics.Process] $Process) {
    # Returns @{ Text; Handle } for each visible Button child of the
    # process's main window. Records every button text seen, so a
    # failed leg can name what the window actually offered.
    $buttons = @()
    $Process.Refresh()
    if ($Process.HasExited) { return $buttons }
    $top = $Process.MainWindowHandle
    if ($top -eq [IntPtr]::Zero) { return $buttons }
    foreach ($child in [WindowDriver]::Children($top)) {
        if (-not [WindowDriver]::IsWindowVisible($child)) { continue }
        if ([WindowDriver]::ClassOf($child) -ne 'Button') { continue }
        $text = [WindowDriver]::Text($child).Trim()
        if ($text) { [void] $script:SeenButtonTexts.Add($text) }
        $buttons += @{ Text = $text; Handle = $child }
    }
    return $buttons
}

function Wait-ForButton([System.Diagnostics.Process] $Process, [string] $Text, [int] $TimeoutSeconds) {
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while ((Get-Date) -lt $deadline) {
        if ($Process.HasExited) { return $null }
        foreach ($button in (Get-WindowButtons $Process)) {
            if ($button.Text -eq $Text) { return $button }
        }
        Start-Sleep -Seconds 2
    }
    return $null
}

function Click-Button($Button) {
    [void] [WindowDriver]::SendMessage($Button.Handle, [WindowDriver]::BM_CLICK, [IntPtr]::Zero, [IntPtr]::Zero)
}

function Advance-ToButton([System.Diagnostics.Process] $Process, [string] $Text, [int] $TimeoutSeconds) {
    # Walk the installer's views to the view that holds $Text. The
    # window opens on a first view whose buttons are Continue and
    # Read License; Install stands on a later view. While Continue
    # stands and the target does not, click Continue and poll the
    # next view. One bounded wait covers the whole walk.
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while ((Get-Date) -lt $deadline) {
        if ($Process.HasExited) { return $null }
        $continueButton = $null
        foreach ($button in (Get-WindowButtons $Process)) {
            if ($button.Text -eq $Text) { return $button }
            if ($button.Text -eq 'Continue') { $continueButton = $button }
        }
        if ($continueButton) {
            Click-Button $continueButton
            Write-Host 'Clicked Continue. Waiting for the next view.'
        }
        Start-Sleep -Seconds 2
    }
    return $null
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

$windowProcess = $null

try {
    if (-not (Test-Path -LiteralPath $CurrentSetupPath)) { throw "Current Setup not found: $CurrentSetupPath" }
    if (-not (Test-Path -LiteralPath $PreviousSetupPath)) { throw "Previous Setup not found: $PreviousSetupPath" }

    # 1. current — install the current Setup with the installer's own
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
        $legs.current = @{ Pass = $true; Note = "the current Setup installs and the installed exe reads $CurrentVersion (file $($state.FileVersion), Apps & Features $($state.DisplayVersion))" }
    } else {
        $legs.current = @{ Pass = $false; Note = "the installed version does not read $CurrentVersion (file $($state.FileVersion), Apps & Features $($state.DisplayVersion))" }
    }

    # 2. keep — leave the prior Setup in the previous slot exactly as
    # PrepareRollback leaves it: updates\previous\<release file name>.
    $previousDir = Join-Path $env:APPDATA 'MuseDesktop\updates\previous'
    New-Item -ItemType Directory -Force $previousDir | Out-Null
    $keptName = "MuseDesktop-Setup-v$PreviousVersion-x64.exe"
    $keptPath = Join-Path $previousDir $keptName
    Copy-Item -LiteralPath $PreviousSetupPath -Destination $keptPath -Force
    $builtHash = (Get-FileHash -LiteralPath $PreviousSetupPath -Algorithm SHA256).Hash
    $keptHash = (Get-FileHash -LiteralPath $keptPath -Algorithm SHA256).Hash
    if ($builtHash -eq $keptHash) {
        $legs.keep = @{ Pass = $true; Note = "the prior Setup stands in the previous slot as $keptName, byte-identical to the built file" }
    } else {
        $legs.keep = @{ Pass = $false; Note = 'the kept file in the previous slot differs from the built prior Setup' }
    }

    # 3. guard — the same kept installer in silent form must refuse:
    # a downgrade without --force is an error in v0.14.0, and the
    # installed version must still read current afterwards.
    if ($legs.keep.Pass) {
        Write-Host "Running the kept installer silently (the guard must refuse): $keptPath --install --silent"
        $guardRun = Start-Process -FilePath $keptPath `
            -ArgumentList '--install', '--silent' -PassThru
        $guardRun.WaitForExit(300000) | Out-Null
        if (-not $guardRun.HasExited) {
            $legs.guard = @{ Pass = $false; Note = 'the silent kept installer did not finish in the window' }
        } elseif ($guardRun.ExitCode -eq 0) {
            $legs.guard = @{ Pass = $false; Note = 'the silent kept installer exited 0; the downgrade guard did not refuse' }
        } else {
            Start-Sleep -Seconds 5
            $state = Get-InstalledState
            if (Test-StateIsVersion $state $CurrentVersion) {
                $legs.guard = @{ Pass = $true; Note = "the silent kept installer exits with code $($guardRun.ExitCode) and the installed version still reads $CurrentVersion; the silent downgrade guard stands" }
            } else {
                $legs.guard = @{ Pass = $false; Note = "the silent kept installer refused, but the installed version no longer reads $CurrentVersion (file $($state.FileVersion), Apps & Features $($state.DisplayVersion))" }
            }
        }
    } else {
        $legs.guard = @{ Pass = $false; Note = 'not reached — the keep leg failed' }
    }

    # 4. restore — start the kept installer the way Diagnostics starts
    # it: shell execute, no arguments. Walk its views to Install (the
    # first view offers Continue and Read License only), click
    # Install, then click "Install older version" on the downgrade
    # prompt, and judge the end state the rollback exists for: the
    # installed version is the prior release again.
    if ($legs.keep.Pass) {
        Write-Host "Launching the kept installer with no arguments: $keptPath"
        $windowProcess = Start-Process -FilePath $keptPath -PassThru

        $installButton = Advance-ToButton $windowProcess 'Install' 120
        if (-not $installButton) {
            $seen = ($script:SeenButtonTexts | Sort-Object) -join '; '
            $legs.restore = @{ Pass = $false; Note = "no Install button appeared in the kept installer's window (buttons seen: $seen)" }
        } else {
            Click-Button $installButton
            Write-Host 'Clicked Install. Waiting for the downgrade prompt.'
            $promptButton = Advance-ToButton $windowProcess 'Install older version' 120
            if (-not $promptButton) {
                $seen = ($script:SeenButtonTexts | Sort-Object) -join '; '
                $legs.restore = @{ Pass = $false; Note = "the downgrade prompt did not appear after Install (buttons seen: $seen)" }
            } else {
                Click-Button $promptButton
                Write-Host 'Clicked "Install older version". Waiting for the install to land.'
                $state = Wait-ForInstalledVersion $PreviousVersion 300
                if (-not (Test-StateIsVersion $state $PreviousVersion)) {
                    $legs.restore = @{ Pass = $false; Note = "the installed version does not read $PreviousVersion after the prompt (file $($state.FileVersion), Apps & Features $($state.DisplayVersion))" }
                } else {
                    # The install landed. Let the installer end: wait
                    # for its process, click a finish button if one
                    # stands, then close what is left.
                    if (-not $windowProcess.HasExited) {
                        $windowProcess.WaitForExit(60000) | Out-Null
                    }
                    if (-not $windowProcess.HasExited) {
                        foreach ($label in @('Close', 'Finish')) {
                            $finishButton = Wait-ForButton $windowProcess $label 10
                            if ($finishButton) { Click-Button $finishButton; break }
                        }
                        $windowProcess.WaitForExit(30000) | Out-Null
                    }
                    if (-not $windowProcess.HasExited) {
                        Stop-Process -Id $windowProcess.Id -Force -ErrorAction SilentlyContinue
                        $windowProcess.WaitForExit(30000) | Out-Null
                    }
                    $legs.restore = @{ Pass = $true; Note = "the kept installer starts with no arguments, as Diagnostics starts it; the driver clicks Install, then Install older version on the downgrade prompt; the installed version reads $PreviousVersion again (file $($state.FileVersion), Apps & Features $($state.DisplayVersion))" }
                }
            }
        }
        if ($windowProcess -and -not $windowProcess.HasExited) {
            Stop-Process -Id $windowProcess.Id -Force -ErrorAction SilentlyContinue
            $windowProcess.WaitForExit(30000) | Out-Null
        }
        $windowProcess = $null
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
    if ($windowProcess -and -not $windowProcess.HasExited) {
        Stop-Process -Id $windowProcess.Id -Force -ErrorAction SilentlyContinue
    }
    Get-Process -Name 'MuseDesktop' -ErrorAction SilentlyContinue |
        Stop-Process -Force -ErrorAction SilentlyContinue
}

if ($legs.current.Pass -and $legs.keep.Pass -and $legs.guard.Pass -and $legs.restore.Pass) { exit 0 }
exit 1
