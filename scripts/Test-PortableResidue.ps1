# Test-PortableResidue.ps1 — prove a portable run leaves no host residue.
#
# The PortableApps.com package promises two things about the host: the
# app writes its state only inside the package Data folder in portable
# mode, and the PortableApps.com Launcher saves and restores the two
# host registry keys the app can write (the musedesktop:// protocol
# key and the shared Run key), so nothing is left behind on exit. The
# upgrade rule and the update offer already stand CI-proven; this proof
# covers the residue claim: diff the host before and after one real
# run through the package launcher.
#
# The diff is scoped tight, on purpose. It watches only:
#   files      %APPDATA%\MuseDesktop (the installed-mode settings root)
#              %LOCALAPPDATA%\MuseDesktop (the installed-mode WebView2 root)
#              %APPDATA%\Microsoft\Windows\Recent\AutomaticDestinations
#              any MuseDesktop-named file under the Start Menu Programs
#              folder or on the Desktop (a portable copy creates neither
#              a Start Menu shortcut nor a desktop shortcut)
#   registry   HKCU\Software\Classes\musedesktop (the launcher-saved key)
#              HKCU\Software\Microsoft\Windows\CurrentVersion\Run (the
#              launcher-saved shared key)
#              HKCU\Software\MuseDesktop (any app-named key)
#              any musedesktop-named key under HKCU\Software\Classes
# Runner noise outside those spots is out of scope by design; the
# summary says so, in so many words.
#
# The package under test is the tree build, made by the release path
# (packaging/build-paf.ps1), so the launcher in it is the real
# generated PortableApps.com Launcher. The PA.c installer does not
# install silently outside the PortableApps Platform, so the proof
# takes the payload by inert extraction (7-Zip), like the upgrade
# proof, and runs the extracted tree's launcher.
#
# Legs:
#   stand   — the package stands extracted in a scratch folder in the
#             package layout, Data created, marker written;
#   snap    — the before picture of every watched spot stands recorded;
#   run     — the app starts THROUGH the package launcher with the
#             headless smoke flag passed through, and exits 0 (the
#             launcher waits for the program, then restores);
#   residue — the after picture matches the before picture: no new,
#             changed, or removed file or key in any watched spot
#             outside the portable tree;
#   data    — the app's writes stand under the package Data folder and
#             the marker stands whole.
# One line per leg goes to the console and to the job summary.
#
# Usage: pwsh -File scripts/Test-PortableResidue.ps1 `
#          -PafPath proof/residue-portable.paf.exe
# Exit 0 = all five legs pass. Exit 1 = a leg failed; the lines say which.

param(
    [Parameter(Mandatory = $true)]
    [string] $PafPath
)

$ErrorActionPreference = 'Stop'

$legs = [ordered]@{
    stand   = @{ Pass = $false; Note = 'not reached' }
    snap    = @{ Pass = $false; Note = 'not reached' }
    run     = @{ Pass = $false; Note = 'not reached' }
    residue = @{ Pass = $false; Note = 'not reached' }
    data    = @{ Pass = $false; Note = 'not reached' }
}

$scopeLine = 'Scope: the diff watches only the named spots — %APPDATA%\MuseDesktop, %LOCALAPPDATA%\MuseDesktop, %APPDATA%\Microsoft\Windows\Recent\AutomaticDestinations, MuseDesktop-named files under Start Menu Programs and the Desktop, HKCU\Software\Classes\musedesktop, the HKCU Run key, HKCU\Software\MuseDesktop, and musedesktop-named keys under HKCU\Software\Classes. Runner noise outside those spots is out of scope by design.'

$markerText = 'MuseDesktop portable residue proof marker. This file must survive the run whole.'
$work = Join-Path ([IO.Path]::GetTempPath()) "musedesktop-residue-proof-$([guid]::NewGuid().ToString('N'))"

function Find-7Zip {
    $known = Join-Path $env:ProgramFiles '7-Zip\7z.exe'
    if (Test-Path -LiteralPath $known) { return $known }
    $cmd = Get-Command '7z' -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    throw '7-Zip is not on this runner.'
}

function Expand-Package([string] $PkgPath, [string] $DestDir) {
    New-Item -ItemType Directory -Force $DestDir | Out-Null
    $seven = Find-7Zip
    & $seven x -y "-o$DestDir" $PkgPath | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "7-Zip extraction failed for $PkgPath (exit $LASTEXITCODE)." }
    # The tree root is the folder that holds the launcher exe. A package
    # may nest it one level down; find it instead of assuming.
    $launcher = Get-ChildItem -LiteralPath $DestDir -Recurse -Depth 2 -Filter 'MuseDesktopPortable.exe' -File |
        Select-Object -First 1
    if (-not $launcher) { throw "No MuseDesktopPortable.exe stands in the extraction of $PkgPath." }
    return $launcher.Directory.FullName
}

function Get-BytesSha256([byte[]] $Bytes) {
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try { return ([System.Convert]::ToHexString($sha.ComputeHash($Bytes))).ToLowerInvariant() }
    finally { $sha.Dispose() }
}

function Get-TextSha256([string] $Text) {
    Get-BytesSha256 ([System.Text.Encoding]::UTF8.GetBytes($Text))
}

# One flat map for the whole watched set: entry name -> content hash.
# File entries hash the file bytes; registry entries hash the value
# data; existence entries hash a fixed word, so an added or removed
# empty key or folder still shows in the diff.
function Add-FileTree([hashtable] $Map, [string] $Tag, [string] $Root) {
    if (-not (Test-Path -LiteralPath $Root)) {
        $Map["FILE|$Tag|<absent>"] = Get-TextSha256 'absent'
        return
    }
    $Map["FILE|$Tag|<present>"] = Get-TextSha256 'present'
    foreach ($file in (Get-ChildItem -LiteralPath $Root -Recurse -File -Force -ErrorAction SilentlyContinue)) {
        $rel = $file.FullName.Substring($Root.Length).TrimStart('\')
        $Map["FILE|$Tag|$rel"] = (Get-FileHash -Algorithm SHA256 -LiteralPath $file.FullName).Hash.ToLowerInvariant()
    }
}

function Add-NamedFiles([hashtable] $Map, [string] $Tag, [string] $Root) {
    if (-not (Test-Path -LiteralPath $Root)) { return }
    foreach ($file in (Get-ChildItem -LiteralPath $Root -Recurse -File -Force -ErrorAction SilentlyContinue)) {
        if ($file.Name -like '*MuseDesktop*') {
            $Map["FILE|$Tag|$($file.FullName)"] = (Get-FileHash -Algorithm SHA256 -LiteralPath $file.FullName).Hash.ToLowerInvariant()
        }
    }
}

function Add-RegistryTree([hashtable] $Map, [string] $Root) {
    if (-not (Test-Path -LiteralPath $Root)) {
        $Map["REG|$Root|<absent>"] = Get-TextSha256 'absent'
        return
    }
    $keys = @((Get-Item -LiteralPath $Root)) + @(Get-ChildItem -LiteralPath $Root -Recurse -ErrorAction SilentlyContinue)
    foreach ($key in $keys) {
        $Map["REG|$($key.Name)|<key>"] = Get-TextSha256 'present'
        foreach ($name in $key.GetValueNames()) {
            $value = $key.GetValue($name)
            $label = if ($name -eq '') { '(Default)' } else { $name }
            if ($value -is [byte[]]) {
                $Map["REG|$($key.Name)|$label"] = Get-BytesSha256 $value
            } else {
                $Map["REG|$($key.Name)|$label"] = Get-TextSha256 "$value"
            }
        }
    }
}

function Get-WatchedSnapshot {
    $map = @{}
    Add-FileTree $map 'APPDATA' (Join-Path $env:APPDATA 'MuseDesktop')
    Add-FileTree $map 'LOCALAPPDATA' (Join-Path $env:LOCALAPPDATA 'MuseDesktop')
    Add-FileTree $map 'AUTODEST' (Join-Path $env:APPDATA 'Microsoft\Windows\Recent\AutomaticDestinations')
    Add-NamedFiles $map 'STARTMENU' (Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs')
    Add-NamedFiles $map 'DESKTOP' ([Environment]::GetFolderPath('Desktop'))
    Add-RegistryTree $map 'HKCU:\Software\Classes\musedesktop'
    Add-RegistryTree $map 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
    Add-RegistryTree $map 'HKCU:\Software\MuseDesktop'
    $classes = 'HKCU:\Software\Classes'
    if (Test-Path -LiteralPath $classes) {
        foreach ($sub in (Get-ChildItem -LiteralPath $classes -ErrorAction SilentlyContinue)) {
            if ($sub.PSChildName -like '*musedesktop*') {
                $Map["REGNAME|$($sub.Name)"] = Get-TextSha256 'present'
            }
        }
    }
    return $map
}

function Compare-Snapshots([hashtable] $Before, [hashtable] $After) {
    $diffs = [System.Collections.Generic.List[string]]::new()
    foreach ($key in $After.Keys) {
        if (-not $Before.ContainsKey($key)) { $diffs.Add("added: $key") }
        elseif ($Before[$key] -ne $After[$key]) { $diffs.Add("changed: $key") }
    }
    foreach ($key in $Before.Keys) {
        if (-not $After.ContainsKey($key)) { $diffs.Add("removed: $key") }
    }
    return $diffs
}

function Write-Result {
    $lines = [System.Collections.Generic.List[string]]::new()
    $lines.Add('## Portable host residue proof')
    $lines.Add($scopeLine)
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
    if (-not (Test-Path -LiteralPath $PafPath)) { throw "Portable package not found: $PafPath" }

    # 1. Lay out the portable copy in the scratch folder.
    $scratch = Join-Path $work 'portable'
    $root = Expand-Package $PafPath (Join-Path $work 'extract')
    Copy-Item -LiteralPath $root -Destination $scratch -Recurse
    $appExe = Join-Path $scratch 'App\MuseDesktop\MuseDesktop.exe'
    $launcherExe = Join-Path $scratch 'MuseDesktopPortable.exe'
    $dataDir = Join-Path $scratch 'Data'
    New-Item -ItemType Directory -Force $dataDir | Out-Null
    $markerPath = Join-Path $dataDir 'portable-residue-marker.txt'
    Set-Content -LiteralPath $markerPath -Value $markerText -Encoding utf8 -NoNewline
    if ((Test-Path -LiteralPath $appExe) -and (Test-Path -LiteralPath $launcherExe)) {
        $legs.stand = @{ Pass = $true; Note = 'the package stands in the package layout: launcher at the root, app exe under App\MuseDesktop, marker in Data' }
    } else {
        throw 'The extraction does not hold the package layout (launcher at root, app exe under App\MuseDesktop).'
    }
    Write-Host "Portable copy stands at: $scratch"

    # 2. Take the before picture of every watched spot.
    $before = Get-WatchedSnapshot
    $legs.snap = @{ Pass = $true; Note = "the before picture stands recorded: $($before.Count) watched entries across the named spots" }

    # 3. Run the app through the package launcher, headless flag passed
    # through. The launcher waits for the program (WaitForProgram=true),
    # then restores the saved registry keys, then exits.
    $proc = Start-Process -FilePath $launcherExe -ArgumentList '--smoke-test' `
        -WorkingDirectory $scratch -PassThru
    if (-not $proc.WaitForExit(240000)) {
        try { $proc.Kill() } catch { }
        $legs.run = @{ Pass = $false; Note = 'the launcher run did not end in 240 s' }
    } elseif ($proc.ExitCode -eq 0) {
        $legs.run = @{ Pass = $true; Note = 'the app started through the package launcher (--smoke-test passed through) and the launcher exited 0 after the program ended' }
    } else {
        $legs.run = @{ Pass = $false; Note = "the launcher exited with code $($proc.ExitCode)" }
    }
    Get-Process -Name 'MuseDesktop', 'MuseDesktopPortable' -ErrorAction SilentlyContinue |
        Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep -Seconds 3

    # 4. Take the after picture and diff.
    $after = Get-WatchedSnapshot
    $diffs = Compare-Snapshots $before $after
    if ($diffs.Count -eq 0) {
        $legs.residue = @{ Pass = $true; Note = 'no new, changed, or removed file or key in any watched spot outside the portable tree' }
    } else {
        $shown = ($diffs | Select-Object -First 5) -join '; '
        if ($diffs.Count -gt 5) { $shown += "; and $($diffs.Count - 5) more" }
        $legs.residue = @{ Pass = $false; Note = "the after picture differs from the before picture: $shown" }
    }

    # 5. Judge the Data folder: marker whole, and the app's own writes
    # stand there (at least one file beyond the marker).
    $dataFiles = @(Get-ChildItem -LiteralPath $dataDir -Recurse -File -ErrorAction SilentlyContinue |
        Where-Object { $_.FullName -ne $markerPath })
    $markerWhole = (Test-Path -LiteralPath $markerPath) -and
        ((Get-Content -LiteralPath $markerPath -Raw) -eq $markerText)
    if ($markerWhole -and $dataFiles.Count -gt 0) {
        $legs.data = @{ Pass = $true; Note = "the app's writes stand under the package Data folder and the marker stands whole" }
    } elseif (-not $markerWhole) {
        $legs.data = @{ Pass = $false; Note = 'the marker file in Data is gone or its text changed after the run' }
    } else {
        $legs.data = @{ Pass = $false; Note = 'no app write stands under the package Data folder after the run' }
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
    Get-Process -Name 'MuseDesktop', 'MuseDesktopPortable' -ErrorAction SilentlyContinue |
        Stop-Process -Force -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue
}

if ($legs.stand.Pass -and $legs.snap.Pass -and $legs.run.Pass -and $legs.residue.Pass -and $legs.data.Pass) { exit 0 }
exit 1
