# Builds the MuseDesktop portable installer: MuseDesktopPortable_<version>.paf.exe.
#
# What a release hands out is two files: the setup program
# (packaging/build-setup.ps1) and this one, a PortableApps.com Format
# installer of the same payload. It replaces the portable zip the
# releases carried up to v2.5.3.
#
# This script is a thin wrapper. The build itself — the release-mode
# preflight, the builder-slot branding, the wizard run, the output
# name, and the read-back check — runs in the shared DevTools build
# script, vendored without edits in packaging/paf-tools/ at DevTools
# commit 34ad1cc4a76d6bfb50ed1f525cd0e71ba8383ec6 (see
# packaging/paf-tools/README.md and DECISIONS.md, 2026-12-08). What
# stays here is MuseDesktop's own work:
#
#   1. The pins. packaging/crimsoninstall.json names the
#      CrimsonInstall stub, the PortableApps.com Installer package,
#      and the PortableApps.com Launcher package, each with its size
#      and SHA-256. A file that is not the pinned one is deleted and
#      never run. The Installer and Launcher packages are NSIS
#      packages: the tools are taken out of them with 7-Zip (which a
#      windows-latest runner carries) and the packages themselves
#      are never run.
#   2. `paf-tree`: the pinned CrimsonInstall stub reads
#      packaging/installer.toml (its [paf] section is MuseDesktop's
#      part of it) and the payload folder, and makes the
#      PortableApps tree.
#   3. The tree is completed for MuseDesktop:
#      - portable.txt beside the payload exe (App\MuseDesktop), the
#        marker that puts the app in portable mode;
#      - App\AppInfo\installer.ini with the upgrade rule written
#        out: App and Other are replaced, Data is preserved
#        ([MainDirectories] RemoveAppDirectory=true,
#        RemoveDataDirectory=false, RemoveOtherDirectory=true —
#        the PortableApps.com defaults, stated so they are read,
#        not assumed);
#      - App\AppInfo\Launcher\MuseDesktopPortable.ini, the
#        PortableApps.com Launcher configuration: the launcher
#        saves and restores the two host registry keys the app
#        writes while running, so a portable copy leaves no
#        registry behind when it exits;
#      - the Data folder, created when paf-tree leaves it out (the
#        shared preflight fails a tree with no Data folder; the
#        folder is part of the documented layout);
#      - appinfo.ini's [Control] Start pointed at the launcher the
#        shared build is about to generate, not at the payload.
#      The app itself does the rest: in the package layout it
#      resolves its data root to the package's Data folder (Core
#      SettingsLocation.PortableAppsDataDir), so settings and the
#      WebView2 sign-in profiles live in Data and survive upgrades.
#   4. The shared build runs on the finished tree. Two seams are
#      worth naming:
#      - Branding: the wizard deletes any
#        Other\Source\PortableApps.comInstaller.bmp placed in the
#        tree and compiles the banner and icon in from its own
#        builder slot instead. The shared script brands a temp copy
#        of the extracted builder package with
#        assets/paf-installer-banner.bmp (328x628, 24-bit) and
#        src/MuseDesktop/muse.ico, each hash-checked after the
#        copy, and its read-back check proves the compiled
#        $PLUGINSDIR\modern-wizard.bmp in the built .paf.exe
#        hashes to the same banner. The launcher icon needs no
#        slot: the generator compiles App\AppInfo\appicon.ico —
#        checked below to be a byte copy of muse.ico — into the
#        launcher exe.
#      - The launcher: paf-tree fills the tree's root launcher
#        slot with a copy of the app exe. This wrapper deletes
#        that copy before the shared build. The shared script
#        generates the real launcher with the pinned Launcher
#        2.2.9 generator and checks that MuseDesktopPortable.exe
#        exists at the tree root afterwards — with the copy gone,
#        that check proves the generator ran. A leftover copy
#        would pass it with no launcher ever built, and the
#        package would ship with no PAL cleanup at all.
#
# Example (release pipeline):
#   packaging/build-paf.ps1 -PayloadDir stage -Version 2.6.0 `
#     -StubPath $stub -OutputDir release-assets

[CmdletBinding()]
param(
    # Folder whose CONTENTS are the payload (the dotnet publish output,
    # with MuseDesktop.exe at its root).
    [Parameter(Mandatory = $true)]
    [string]$PayloadDir,

    # Version to stamp. Defaults to the version in the shell csproj.
    [string]$Version,

    # The bundle-free CrimsonInstall Setup.exe (the release asset
    # doubles as the paf-tree tool). If it carries a bundle it is
    # stripped first.
    [Parameter(Mandatory = $true)]
    [string]$StubPath,

    # A copy of the PortableApps.com Installer package that is already
    # on this machine, to use instead of downloading one. It is held
    # to the same size and SHA-256.
    [string]$Package,

    # Where the built .paf.exe goes. Defaults to <repo>\release-assets.
    [string]$OutputDir
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

function Sha256([string]$path) {
    return (Get-FileHash -Algorithm SHA256 -LiteralPath $path).Hash.ToLowerInvariant()
}

# Run a program to the end with its output captured and a timeout:
# a windowed program is not waited for by PowerShell unless it is
# made to, and the official tools wait forever on a prompt when a
# tree is incomplete.
function Invoke-Program([string]$file, [string[]]$arguments, [int]$seconds = 600) {
    $psi = [System.Diagnostics.ProcessStartInfo]::new()
    $psi.FileName = $file
    foreach ($a in $arguments) { $psi.ArgumentList.Add($a) }
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.StandardOutputEncoding = [System.Text.Encoding]::UTF8
    $psi.StandardErrorEncoding = [System.Text.Encoding]::UTF8
    $psi.CreateNoWindow = $true
    $process = [System.Diagnostics.Process]::Start($psi)
    $stdout = $process.StandardOutput.ReadToEndAsync()
    $stderr = $process.StandardError.ReadToEndAsync()
    $finished = $process.WaitForExit($seconds * 1000)
    if (-not $finished) {
        try { $process.Kill($true) } catch { }
        return [pscustomobject]@{ Code = -1; Out = ""; Err = "timed out after $seconds s" }
    }
    $process.WaitForExit()
    return [pscustomobject]@{ Code = $process.ExitCode; Out = $stdout.Result; Err = $stderr.Result }
}

# Run CrimsonInstall with stdout/stderr redirected to files and a real
# exit code, parsing its JSON (the same fix as build-setup.ps1: the
# old pipe closed early in CI and failed steps that had succeeded).
function Invoke-CrimsonJson([string]$tool, [string[]]$arguments) {
    $tag = [guid]::NewGuid().ToString('N')
    $stdoutPath = Join-Path ([IO.Path]::GetTempPath()) "crimson-$tag.out"
    $stderrPath = Join-Path ([IO.Path]::GetTempPath()) "crimson-$tag.err"
    try {
        $argLine = ($arguments | ForEach-Object { '"' + $_ + '"' }) -join ' '
        $proc = Start-Process -FilePath $tool -ArgumentList $argLine -Wait -PassThru -NoNewWindow -RedirectStandardOutput $stdoutPath -RedirectStandardError $stderrPath
        $raw = Get-Content -LiteralPath $stdoutPath -Raw
        if ($proc.ExitCode -ne 0) {
            $errText = Get-Content -LiteralPath $stderrPath -Raw
            throw "CrimsonInstall $($arguments[0]) failed (exit $($proc.ExitCode)): $errText $raw"
        }
        if (-not $raw) { throw "CrimsonInstall $($arguments[0]) produced no output" }
        return ($raw | ConvertFrom-Json)
    } finally {
        Remove-Item -LiteralPath $stdoutPath, $stderrPath -Force -ErrorAction SilentlyContinue
    }
}

# Download one pinned file, or take the copy that is already here, and
# hold it to the pin either way. A file that is not the pinned one is
# deleted and the script stops: it is somebody else's program, and it
# is not run.
function Get-Pinned([string]$name, [string]$url, [long]$size, [string]$sha256, [string]$dest, [string]$local) {
    if ($local) {
        Copy-Item -LiteralPath (Resolve-Path $local).Path -Destination $dest
        Write-Host "  taken from $local"
    } else {
        for ($attempt = 1; $attempt -le 4 -and -not (Test-Path -LiteralPath $dest); $attempt++) {
            try {
                Invoke-WebRequest -Uri $url -OutFile $dest -UseBasicParsing -MaximumRedirection 5
                Write-Host "  downloaded from $url"
            } catch {
                Write-Host "  attempt ${attempt}: $($_.Exception.Message)"
                Remove-Item -LiteralPath $dest -Force -ErrorAction SilentlyContinue
                Start-Sleep -Seconds (5 * $attempt)
            }
        }
    }
    if (-not (Test-Path -LiteralPath $dest)) {
        throw "$name could not be downloaded from $url"
    }
    $gotSize = (Get-Item -LiteralPath $dest).Length
    $gotSum = Sha256 $dest
    Write-Host "  $gotSize bytes, sha256 $gotSum"
    if ($gotSize -ne $size -or $gotSum -ne $sha256) {
        Remove-Item -LiteralPath $dest -Force -ErrorAction SilentlyContinue
        throw "That is not the file packaging/crimsoninstall.json names ($size bytes, sha256 $sha256). It was not run."
    }
}

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path

if (-not $Version) {
    $Version = ([xml](Get-Content (Join-Path $repoRoot 'src/MuseDesktop/MuseDesktop.csproj'))).SelectSingleNode('//Version').InnerText
    if (-not $Version) { throw 'Could not read the version from src/MuseDesktop/MuseDesktop.csproj.' }
}
if ($Version -notmatch '^\d+\.\d+\.\d+$') { throw "The version is '$Version', not three numbers" }
$padded = "$Version.0"
$pafName = "MuseDesktopPortable_$Version.paf.exe"
Write-Host "=== portable installer: MuseDesktop $Version ==="

$PayloadDir = (Resolve-Path $PayloadDir).Path
if (-not (Test-Path (Join-Path $PayloadDir 'MuseDesktop.exe'))) {
    throw "Payload $PayloadDir does not contain MuseDesktop.exe — pass the dotnet publish folder."
}
$carried = @(Get-ChildItem -LiteralPath $PayloadDir -Recurse -File -Force).Count
$StubPath = (Resolve-Path $StubPath).Path
if (-not $OutputDir) { $OutputDir = Join-Path $repoRoot 'release-assets' }
New-Item -ItemType Directory -Force $OutputDir | Out-Null
$OutputDir = (Resolve-Path $OutputDir).Path

$pins = Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot 'crimsoninstall.json') | ConvertFrom-Json

$work = Join-Path ([IO.Path]::GetTempPath()) "musedesktop-paf-$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Force $work | Out-Null
try {
    # ---- CrimsonInstall: the pinned stub, checked, bundle-free --------
    Write-Host "--- CrimsonInstall $($pins.crimsoninstall.version): $($pins.crimsoninstall.asset)"
    $stubSize = (Get-Item -LiteralPath $StubPath).Length
    $stubSum = Sha256 $StubPath
    Write-Host "  $stubSize bytes, sha256 $stubSum"
    if ($stubSize -ne [long]$pins.crimsoninstall.size -or $stubSum -ne $pins.crimsoninstall.sha256) {
        throw "The stub is not the pinned CrimsonInstall file ($($pins.crimsoninstall.size) bytes, sha256 $($pins.crimsoninstall.sha256)). It was not run."
    }
    $tool = $StubPath
    $stubInfo = Invoke-CrimsonJson $tool @('inspect', $StubPath, '--json')
    if ($stubInfo.bundle) {
        $cleanStub = Join-Path $work 'stub.exe'
        $r = Invoke-Program $tool @('strip', $StubPath, '--out', $cleanStub) 120
        if ($r.Code -ne 0) { throw "strip failed for stub $StubPath (exit $($r.Code)): $($r.Err)" }
        $tool = $cleanStub
    }

    # ---- the PortableApps.com tools, out of their packages ------------
    $sevenZip = $null
    foreach ($candidate in @("C:\Program Files\7-Zip\7z.exe", "C:\Program Files (x86)\7-Zip\7z.exe")) {
        if (Test-Path -LiteralPath $candidate) { $sevenZip = $candidate; break }
    }
    if (-not $sevenZip) {
        $found = Get-Command '7z.exe' -ErrorAction SilentlyContinue
        if ($found) { $sevenZip = $found.Source }
    }
    if (-not $sevenZip) {
        throw '7-Zip is not on this machine, and the PortableApps.com tools are taken out of their packages with nothing else. A windows-latest runner carries it.'
    }

    # The Installer package, extracted unbranded: the shared build
    # brands its own temp copy of this folder (its builder slot is
    # where the banner and icon go — never the tree, and never this
    # extraction, which stays stock so the swap stays provable).
    $pin = $pins.portableapps_installer
    $pkgDir = Join-Path $work 'portableapps'
    New-Item -ItemType Directory -Force $pkgDir | Out-Null
    $pkg = Join-Path $pkgDir $pin.asset
    Write-Host "--- PortableApps.com Installer $($pin.version): $($pin.asset)"
    Get-Pinned $pin.asset $pin.url ([long]$pin.size) $pin.sha256 $pkg $Package
    $builderDir = Join-Path $pkgDir 'builder'
    Write-Host "--- take the builder out of its package: $sevenZip"
    $r = Invoke-Program $sevenZip @('x', '-y', "-o$builderDir", $pkg) 120
    if ($r.Code -ne 0) { throw "7-Zip could not open the package (exit $($r.Code)): $($r.Out) $($r.Err)" }
    $builderExe = Join-Path $builderDir 'PortableApps.comInstaller.exe'
    if (-not (Test-Path -LiteralPath $builderExe)) {
        throw "The package holds no PortableApps.comInstaller.exe at its root."
    }
    Write-Host "  builder: $((Get-Item -LiteralPath $builderExe).Length) bytes"

    # The Launcher package, extracted the same way: the shared build
    # runs the generator inside it on the finished tree.
    $launcherPin = $pins.portableapps_launcher
    $launcherDir = Join-Path $work 'portableapps-launcher'
    New-Item -ItemType Directory -Force $launcherDir | Out-Null
    $launcherPkg = Join-Path $launcherDir $launcherPin.asset
    Write-Host "--- PortableApps.com Launcher $($launcherPin.version): $($launcherPin.asset)"
    Get-Pinned $launcherPin.asset $launcherPin.url ([long]$launcherPin.size) $launcherPin.sha256 $launcherPkg $null
    $launcherBuilderDir = Join-Path $launcherDir 'builder'
    $r = Invoke-Program $sevenZip @('x', '-y', "-o$launcherBuilderDir", $launcherPkg) 120
    if ($r.Code -ne 0) { throw "7-Zip could not open the Launcher package (exit $($r.Code)): $($r.Out) $($r.Err)" }
    if (-not (Test-Path -LiteralPath (Join-Path $launcherBuilderDir 'PortableApps.comLauncherGenerator.exe'))) {
        throw "The Launcher package holds no PortableApps.comLauncherGenerator.exe at its root."
    }

    # ---- the tree ---------------------------------------------------
    # Stage the manifest with the files it names (license_file and
    # icon_file resolve relative to the manifest at tree time), exactly
    # as build-setup.ps1 stages them for pack.
    $stage = Join-Path $work 'manifest'
    New-Item -ItemType Directory -Force $stage | Out-Null
    Copy-Item (Join-Path $PSScriptRoot 'installer.toml') $stage
    Copy-Item (Join-Path $repoRoot 'LICENSE') $stage
    Copy-Item (Join-Path $repoRoot 'src/MuseDesktop/muse.ico') $stage

    $tree = Join-Path $work 'MuseDesktopPortable'
    Write-Host '--- paf-tree'
    $made = Invoke-CrimsonJson $tool @(
        'paf-tree', '--manifest', (Join-Path $stage 'installer.toml'),
        '--payload', $PayloadDir, '--out', $tree,
        '--version', $Version, '--json')
    $problems = New-Object System.Collections.Generic.List[string]
    if ($made.ok -ne $true) { $problems.Add('paf-tree did not say ok') }
    if ($made.appid -cne 'MuseDesktopPortable') { $problems.Add("paf-tree built appid '$($made.appid)', not MuseDesktopPortable") }
    if ($made.package_version -cne $padded) { $problems.Add("paf-tree reports package version '$($made.package_version)'; $pafName was packed for $padded") }
    if ([int]$made.payload_files -ne $carried) { $problems.Add("paf-tree reports $($made.payload_files) payload files; the folder holds $carried") }
    if ($problems.Count -gt 0) { throw "The portable tree failed verification: $($problems -join '; ')." }

    # ---- complete the tree for MuseDesktop -------------------------
    Write-Host '--- complete the tree'
    $payloadInTree = Join-Path $tree 'App\MuseDesktop'
    if (-not (Test-Path (Join-Path $payloadInTree 'MuseDesktop.exe'))) {
        throw "The tree holds no payload exe at App\MuseDesktop\MuseDesktop.exe."
    }
    # The portable marker beside the payload exe: portable mode on,
    # and — with the package layout — the data root is the package's
    # Data folder (Core SettingsLocation.PortableAppsDataDir).
    [System.IO.File]::WriteAllText((Join-Path $payloadInTree 'portable.txt'),
        "MuseDesktop portable package: settings and sign-in profiles live in the package's Data folder.`r`n")
    # The upgrade rule, written out (the PortableApps.com defaults):
    # App and Other are replaced on upgrade, Data is preserved.
    $installerIni = Join-Path $tree 'App\AppInfo\installer.ini'
    if (Test-Path -LiteralPath $installerIni) {
        throw "paf-tree already wrote App\AppInfo\installer.ini; refusing to overwrite it blindly."
    }
    [System.IO.File]::WriteAllText($installerIni,
        "[MainDirectories]`r`nRemoveAppDirectory=true`r`nRemoveDataDirectory=false`r`nRemoveOtherDirectory=true`r`n")

    # The PortableApps.com Launcher configuration. The app itself
    # keeps settings + WebView2 profiles in the package Data folder,
    # so no file redirection is needed here — what the launcher owns
    # is the host registry the app writes while it runs:
    #   - HKCU\Software\Classes\musedesktop, the musedesktop://
    #     protocol registration (the app's own key, written by the
    #     Settings toggle; the app never touches another program's
    #     registration there);
    #   - HKCU\...\CurrentVersion\Run, which holds the
    #     "Start with Windows" value while the toggle is on.
    # [RegistryKeys] saves each key before launch and restores it on
    # exit — a key that did not exist before is removed. The Run key
    # is shared with every other program's startup entries, so saving
    # the whole key is the only way the launcher can remove our one
    # value on exit; the trade-off is that another program adding a
    # Run entry while MuseDesktop runs would have that entry reverted
    # on exit. [RegistryCleanupIfEmpty] then removes the protocol key
    # itself when nothing is left in it.
    # Deliberately NOT set: SinglePortableAppInstance — the launcher
    # would show an "already running" error instead of handing the
    # second launch to the running instance, which would break the
    # app's own single-instance activation (musedesktop:// links,
    # --profile, tray restore). The app's mutex already owns that.
    $launcherConfigDir = Join-Path $tree 'App\AppInfo\Launcher'
    New-Item -ItemType Directory -Force $launcherConfigDir | Out-Null
    $launcherIni = Join-Path $launcherConfigDir 'MuseDesktopPortable.ini'
    [System.IO.File]::WriteAllText($launcherIni,
        "; MuseDesktop PortableApps.com Launcher configuration.`r`n" +
        "; The app keeps its data in the package Data folder; this file`r`n" +
        "; owns only the host registry the app writes while running.`r`n" +
        "[Launch]`r`n" +
        "ProgramExecutable=MuseDesktop\MuseDesktop.exe`r`n" +
        "WaitForProgram=true`r`n" +
        "[Activate]`r`n" +
        "Registry=true`r`n" +
        "[RegistryKeys]`r`n" +
        "MuseDesktopProtocol=HKCU\Software\Classes\musedesktop`r`n" +
        "MuseDesktopRun=HKCU\Software\Microsoft\Windows\CurrentVersion\Run`r`n" +
        "[RegistryCleanupIfEmpty]`r`n" +
        "1=HKCU\Software\Classes\musedesktop`r`n")

    # The launcher icon is paf-tree's appicon.ico, which must be a
    # byte copy of the program icon — the generator compiles it into
    # the launcher exe (Icon in PortableApps.comLauncher.nsi).
    $iconHash = Sha256 (Join-Path $repoRoot 'src\MuseDesktop\muse.ico')
    $treeIcon = Join-Path $tree 'App\AppInfo\appicon.ico'
    if ((Sha256 $treeIcon) -ne $iconHash) {
        throw "App\AppInfo\appicon.ico is not muse.ico — the launcher would carry the wrong icon."
    }

    # The Data folder is part of the documented layout, and the
    # shared preflight fails a tree that has none. An empty folder
    # cannot ride in an archive, so paf-tree may leave it out; the
    # tree on disk must carry it before the build starts.
    $dataDir = Join-Path $tree 'Data'
    if (-not (Test-Path -LiteralPath $dataDir)) {
        New-Item -ItemType Directory -Force $dataDir | Out-Null
        Write-Host '  Data folder created (paf-tree left it out)'
    }

    # The Platform launches [Control] Start. paf-tree points it at
    # the payload exe; with a real launcher it must point at the
    # launcher instead, or PAL would never run. The installer only
    # requires the Start target to exist in the tree, and the root
    # launcher does once the shared build generates it.
    $appInfo = Join-Path $tree 'App\AppInfo\appinfo.ini'
    $appInfoText = [System.IO.File]::ReadAllText($appInfo)
    if (-not $appInfoText.Contains("Start=App\MuseDesktop\MuseDesktop.exe")) {
        throw "appinfo.ini does not carry the expected Start line; refusing to rewrite it blindly."
    }
    $appInfoText = $appInfoText.Replace("Start=App\MuseDesktop\MuseDesktop.exe", "Start=MuseDesktopPortable.exe")
    [System.IO.File]::WriteAllText($appInfo, $appInfoText)
    Write-Host "  appinfo: [Control] Start now points at the launcher"

    # paf-tree fills the root launcher slot with a copy of the app
    # exe; the launcher INI alone would do nothing with it. The
    # shared build generates the real PAL launcher at this path and
    # checks the file exists afterwards. Delete the copy first, so
    # that check proves the generator ran (see the header).
    $rootLauncherCopy = Join-Path $tree 'MuseDesktopPortable.exe'
    if (Test-Path -LiteralPath $rootLauncherCopy) {
        Remove-Item -LiteralPath $rootLauncherCopy -Force
        Write-Host '  root launcher copy removed; the shared build generates the real one'
    }

    # ---- the shared build --------------------------------------------
    # packaging/paf-tools/build-paf.ps1 (DevTools, pinned): it checks
    # the extracted builder against the tools-manifest pin, runs the
    # shared preflight on this tree in release mode, generates the
    # launcher, brands a temp copy of the builder with the banner
    # and icon below, runs the wizard under a timeout, normalizes
    # the output name to MuseDesktopPortable_<version>.paf.exe
    # beside the tree, and runs the shared read-back check on the
    # built file. On any failure it stops the build (exit 1).
    $pythonCmd = $null
    foreach ($candidate in @('python', 'py', 'python3')) {
        $found = Get-Command $candidate -ErrorAction SilentlyContinue
        if ($found) { $pythonCmd = $found.Source; break }
    }
    if (-not $pythonCmd) {
        throw 'Python 3 is not on this machine, and the shared preflight (check-package.py) runs on nothing else. A windows-latest runner carries it.'
    }
    $sharedBuild = Join-Path $PSScriptRoot 'paf-tools\build-paf.ps1'
    Write-Host '--- shared build (DevTools paf-tools, pinned)'
    & $sharedBuild -PackageDir $tree -InstallerDir $builderDir `
        -LauncherGeneratorDir $launcherBuilderDir `
        -Banner (Join-Path $repoRoot 'assets\paf-installer-banner.bmp') `
        -Icon (Join-Path $repoRoot 'src\MuseDesktop\muse.ico') `
        -SevenZip $sevenZip -Python $pythonCmd -BuildTimeoutSec 900

    $built = Join-Path $work $pafName
    if (-not (Test-Path -LiteralPath $built)) {
        throw "The shared build left no $pafName beside the tree."
    }
    $outFile = Join-Path $OutputDir $pafName
    Copy-Item -LiteralPath $built -Destination $outFile -Force
    Write-Host "Built $outFile"
    Write-Host "  size:   $((Get-Item -LiteralPath $outFile).Length) bytes"
    Write-Host "  sha256: $(Sha256 $outFile)"
}
finally {
    Remove-Item -Recurse -Force $work -ErrorAction SilentlyContinue
}
