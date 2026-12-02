# Builds the MuseDesktop Setup.exe with CrimsonInstall (packager mode),
# replacing the retired NSIS build (installer/MuseDesktop.nsi).
#
# The CrimsonInstall stub exe is both the installer template and the
# pack tool: `pack` stamps MuseDesktop's version info + icon into a
# copy of the stub and appends the payload bundle (packaging/
# installer.toml + LICENSE + the publish folder). This script then
# runs `inspect` on the result and fails if the stamped identity or
# the bundle disagrees with what was asked for — a bad pack never
# leaves this script as a success.
#
# Example (release pipeline):
#   packaging/build-setup.ps1 -PayloadDir stage -Version 2.5.1 `
#     -StubPath $stub -OutputDir release-assets `
#     -OutputName "MuseDesktop-Setup-v2.5.1-x64.exe"
#
# The default output name follows the CrimsonInstall convention
# (MuseDesktop-v<Version>-x64-Setup.exe). The release workflow passes
# -OutputName explicitly to keep MuseDesktop's established asset name
# (MuseDesktop-Setup-v<Version>-x64.exe) — the in-app updater looks
# for exactly that name (Core: UpdateAssets.InstallerAssetName).

[CmdletBinding()]
param(
    # Folder whose CONTENTS are the payload (the dotnet publish output,
    # with MuseDesktop.exe at its root).
    [Parameter(Mandatory = $true)]
    [string]$PayloadDir,

    # Version to stamp. Defaults to the version in the shell csproj.
    [string]$Version,

    # A bundle-free CrimsonInstall Setup.exe (the release asset doubles
    # as the stub). If it carries a bundle it is stripped first.
    [Parameter(Mandatory = $true)]
    [string]$StubPath,

    # Where the built Setup.exe goes. Defaults to <repo>\release-assets.
    [string]$OutputDir,

    # Output file name. Defaults to MuseDesktop-v<Version>-x64-Setup.exe.
    [string]$OutputName,

    # The pack/inspect tool. The stub exe is the tool; override only to
    # use a separately built CrimsonInstall binary.
    [string]$CrimsonInstallExe
)

$ErrorActionPreference = 'Stop'

# Run the CrimsonInstall tool with stdout/stderr redirected to files
# and a real exit code (same fix as ytTrayDL's build-setup.ps1 and
# ChatJimmy-Tray's build-release.ps1): the old `& $exe ... --json |
# ConvertFrom-Json` pipe closed early in CI and failed the pack step
# even though the pack itself succeeded.
function Invoke-CrimsonJson([string[]]$Arguments) {
    $tag = [guid]::NewGuid().ToString('N')
    $stdoutPath = Join-Path ([IO.Path]::GetTempPath()) "crimson-$tag.out"
    $stderrPath = Join-Path ([IO.Path]::GetTempPath()) "crimson-$tag.err"
    try {
        $argLine = ($Arguments | ForEach-Object { '"' + $_ + '"' }) -join ' '
        $proc = Start-Process -FilePath $CrimsonInstallExe -ArgumentList $argLine -Wait -PassThru -NoNewWindow -RedirectStandardOutput $stdoutPath -RedirectStandardError $stderrPath
        $raw = Get-Content -LiteralPath $stdoutPath -Raw
        if ($proc.ExitCode -ne 0) {
            $errText = Get-Content -LiteralPath $stderrPath -Raw
            throw "CrimsonInstall $($Arguments[0]) failed (exit $($proc.ExitCode)): $errText $raw"
        }
        if (-not $raw) { throw "CrimsonInstall $($Arguments[0]) produced no output" }
        return ($raw | ConvertFrom-Json)
    } finally {
        Remove-Item -LiteralPath $stdoutPath, $stderrPath -Force -ErrorAction SilentlyContinue
    }
}

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path

if (-not $Version) {
    $Version = ([xml](Get-Content (Join-Path $repoRoot 'src/MuseDesktop/MuseDesktop.csproj'))).SelectSingleNode('//Version').InnerText
    if (-not $Version) { throw 'Could not read the version from src/MuseDesktop/MuseDesktop.csproj.' }
}
if (-not $OutputName) { $OutputName = "MuseDesktop-v$Version-x64-Setup.exe" }
if (-not $OutputDir) { $OutputDir = Join-Path $repoRoot 'release-assets' }
if (-not $CrimsonInstallExe) { $CrimsonInstallExe = $StubPath }

$PayloadDir = (Resolve-Path $PayloadDir).Path
if (-not (Test-Path (Join-Path $PayloadDir 'MuseDesktop.exe'))) {
    throw "Payload $PayloadDir does not contain MuseDesktop.exe — pass the dotnet publish folder."
}
$StubPath = (Resolve-Path $StubPath).Path
$CrimsonInstallExe = (Resolve-Path $CrimsonInstallExe).Path
New-Item -ItemType Directory -Force $OutputDir | Out-Null
$OutputDir = (Resolve-Path $OutputDir).Path
$outFile = Join-Path $OutputDir $OutputName

$stage = Join-Path ([IO.Path]::GetTempPath()) "musedesktop-crimsoninstall-$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Force $stage | Out-Null
try {
    # The stub must be bundle-free. A release asset is; a previously
    # packed file is stripped back to its stub first.
    $stubInfo = Invoke-CrimsonJson @('inspect', $StubPath, '--json')
    $cleanStub = $StubPath
    if ($stubInfo.bundle) {
        $cleanStub = Join-Path $stage 'stub.exe'
        & $CrimsonInstallExe strip $StubPath --out $cleanStub | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "strip failed for stub $StubPath." }
    }

    # Stage the manifest with the files it names (license_file and
    # icon_file resolve relative to the manifest at pack time).
    Copy-Item (Join-Path $PSScriptRoot 'installer.toml') $stage
    Copy-Item (Join-Path $repoRoot 'LICENSE') $stage
    Copy-Item (Join-Path $repoRoot 'src/MuseDesktop/muse.ico') $stage

    $pack = Invoke-CrimsonJson @('pack', `
        '--manifest', (Join-Path $stage 'installer.toml'), `
        '--payload', $PayloadDir, `
        '--stub', $cleanStub, `
        '--out', $outFile, `
        '--version', $Version, `
        '--json')
    if (-not $pack.ok) { throw 'CrimsonInstall pack failed.' }

    # Verify the stamped identity and bundle against the manifest.
    $info = Invoke-CrimsonJson @('inspect', $outFile, '--json')
    $problems = @()
    if (-not $info.bundle) { $problems += 'output carries no bundle' }
    if (-not $info.crc_ok) { $problems += 'bundle CRC check failed' }
    if ($info.program_name -ne 'MuseDesktop') { $problems += "program_name is '$($info.program_name)'" }
    if ($info.version -ne $Version) { $problems += "packed version is '$($info.version)', expected '$Version'" }
    if ($info.exe_name -ne 'MuseDesktop.exe') { $problems += "exe_name is '$($info.exe_name)'" }
    if ($info.version_info.ProductName -ne 'MuseDesktop') { $problems += "stamped ProductName is '$($info.version_info.ProductName)'" }
    if ($info.version_info.FileVersion -ne $Version) { $problems += "stamped FileVersion is '$($info.version_info.FileVersion)', expected '$Version'" }
    if ($info.version_info.CompanyName -ne 'Sean Shaffer') { $problems += "stamped CompanyName is '$($info.version_info.CompanyName)'" }
    if ($info.version_info.OriginalFilename -ne $OutputName) { $problems += "stamped OriginalFilename is '$($info.version_info.OriginalFilename)', expected '$OutputName'" }
    if ($info.icon.custom -ne $true) { $problems += 'project icon was not stamped (icon.custom is not true)' }
    if ($problems.Count -gt 0) {
        throw "Packed installer failed verification: $($problems -join '; ')."
    }

    Write-Host "Built $outFile"
    Write-Host "  size:   $($pack.size) bytes"
    Write-Host "  sha256: $($pack.sha256)"
    Write-Host "  payload files: $($info.payload.Count)"
}
finally {
    Remove-Item -Recurse -Force $stage -ErrorAction SilentlyContinue
}
