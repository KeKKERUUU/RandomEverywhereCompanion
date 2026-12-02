#requires -Version 5.1
[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)][string]$CompilerPath,
    [Parameter(Mandatory=$true)][string]$PublishDirectory,
    [string]$OutputDirectory = "$PSScriptRoot/../artifacts/setup"
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$publish = (Resolve-Path -LiteralPath $PublishDirectory).Path
$exe = Join-Path $publish 'RandomAndEverywhereCompanion.exe'
if (-not (Test-Path -LiteralPath $exe -PathType Leaf)) { throw 'Publish the companion before building setup.' }
foreach ($required in @('RandomAndEverywhereCompanion.dll','RandomAndEverywhereCompanion.runtimeconfig.json','RandomAndEverywhereCompanion.deps.json','coreclr.dll','Runtime\CompanionRuntime.exe','Runtime\SimConnect.dll')) {
    if (-not (Test-Path -LiteralPath (Join-Path $publish $required) -PathType Leaf)) { throw 'Setup requires InstalledWinX64 output, not the portable single EXE. Missing: ' + $required }
}
$version = [Diagnostics.FileVersionInfo]::GetVersionInfo($exe).ProductVersion.Split('+')[0]
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw "Unexpected application version: $version" }
[xml]$project = Get-Content -LiteralPath (Join-Path $root 'src/RandomEverywhereInstaller.App/RandomEverywhereInstaller.App.csproj')
if ($project.Project.PropertyGroup.Version -ne $version) { throw 'The published EXE version differs from the source version.' }
$output = [IO.Path]::GetFullPath($OutputDirectory)
[IO.Directory]::CreateDirectory($output) | Out-Null
if (($output + '\').StartsWith($publish + '\', [StringComparison]::OrdinalIgnoreCase)) { throw 'Setup output must be outside the installed payload directory.' }
# Enumerate validated build artifacts into exact entries; Inno never receives recursive wildcards.
$pending = [Collections.Generic.Stack[string]]::new(); $pending.Push($publish)
$files = [Collections.Generic.List[object]]::new()
while ($pending.Count -gt 0) {
    $directory = Get-Item -LiteralPath $pending.Pop()
    for ($ancestor = $directory; $null -ne $ancestor; $ancestor = $ancestor.Parent) {
        if (($ancestor.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw 'Linked build directory rejected.' }
    }
    foreach ($entry in Get-ChildItem -LiteralPath $directory.FullName -Force) {
        if (($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw 'Linked build entry rejected.' }
        if ($entry.PSIsContainer) { $pending.Push($entry.FullName); continue }
        if ($entry.Extension -notin @('.exe','.dll','.json','.config','.txt','.md') -or $entry.FullName -match '["{}]') { throw 'Unexpected publish artifact: ' + $entry.Name }
        $relative = $entry.FullName.Substring($publish.Length).TrimStart('\','/')
        $destination = '{app}'
        $relativeDirectory = [IO.Path]::GetDirectoryName($relative)
        if ($relativeDirectory) { $destination += '\' + $relativeDirectory }
        $files.Add([pscustomobject]@{Source=$entry.FullName; Relative=$relative; Destination=$destination; SHA256=(Get-FileHash -LiteralPath $entry.FullName -Algorithm SHA256).Hash; Length=$entry.Length})
    }
}
$include = Join-Path $output 'SetupPayloadFiles.iss'
$checks = Join-Path $output 'SetupPayloadChecks.iss'
$files | Sort-Object Relative | ForEach-Object { 'Source: "' + $_.Source + '"; DestDir: "' + $_.Destination + '"; Flags: ignoreversion' } | Set-Content -LiteralPath $include -Encoding UTF8
$files | Sort-Object Relative | ForEach-Object { "Result := DestinationError(ExpandConstant('{app}\" + $_.Relative.Replace("'", "''") + "')); if Result <> '' then Exit;" } | Set-Content -LiteralPath $checks -Encoding UTF8
$files | Sort-Object Relative | Select-Object Relative,SHA256,Length | ConvertTo-Json -Depth 3 | Set-Content -LiteralPath (Join-Path $output 'installed-payload-hashes.json') -Encoding UTF8
& $CompilerPath "/DPublishDir=$publish" "/DPayloadFiles=$include" "/DPayloadChecks=$checks" "/DAppVersion=$version" "/DOutputDir=$output" (Join-Path $PSScriptRoot 'setup/Companion.iss')
if ($LASTEXITCODE -ne 0) { throw "Setup compilation failed: $LASTEXITCODE" }
Get-FileHash -Algorithm SHA256 -LiteralPath (Join-Path $output 'RandomEverywhereCompanionSetup.exe')
