# Builds the MuseDesktop portable installer: MuseDesktopPortable_<version>.paf.exe.
#
# What a release hands out is two files: the setup program
# (packaging/build-setup.ps1) and this one, a PortableApps.com Format
# installer of the same payload. It replaces the portable zip the
# releases carried up to v2.5.3. The steps:
#
#   1. The PortableApps.com Installer, the release pinned as
#      portableapps_installer in packaging/crimsoninstall.json. It is
#      downloaded (or taken from -Package), and it is used only if its
#      size and SHA-256 are the ones written there. What is downloaded
#      is an NSIS package of the builder, not the builder:
#      PortableApps.comInstaller.exe is taken out of it with 7-Zip
#      (which a windows-latest runner carries) and the package itself
#      is never run.
#   2. `paf-tree`: CrimsonInstall — the pinned stub the release
#      workflow already downloads, held to its pin in
#      packaging/crimsoninstall.json — reads packaging/installer.toml
#      (its [paf] section is MuseDesktop's part of it) and the payload
#      folder, and makes the PortableApps tree. Unlike Sift's script
#      this one does NOT pass --invoke-installer: two files must join
#      the tree first (step 3), so the builder is run separately.
#   3. The tree is completed for MuseDesktop:
#      - portable.txt beside the payload exe (App\MuseDesktop), the
#        marker that puts the app in portable mode;
#      - App\AppInfo\installer.ini with the upgrade rule written out:
#        App and Other are replaced, Data is preserved
#        ([MainDirectories] RemoveAppDirectory=true,
#        RemoveDataDirectory=false, RemoveOtherDirectory=true —
#        the PortableApps.com defaults, stated so they are read, not
#        assumed);
#      - App\AppInfo\Launcher\MuseDesktopPortable.ini, the
#        PortableApps.com Launcher configuration: the launcher
#        (step 3b) saves and restores the two host registry keys the
#        app writes while running, so a portable copy leaves no
#        registry behind when it exits;
#      - the real PortableApps.com Launcher binary (step 3b): the
#        pinned Launcher 2.2.9 generator compiles the launcher.ini
#        into MuseDesktopPortable.exe at the tree root, replacing
#        paf-tree's copy of the app exe, and appinfo.ini's
#        [Control] Start is pointed at it — the Platform launches
#        the launcher, not the payload directly.
#      The app itself does the rest: in the package layout it resolves
#      its data root to the package's Data folder (Core
#      SettingsLocation.PortableAppsDataDir), so settings and the
#      WebView2 sign-in profiles live in Data and survive upgrades.
#
# Branding (the trap the 2026-12-08 PAF-ONLY rule names): the
# PortableApps.com Installer wizard DELETES any
# Other\Source\PortableApps.comInstaller.bmp placed in the tree
# (InstallerWizard.nsi, "Remove any existing installer files").
# A loose bitmap in the tree is stripped, so the custom banner
# and the installer icon are wired through the one slot the
# wizard actually preserves: the wizard's own App\installer\
# files in the extracted builder package
# ($builderDir\App\installer\). Before the builder runs,
# PortableApps.comInstaller.bmp there is replaced with
# assets/paf-installer-banner.bmp (328x628, 24-bit — the exact size
# of the default the wizard ships) and PortableApps.comInstaller.ico
# with src/MuseDesktop/muse.ico. The wizard copies both into the
# tree's Other\Source and compiles that .nsi into the .paf.exe
# (InstallerWizard.nsi line 1379; MUI_WELCOMEFINISHPAGE_BITMAP
# and Icon in PortableApps.comInstaller.nsi) — compiled IN, not
# shipped as files: the generated installer never includes
# Other\Source in its payload, so no Other\Source\... file can
# ever be read back out of a built .paf.exe. The banner survives
# as an NSIS reserved file, which 7-Zip surfaces as
# $PLUGINSDIR\modern-wizard.bmp (verified against the official
# 3.9.26 package: that file is byte-identical to the source
# banner), and the icon as the installer's PE file icon. The
# preflight below checks those two places in the BUILT .paf.exe
# and compares hashes — checking the pre-build tree alone would
# not catch the wizard stripping them. The launcher icon needs
# no replacement: the generator compiles
# App\AppInfo\appicon.ico (paf-tree's copy of muse.ico) into
# the launcher exe (Icon in PortableApps.comLauncher.nsi).
#   4. The builder runs on the tree under a timeout (an incomplete
#      tree makes it wait forever on a prompt; the timeout turns that
#      into an error). The produced file is found on disk, not taken
#      from any report: exactly one MuseDesktopPortable_*.paf.exe must
#      sit beside the tree. The builder names it with the version as
#      written (three parts, as Sift's releases show); a four-part
#      padded name is renamed to the three-part release name.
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

# Read a BMP's size/format from its header (no decoder needed):
# BITMAPFILEHEADER (14 bytes, "BM") + BITMAPINFOHEADER (40 bytes).
# Returns width, height (absolute), bits-per-pixel and compression.
function Get-BmpInfo([string]$path) {
    $bytes = [System.IO.File]::ReadAllBytes($path)
    if ($bytes.Length -lt 54 -or $bytes[0] -ne 0x42 -or $bytes[1] -ne 0x4D) {
        throw "$path is not a BMP file."
    }
    $headerSize = [System.BitConverter]::ToInt32($bytes, 14)
    if ($headerSize -ne 40) { throw "$path is not a 40-byte BITMAPINFOHEADER BMP." }
    return [pscustomobject]@{
        Width       = [System.BitConverter]::ToInt32($bytes, 18)
        Height      = [Math]::Abs([System.BitConverter]::ToInt32($bytes, 22))
        BitsPerPixel = [System.BitConverter]::ToInt16($bytes, 28)
        Compression = [System.BitConverter]::ToInt32($bytes, 30)
    }
}

# The largest PNG frame of an .ico file (the 256px frame, width byte 0),
# returned as raw bytes — the same bytes a compiled exe carries in its
# icon resources, so a byte search proves an exe was built from this icon.
function Get-IcoPngFrame([string]$path) {
    $bytes = [System.IO.File]::ReadAllBytes($path)
    if ($bytes.Length -lt 6 -or $bytes[0] -ne 0 -or $bytes[1] -ne 0 -or $bytes[2] -ne 1 -or $bytes[3] -ne 0) {
        throw "$path is not an .ico file."
    }
    $count = [System.BitConverter]::ToUInt16($bytes, 4)
    for ($i = 0; $i -lt $count; $i++) {
        $off = 6 + ($i * 16)
        $width = $bytes[$off]
        $size = [System.BitConverter]::ToInt32($bytes, $off + 8)
        $dataOff = [System.BitConverter]::ToInt32($bytes, $off + 12)
        if ($width -eq 0 -and $size -gt 8 -and $dataOff + $size -le $bytes.Length -and
            $bytes[$dataOff] -eq 0x89 -and $bytes[$dataOff + 1] -eq 0x50 -and
            $bytes[$dataOff + 2] -eq 0x4E -and $bytes[$dataOff + 3] -eq 0x47) {
            return ,$bytes[$dataOff..($dataOff + $size - 1)]
        }
    }
    throw "$path has no 256px PNG frame."
}

# True when $needle's bytes occur verbatim inside $haystack's bytes.
function Test-BytesContain([byte[]]$haystack, [byte[]]$needle) {
    if ($needle.Length -eq 0 -or $needle.Length -gt $haystack.Length) { return $false }
    for ($i = 0; $i -le $haystack.Length - $needle.Length; $i++) {
        if ($haystack[$i] -ne $needle[0]) { continue }
        $found = $true
        for ($j = 1; $j -lt $needle.Length; $j++) {
            if ($haystack[$i + $j] -ne $needle[$j]) { $found = $false; break }
        }
        if ($found) { return $true }
    }
    return $false
}

# Run a program to the end with its output captured and a timeout
# (the same shape as Sift's build-paf.ps1): a windowed program is not
# waited for by PowerShell unless it is made to, and the official
# builder waits forever on a prompt when a tree is incomplete.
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

    # ---- 1. the PortableApps.com Installer, out of its package --------
    $pin = $pins.portableapps_installer
    $pkgDir = Join-Path $work 'portableapps'
    New-Item -ItemType Directory -Force $pkgDir | Out-Null
    $pkg = Join-Path $pkgDir $pin.asset
    Write-Host "--- PortableApps.com Installer $($pin.version): $($pin.asset)"
    Get-Pinned $pin.asset $pin.url ([long]$pin.size) $pin.sha256 $pkg $Package

    $sevenZip = $null
    foreach ($candidate in @("C:\Program Files\7-Zip\7z.exe", "C:\Program Files (x86)\7-Zip\7z.exe")) {
        if (Test-Path -LiteralPath $candidate) { $sevenZip = $candidate; break }
    }
    if (-not $sevenZip) {
        $found = Get-Command '7z.exe' -ErrorAction SilentlyContinue
        if ($found) { $sevenZip = $found.Source }
    }
    if (-not $sevenZip) {
        throw '7-Zip is not on this machine, and the PortableApps.com Installer is taken out of its package with nothing else. A windows-latest runner carries it.'
    }
    $builderDir = Join-Path $pkgDir 'builder'
    Write-Host "--- take the builder out of its package: $sevenZip"
    $r = Invoke-Program $sevenZip @('x', '-y', "-o$builderDir", $pkg) 120
    if ($r.Code -ne 0) { throw "7-Zip could not open the package (exit $($r.Code)): $($r.Out) $($r.Err)" }
    $builder = Join-Path $builderDir 'PortableApps.comInstaller.exe'
    if (-not (Test-Path -LiteralPath $builder)) {
        throw "The package holds no PortableApps.comInstaller.exe at its root."
    }
    Write-Host "  builder: $((Get-Item -LiteralPath $builder).Length) bytes"

    # ---- 1b. branding into the wizard's own slot -----------------------
    # The wizard copies $EXEDIR\App\installer\*.* into the tree's
    # Other\Source and compiles PortableApps.comInstaller.bmp/.ico
    # into the .paf.exe — and deletes any bitmap of that name placed
    # in the tree first. So the custom banner and installer icon go
    # HERE, in the extracted builder package, never in the tree.
    $bannerSrc = Join-Path $repoRoot 'assets\paf-installer-banner.bmp'
    $bannerInfo = Get-BmpInfo $bannerSrc
    if ($bannerInfo.Width -ne 328 -or $bannerInfo.Height -ne 628 -or
        $bannerInfo.BitsPerPixel -ne 24 -or $bannerInfo.Compression -ne 0) {
        throw "assets/paf-installer-banner.bmp must be 328x628, 24-bit, uncompressed (got $($bannerInfo.Width)x$($bannerInfo.Height), $($bannerInfo.BitsPerPixel)-bit, compression $($bannerInfo.Compression))."
    }
    $wizardBmp = Join-Path $builderDir 'App\installer\PortableApps.comInstaller.bmp'
    $wizardIco = Join-Path $builderDir 'App\installer\PortableApps.comInstaller.ico'
    if (-not (Test-Path -LiteralPath $wizardBmp)) { throw "The builder package holds no App\installer\PortableApps.comInstaller.bmp — the pin moved; re-check the branding slot." }
    if (-not (Test-Path -LiteralPath $wizardIco)) { throw "The builder package holds no App\installer\PortableApps.comInstaller.ico — the pin moved; re-check the branding slot." }
    # Record the stock banner's hash before it is replaced (DevTools
    # portableapps docs/22, section 8): a future PortableApps release
    # that changes its stock branding then shows in the build log
    # instead of passing silently under the custom banner.
    $stockBannerHash = Sha256 $wizardBmp
    Write-Host "  stock banner in the pinned builder package: sha256 $stockBannerHash"
    $bannerHash = Sha256 $bannerSrc
    $iconHash = Sha256 (Join-Path $repoRoot 'src\MuseDesktop\muse.ico')
    Copy-Item -LiteralPath $bannerSrc -Destination $wizardBmp -Force
    Copy-Item -LiteralPath (Join-Path $repoRoot 'src\MuseDesktop\muse.ico') -Destination $wizardIco -Force
    if ((Sha256 $wizardBmp) -ne $bannerHash) { throw "The custom banner did not land in the builder package." }
    if ((Sha256 $wizardIco) -ne $iconHash) { throw "The program icon did not land in the builder package." }
    Write-Host "  branding: custom banner + muse.ico in the builder's App\installer slot"

    # ---- 2. the tree ---------------------------------------------------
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

    # ---- 3. complete the tree for MuseDesktop -------------------------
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
    $treeIcon = Join-Path $tree 'App\AppInfo\appicon.ico'
    if ((Sha256 $treeIcon) -ne $iconHash) {
        throw "App\AppInfo\appicon.ico is not muse.ico — the launcher would carry the wrong icon."
    }

    # ---- 3b. the real PortableApps.com Launcher ------------------------
    # paf-tree fills the root launcher slot with a copy of the app
    # exe; launcher.ini alone would do nothing. The pinned Launcher
    # 2.2.9 generator compiles it into a real PAL launcher exe at
    # the tree root. Its CLI is a directory argument: with one, the
    # wizard skips its pages and compiles unattended (GeneratorWizard
    # .onInit sets AUTOMATICCOMPILE). It deletes the root copy first
    # and writes MuseDesktopPortable.exe.
    $launcherPin = $pins.portableapps_launcher
    $launcherDir = Join-Path $work 'portableapps-launcher'
    New-Item -ItemType Directory -Force $launcherDir | Out-Null
    $launcherPkg = Join-Path $launcherDir $launcherPin.asset
    Write-Host "--- PortableApps.com Launcher $($launcherPin.version): $($launcherPin.asset)"
    Get-Pinned $launcherPin.asset $launcherPin.url ([long]$launcherPin.size) $launcherPin.sha256 $launcherPkg $null
    $launcherBuilderDir = Join-Path $launcherDir 'builder'
    $r = Invoke-Program $sevenZip @('x', '-y', "-o$launcherBuilderDir", $launcherPkg) 120
    if ($r.Code -ne 0) { throw "7-Zip could not open the Launcher package (exit $($r.Code)): $($r.Out) $($r.Err)" }
    $generator = Join-Path $launcherBuilderDir 'PortableApps.comLauncherGenerator.exe'
    if (-not (Test-Path -LiteralPath $generator)) {
        throw "The Launcher package holds no PortableApps.comLauncherGenerator.exe at its root."
    }
    $payloadExe = Join-Path $payloadInTree 'MuseDesktop.exe'
    $payloadHash = Sha256 $payloadExe
    Write-Host '--- PortableApps.com Launcher generator'
    $r = Invoke-Program $generator @($tree) 600
    if ($r.Code -ne 0) { throw "The Launcher generator failed (exit $($r.Code)): $($r.Out) $($r.Err)" }
    $rootLauncher = Join-Path $tree 'MuseDesktopPortable.exe'
    if (-not (Test-Path -LiteralPath $rootLauncher)) {
        throw "The generator left no MuseDesktopPortable.exe at the tree root."
    }
    $launcherBytes = [System.IO.File]::ReadAllBytes($rootLauncher)
    if ($launcherBytes.Length -lt 2 -or $launcherBytes[0] -ne 0x4D -or $launcherBytes[1] -ne 0x5A) {
        throw "MuseDesktopPortable.exe does not start with MZ: it is not a Windows program."
    }
    if ((Sha256 $rootLauncher) -eq $payloadHash) {
        throw "MuseDesktopPortable.exe is still the paf-tree copy of the app exe — the generator did not replace it."
    }
    $iconFrame = Get-IcoPngFrame (Join-Path $repoRoot 'src\MuseDesktop\muse.ico')
    if (-not (Test-BytesContain $launcherBytes $iconFrame)) {
        throw "MuseDesktopPortable.exe does not carry the program icon's 256px frame — the launcher icon does not match muse.ico."
    }
    Write-Host "  launcher: MuseDesktopPortable.exe generated, program icon embedded"

    # The Platform launches [Control] Start. paf-tree points it at
    # the payload exe; with a real launcher it must point at the
    # launcher instead, or PAL would never run. The installer only
    # requires the Start target to exist in the tree, and the root
    # launcher does.
    $appInfo = Join-Path $tree 'App\AppInfo\appinfo.ini'
    $appInfoText = [System.IO.File]::ReadAllText($appInfo)
    if (-not $appInfoText.Contains("Start=App\MuseDesktop\MuseDesktop.exe")) {
        throw "appinfo.ini does not carry the expected Start line; refusing to rewrite it blindly."
    }
    $appInfoText = $appInfoText.Replace("Start=App\MuseDesktop\MuseDesktop.exe", "Start=MuseDesktopPortable.exe")
    [System.IO.File]::WriteAllText($appInfo, $appInfoText)
    Write-Host "  appinfo: [Control] Start now points at the launcher"

    # ---- 4. the builder, and the read-back ------------------------------
    Write-Host '--- PortableApps.com Installer'
    $r = Invoke-Program $builder @($tree) 900
    if ($r.Code -ne 0) { throw "The PortableApps.com Installer failed (exit $($r.Code)): $($r.Out) $($r.Err)" }
    $onDisk = @(Get-ChildItem -LiteralPath $work -Filter 'MuseDesktopPortable_*.paf.exe' -File -Force)
    if ($onDisk.Count -ne 1) {
        throw "The builder left $($onDisk.Count) portable installers beside the tree ($($onDisk.Name -join ', ')); one was expected."
    }
    $paf = $onDisk[0].FullName
    if ($onDisk[0].Name -cne $pafName) {
        # The one disagreement the builder is known to make: a name
        # padded to four parts. The release names the file with the
        # version as written, so rename — anything else is a failure.
        if ($onDisk[0].Name -ceq "MuseDesktopPortable_$padded.paf.exe") {
            Write-Host "  NOTE: the builder made '$($onDisk[0].Name)'; the release name is '$pafName' — renaming."
            Move-Item -LiteralPath $paf -Destination (Join-Path $work $pafName)
            $paf = Join-Path $work $pafName
        } else {
            throw "The builder made '$($onDisk[0].Name)'; '$pafName' was expected."
        }
    }
    $bytes = [System.IO.File]::ReadAllBytes($paf)
    if ($bytes.Length -lt 2 -or $bytes[0] -ne 0x4D -or $bytes[1] -ne 0x5A) {
        throw "$pafName does not start with MZ: it is not a Windows program."
    }

    # ---- preflight: read the branding + cleanup back out of the ------
    # BUILT .paf.exe. The wizard compiles the banner and icon INTO
    # the installer (MUI_WELCOMEFINISHPAGE_BITMAP + Icon) — it does
    # not ship Other\Source in the payload, so no Other\Source\...
    # file can ever be read back. The banner is read back as the
    # NSIS reserved file 7-Zip surfaces as
    # $PLUGINSDIR\modern-wizard.bmp (byte-identical to the source
    # BMP in the official 3.9.26 package) and the icon as the
    # installer's PE file icon (its 256px PNG frame). Extract with
    # 7-Zip and check (1) the output is a .paf.exe and no portable
    # .zip was produced, (2) the launcher.ini PAL cleanup entries
    # are present, (3) installer + launcher icons match muse.ico,
    # (4) the banner image is present with the right hash,
    # (5) installer.ini is present and keeps Data on upgrade,
    # (6) the payload exe and its portable marker are present
    # (DevTools portableapps docs/22: verify the required files in
    # the built package, not only in the tree). A failure here is a
    # release blocker, not a warning.
    $verifyDir = Join-Path $work 'verify'
    $r = Invoke-Program $sevenZip @('x', '-y', "-o$verifyDir", $paf) 120
    if ($r.Code -ne 0) { throw "7-Zip could not open the built $pafName (exit $($r.Code)): $($r.Out) $($r.Err)" }
    $preflight = New-Object System.Collections.Generic.List[string]
    $builtBmp = Join-Path $verifyDir '$PLUGINSDIR\modern-wizard.bmp'
    if (-not (Test-Path -LiteralPath $builtBmp)) { $preflight.Add('built .paf.exe holds no $PLUGINSDIR\modern-wizard.bmp (the compiled-in installer banner is missing)') }
    elseif ((Sha256 $builtBmp) -ne $bannerHash) { $preflight.Add('built .paf.exe banner is not assets/paf-installer-banner.bmp') }
    else {
        $builtBmpInfo = Get-BmpInfo $builtBmp
        if ($builtBmpInfo.Width -ne 328 -or $builtBmpInfo.Height -ne 628) { $preflight.Add("built .paf.exe banner is $($builtBmpInfo.Width)x$($builtBmpInfo.Height), not 328x628") }
    }
    if (-not (Test-BytesContain $bytes $iconFrame)) { $preflight.Add('built .paf.exe does not carry the program icon frame (its file icon is not muse.ico)') }
    $builtLauncherIni = Join-Path $verifyDir 'App\AppInfo\Launcher\MuseDesktopPortable.ini'
    if (-not (Test-Path -LiteralPath $builtLauncherIni)) { $preflight.Add('built .paf.exe holds no App\AppInfo\Launcher\MuseDesktopPortable.ini') }
    else {
        $builtLauncherText = [System.IO.File]::ReadAllText($builtLauncherIni)
        foreach ($need in @('MuseDesktopProtocol=HKCU\Software\Classes\musedesktop',
                            'MuseDesktopRun=HKCU\Software\Microsoft\Windows\CurrentVersion\Run',
                            '[RegistryCleanupIfEmpty]')) {
            if (-not $builtLauncherText.Contains($need)) { $preflight.Add("launcher.ini in the built .paf.exe is missing '$need'") }
        }
    }
    $builtAppInfo = Join-Path $verifyDir 'App\AppInfo\appinfo.ini'
    if (-not (Test-Path -LiteralPath $builtAppInfo) -or
        -not ([System.IO.File]::ReadAllText($builtAppInfo)).Contains('Start=MuseDesktopPortable.exe')) {
        $preflight.Add('built .paf.exe appinfo.ini does not start at the launcher (Start=MuseDesktopPortable.exe)')
    }
    if (-not (Test-Path -LiteralPath (Join-Path $verifyDir 'MuseDesktopPortable.exe'))) {
        $preflight.Add('built .paf.exe holds no MuseDesktopPortable.exe launcher at its root')
    }
    $builtInstallerIni = Join-Path $verifyDir 'App\AppInfo\installer.ini'
    if (-not (Test-Path -LiteralPath $builtInstallerIni)) { $preflight.Add('built .paf.exe holds no App\AppInfo\installer.ini') }
    elseif (-not ([System.IO.File]::ReadAllText($builtInstallerIni)).Contains('RemoveDataDirectory=false')) {
        $preflight.Add('built .paf.exe installer.ini does not keep Data on upgrade (RemoveDataDirectory=false missing)')
    }
    if (-not (Test-Path -LiteralPath (Join-Path $verifyDir 'App\MuseDesktop\MuseDesktop.exe'))) {
        $preflight.Add('built .paf.exe holds no payload at App\MuseDesktop\MuseDesktop.exe')
    }
    if (-not (Test-Path -LiteralPath (Join-Path $verifyDir 'App\MuseDesktop\portable.txt'))) {
        $preflight.Add('built .paf.exe holds no portable.txt beside the payload exe')
    }
    $zips = @(Get-ChildItem -LiteralPath $work -Filter '*.zip' -File -Force -Recurse -ErrorAction SilentlyContinue)
    if ($zips.Count -gt 0) { $preflight.Add("a portable .zip was produced ($($zips[0].Name)); the portable is a .paf.exe only") }
    if ($preflight.Count -gt 0) { throw "PAF preflight failed: $($preflight -join '; ')." }
    Write-Host '  preflight: .paf.exe only, banner + icons match, PAL cleanup + Data rule + payload present in the built artifact'

    $outFile = Join-Path $OutputDir $pafName
    Copy-Item -LiteralPath $paf -Destination $outFile -Force
    Write-Host "Built $outFile"
    Write-Host "  size:   $((Get-Item -LiteralPath $outFile).Length) bytes"
    Write-Host "  sha256: $(Sha256 $outFile)"
}
finally {
    Remove-Item -Recurse -Force $work -ErrorAction SilentlyContinue
}
