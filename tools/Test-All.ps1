#requires -Version 7.0
<#
.SYNOPSIS
Runs executable tests with compact summaries and scenario timings.
.DESCRIPTION
The default builds the complete solution on every host. Windows executes every
suite; Linux executes the portable Core scenarios and reports the Windows suites
as deferred to GitHub Actions. Use -Suite with -Filter for a focused development
check. -Detailed prints successful scenarios/assertions as well.
-Stress restores extended log-volume, bulk Basepack and full locale/DPI layout
fixtures. -NoBuild requires current outputs.
.EXAMPLE
./tools/Test-All.ps1 -Suite Runtime -Filter Radio -Configuration Release
.EXAMPLE
./tools/Test-All.ps1 -Suite Wpf -Filter 'High-volume diagnostics' -Stress -NoBuild
#>
[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',
    [string]$DotNetPath = $(if ($env:RE_DOTNET_PATH) { $env:RE_DOTNET_PATH } else { 'dotnet' }),
    [string]$TemporaryRoot,
    [ValidateSet('All', 'Core', 'Runtime', 'Wpf')]
    [string]$Suite = 'All',
    [string]$Filter,
    [switch]$NoBuild,
    [switch]$Detailed,
    [switch]$Stress
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ($PSBoundParameters.ContainsKey('Filter') -and [string]::IsNullOrWhiteSpace($Filter)) { throw 'An explicit -Filter must not be empty.' }
if ($Filter -and $Suite -eq 'All') { throw 'A scenario filter requires an explicit -Suite Core, Runtime or Wpf.' }
if (-not $IsWindows -and $Suite -in @('Runtime', 'Wpf')) {
    throw "The $Suite harness requires Windows. Its sources can be edited and compiled here; run the Windows verification workflow on this commit to execute it. Use -Suite Core for local portable scenarios."
}
$root = Split-Path -Parent $PSScriptRoot
# Rule of 2026-11-22: the embedded voice packs may never be ahead of the packs pushed on main of the mission (tools/Sync-VoicePacks.ps1).
if ($Suite -in @('All', 'Core')) { & "$PSScriptRoot/Sync-VoicePacks.ps1" -Mode NotAhead; if ($LASTEXITCODE -ne 0) { throw 'Embedded voice packs are ahead of the mission main.' } }
$previousTemp = $env:TEMP
$previousTmp = $env:TMP
$previousTmpDir = $env:TMPDIR

function Invoke-CheckedSuite {
    param([string]$Executable, [string[]]$Arguments, [string]$CompletionPattern)
    $output = @(& $Executable @Arguments 2>&1)
    $exitCode = $LASTEXITCODE
    $output | ForEach-Object { Write-Output $_ }
    if ($exitCode -ne 0) { throw "Test process failed with exit code $exitCode." }
    if (-not ($output | Select-String -Pattern $CompletionPattern)) {
        throw 'Test process exited without its completion report; refusing a false-green result.'
    }
}

Push-Location $root
try {
    if ($TemporaryRoot) {
        $temp = [IO.Path]::GetFullPath($TemporaryRoot)
        [IO.Directory]::CreateDirectory($temp) | Out-Null
        $env:TEMP = $temp
        $env:TMP = $temp
        $env:TMPDIR = $temp
    }
    # NoBuild is explicit: callers must have built the current source/configuration.
    # Core's payload checks inspect the Windows outputs even on a Linux host.
    # Cross-compilation does not claim that those applications can run on Linux.
    if (-not $NoBuild) {
        $buildTarget = switch ($Suite) {
            'Runtime' { 'tests/CompanionRuntime.Tests/CompanionRuntime.Tests.csproj' }
            'Wpf' { 'tests/RandomEverywhereInstaller.App.Tests/RandomEverywhereInstaller.App.Tests.csproj' }
            default { 'RandomEverywhereInstaller.slnx' }
        }
        $timer = [Diagnostics.Stopwatch]::StartNew()
        $buildOutput = @(& $DotNetPath build $buildTarget -c $Configuration -m:1 --disable-build-servers 2>&1)
        $buildExitCode = $LASTEXITCODE
        if ($Detailed -or $buildExitCode -ne 0) { $buildOutput | ForEach-Object { Write-Output $_ } }
        else { $buildOutput | Where-Object { "$_" -match '\bwarning\b' -and "$_" -notmatch '^\s*0 Warning' } | ForEach-Object { Write-Output $_ } }
        if ($buildExitCode -ne 0) { throw "Build failed with exit code $buildExitCode." }
        Write-Output ("BUILD {0} passed in {1:N2}s" -f $Configuration, $timer.Elapsed.TotalSeconds)
    } else { Write-Output "NoBuild: using existing $Configuration outputs; source freshness is the caller's responsibility." }
    $testArguments = @()
    if ($Filter) { $testArguments += @('--filter', $Filter) }
    if ($Detailed) { $testArguments += '--verbose' }
    if ($Stress) { $testArguments += '--stress' }
    $suiteFailures = [Collections.Generic.List[string]]::new()
    $suites = @(
        @{ Id = 'Core'; Name = 'Core / installer'; Executable = $DotNetPath; Arguments = @("tests/RandomEverywhereInstaller.Tests/bin/$Configuration/net10.0/RandomEverywhereInstaller.Tests.dll") + $testArguments; CompletionPattern = '^All [1-9][0-9]* tests passed\.$' },
        @{ Id = 'Runtime'; Name = 'Runtime / audio'; Executable = "./tests/CompanionRuntime.Tests/bin/$Configuration/net48/CompanionRuntime.Tests.exe"; Arguments = $testArguments; CompletionPattern = '^All [1-9][0-9]* runtime/audio scenarios passed\.' },
        @{ Id = 'Wpf'; Name = 'Headless WPF'; Executable = $DotNetPath; Arguments = @("tests/RandomEverywhereInstaller.App.Tests/bin/$Configuration/net10.0-windows/RandomEverywhereInstaller.App.Tests.dll") + $testArguments; CompletionPattern = '^[1-9][0-9]*/[1-9][0-9]* passed; 0 failed\.' }
    )
    foreach ($suiteInfo in $suites) {
        if ($Suite -ne 'All' -and $suiteInfo.Id -ne $Suite) { continue }
        if (-not $IsWindows -and $suiteInfo.Id -ne 'Core') {
            Write-Output "DEFERRED $($suiteInfo.Name): requires Windows; not executed locally. The Windows verification workflow must pass on this commit before promotion or distribution."
            continue
        }
        try {
            Invoke-CheckedSuite -Executable $suiteInfo.Executable -Arguments $suiteInfo.Arguments -CompletionPattern $suiteInfo.CompletionPattern
        }
        catch {
            $suiteFailures.Add("$($suiteInfo.Name): $($_.Exception.Message)")
            Write-Output "FAILED SUITE: $($suiteInfo.Name): $($_.Exception.Message)"
        }
    }
    if ($suiteFailures.Count -ne 0) {
        throw ($suiteFailures -join [Environment]::NewLine)
    }
}
finally {
    $env:TEMP = $previousTemp
    $env:TMP = $previousTmp
    $env:TMPDIR = $previousTmpDir
    Pop-Location
}
