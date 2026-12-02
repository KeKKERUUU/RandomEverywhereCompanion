<#
.SYNOPSIS
Keeps the embedded voice packs (EN, DE, FR) equal to the ones PUSHED on main of the HEMS mission repository.
.DESCRIPTION
Rule of 2026-11-22 (Andrew): the Companion may NEVER hold a voice pack that is newer than, or different from, the one the mission has
published. The mission repository (voicepacks/*.xml on origin/main) is the single source of truth; the copies in
src/RandomEverywhereInstaller.CompanionRuntime/VoicePacks/ are only a delivery copy. The version number of a pack is owned by the
mission (voicepacks/pack-ledger.json, tools/pack-versions.js there): one version identifies exactly one content.
The source is always the mission main as pushed, never a working tree: the local mission repository after `git fetch`
(git show origin/main:voicepacks/XX.xml) or, when it is not present (CI, other machines), raw.githubusercontent.com.
  -Mode Exact     (default) fails on any difference in version, basever or content (line endings ignored). Used by the pre-push gate.
  -Mode NotAhead  fails only when the embedded pack is ahead of the mission (higher version, or same version with other content).
                  Used by CI, where the mission may have moved on after the Companion commit.
  -Apply          copies the pushed mission packs over the embedded ones (never the other way round).
  -Working        (preparation only) reads the packs of the mission working tree instead of origin/main; the check then always fails
                  with a reminder to push the mission first, so it can never be used to pass a gate.
#>
[CmdletBinding()]
param(
    [switch]$Apply,
    [ValidateSet('Exact', 'NotAhead')][string]$Mode = 'Exact',
    [switch]$Working,
    [string]$MissionRepo = $env:HEMS_MISSION_REPO,
    [string]$RawBase = 'https://raw.githubusercontent.com/davierosoft/HEMS-random-everywhere-mission/main/voicepacks',
    [string[]]$Packs = @('EN', 'DE', 'FR')
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$target = Join-Path $repoRoot 'src\RandomEverywhereInstaller.CompanionRuntime\VoicePacks'
$hasLocal = (-not [string]::IsNullOrWhiteSpace($MissionRepo)) -and [IO.Directory]::Exists([IO.Path]::Combine($MissionRepo, '.git'))

function Get-MissionPackText([string]$Pack) {
    if ($Working) { return [IO.File]::ReadAllText((Join-Path $MissionRepo "voicepacks\$Pack.xml"), [Text.Encoding]::UTF8) }
    if ($hasLocal) {
        # read the bytes as UTF-8: the console code page of PowerShell would mangle the umlauts and accents of DE and FR
        $psi = New-Object Diagnostics.ProcessStartInfo 'git', "-C `"$MissionRepo`" show origin/main:voicepacks/$Pack.xml"
        $psi.RedirectStandardOutput = $true; $psi.UseShellExecute = $false
        $psi.StandardOutputEncoding = [Text.Encoding]::UTF8
        $proc = [Diagnostics.Process]::Start($psi)
        $text = $proc.StandardOutput.ReadToEnd(); $proc.WaitForExit()
        if ($proc.ExitCode -eq 0 -and $text) { return $text }
        throw "git show origin/main:voicepacks/$Pack.xml failed in $MissionRepo (run git fetch there)."
    }
    $response = Invoke-WebRequest -Uri "$RawBase/$Pack.xml" -UseBasicParsing
    return [Text.Encoding]::UTF8.GetString($response.RawContentStream.ToArray())
}

function Get-PackInfo([string]$Raw) {
    $m = [regex]::Match($Raw, '<voicepack\b[^>]*>')
    $tag = $m.Value
    $ver = [regex]::Match($tag, '\sversion="([^"]*)"').Groups[1].Value
    $base = [regex]::Match($tag, '\sbasever="([^"]*)"').Groups[1].Value
    $norm = $Raw.TrimStart([char]0xFEFF).Replace("`r`n", "`n")
    $sha = [BitConverter]::ToString([Security.Cryptography.SHA256]::Create().ComputeHash([Text.Encoding]::UTF8.GetBytes($norm))).Replace('-', '').Substring(0, 12).ToLower()
    [pscustomobject]@{ Version = $ver; Basever = $base; Hash = $sha; Text = $Raw }
}

if ($hasLocal -and -not $Working) {
    & git -C $MissionRepo fetch --quiet origin
    if ($LASTEXITCODE -ne 0) { Write-Warning 'git fetch of the mission repository failed: the local origin/main may be stale.' }
}

$different = @(); $ahead = @()
foreach ($p in $Packs) {
    $si = Get-PackInfo (Get-MissionPackText $p)
    $t = Join-Path $target "$p.xml"
    $ti = if (Test-Path -LiteralPath $t) { Get-PackInfo ([IO.File]::ReadAllText($t, [Text.Encoding]::UTF8)) } else { [pscustomobject]@{ Version = '0'; Basever = '-'; Hash = 'missing'; Text = '' } }
    $same = $si.Hash -eq $ti.Hash
    $line = '{0}: mission main v{1} base {2} [{3}]  embedded v{4} base {5} [{6}]' -f $p, $si.Version, $si.Basever, $si.Hash, $ti.Version, $ti.Basever, $ti.Hash
    if ($same) { Write-Host "OK   $line"; continue }
    $different += $p
    $isAhead = ([int]$ti.Version -gt [int]$si.Version) -or ([int]$ti.Version -eq [int]$si.Version)
    if ($isAhead) { $ahead += $p }
    Write-Host ("DIFF {0}{1}" -f $line, $(if ($isAhead) { '  <- AHEAD of or different from the mission' } else { '  <- behind the mission' }))
    if ($Apply) {
        # keep the checkout line endings of the embedded copy out of the picture: the mission text is written as is
        [IO.File]::WriteAllText($t, $si.Text, (New-Object Text.UTF8Encoding($false)))
        Write-Host "     copied $p.xml from the mission main"
    }
}

if ($Working -and -not $Apply) {
    Write-Error 'The check read the mission working tree: push the mission first, then run this script without -Working (the gate reads the pushed main).'
    exit 1
}
if (-not $Apply) {
    if ($Mode -eq 'Exact' -and $different.Count -gt 0) {
        Write-Error ("Embedded voice packs are not the ones of the mission main: {0}. Push the mission first, then run tools\Sync-VoicePacks.ps1 -Apply and the tests." -f ($different -join ', '))
        exit 1
    }
    if ($Mode -eq 'NotAhead' -and $ahead.Count -gt 0) {
        Write-Error ("Embedded voice packs are ahead of, or different from, the mission main: {0}. The Companion must never be newer than the mission: push the mission first." -f ($ahead -join ', '))
        exit 1
    }
}
if ($Apply -and $different.Count -gt 0) { Write-Host 'Packs updated: run the official tests, update the pin test and ARTIFACTS.md, and add the change to the session report.' }
exit 0
