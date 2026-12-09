# Test-PeHardening.ps1 — read the PE header of the published MuseDesktop.exe
# and check its DllCharacteristics hardening flags.
#
# The flags are not verifiable from source: no CFG/DEP/ASLR setting appears
# in the project files or the workflows. What the shipped binary carries is
# a property of the built file, so CI reads the built file itself (the
# publish step's win-x64 exe).
#
# Asserted — the published exe carries all four (DllCharacteristics
# 0xC160, first measured on the shipped v2.6.7 exe, taken from the
# hash-verified portable package; the CI step confirms the state on
# every run). A drop in any of them is a regression and fails the job:
#   HIGH_ENTROPY_VA 0x0020, DYNAMIC_BASE (ASLR) 0x0040,
#   NX_COMPAT (DEP) 0x0100, GUARD_CF (CFG) 0x4000
#
# Usage: pwsh -File scripts/Test-PeHardening.ps1 -Path publish/win-x64/MuseDesktop.exe
# Exit 0 = every asserted flag present. Exit 1 = a failure; the output
# lines say which flag and why.

param(
    [Parameter(Mandatory = $true)]
    [string] $Path
)

$ErrorActionPreference = 'Stop'
$problems = [System.Collections.Generic.List[string]]::new()

if (-not (Test-Path -LiteralPath $Path)) { throw "File not found: $Path" }
$bytes = [System.IO.File]::ReadAllBytes($Path)
if ($bytes.Length -lt 0x40 -or $bytes[0] -ne 0x4D -or $bytes[1] -ne 0x5A) {
    throw "Not an MZ executable: $Path"
}
$peOff = [BitConverter]::ToInt32($bytes, 0x3C)
if ($peOff -lt 0 -or $peOff + 24 -gt $bytes.Length -or
    [BitConverter]::ToUInt32($bytes, $peOff) -ne 0x4550) {
    throw "No PE signature: $Path"
}
$opt = $peOff + 24
$magic = [BitConverter]::ToUInt16($bytes, $opt)
# DllCharacteristics sits at optional-header offset 70 (PE32+) or 66 (PE32).
$dcOff = switch ($magic) {
    0x20B { $opt + 70 }
    0x10B { $opt + 66 }
    default { throw ("Unknown optional-header magic 0x{0:X}" -f $magic) }
}
$dc = [BitConverter]::ToUInt16($bytes, $dcOff)

$flags = @(
    @{ Bit = 0x0020; Name = 'HIGH_ENTROPY_VA'; Assert = $true }
    @{ Bit = 0x0040; Name = 'DYNAMIC_BASE (ASLR)'; Assert = $true }
    @{ Bit = 0x0100; Name = 'NX_COMPAT (DEP)'; Assert = $true }
    @{ Bit = 0x4000; Name = 'GUARD_CF (CFG)'; Assert = $true }
)
$report = foreach ($f in $flags) {
    $set = ($dc -band $f.Bit) -ne 0
    if ($f.Assert -and -not $set) { $problems.Add("$($f.Name) is not set on $Path") }
    "{0}={1}" -f $f.Name, $(if ($set) { 'on' } else { 'off' })
}
$line = "PE hardening ($([System.IO.Path]::GetFileName($Path))): " + ($report -join ' ')
$line
Write-Output "::notice title=PE hardening::$line"
if ($env:GITHUB_STEP_SUMMARY) { "### $line" >> $env:GITHUB_STEP_SUMMARY }

if ($problems.Count -gt 0) {
    foreach ($p in $problems) { Write-Output "FAIL: $p" }
    exit 1
}
exit 0
