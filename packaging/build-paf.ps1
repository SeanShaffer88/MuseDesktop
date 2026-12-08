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
#        assumed).
#      The app itself does the rest: in the package layout it resolves
#      its data root to the package's Data folder (Core
#      SettingsLocation.PortableAppsDataDir), so settings and the
#      WebView2 sign-in profiles live in Data and survive upgrades.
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
    $outFile = Join-Path $OutputDir $pafName
    Copy-Item -LiteralPath $paf -Destination $outFile -Force
    Write-Host "Built $outFile"
    Write-Host "  size:   $((Get-Item -LiteralPath $outFile).Length) bytes"
    Write-Host "  sha256: $(Sha256 $outFile)"
}
finally {
    Remove-Item -Recurse -Force $work -ErrorAction SilentlyContinue
}
