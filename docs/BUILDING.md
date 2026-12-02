# Building Companion

Pilots can get the Windows installer from [Releases](https://github.com/KeKKERUUU/RandomEverywhereCompanion/releases). These steps are for contributors building the public source.

Use Git, PowerShell 7 and the .NET SDK specified by [global.json](../global.json). Run from the repository root in a full checkout.

```powershell
./tools/Test-All.ps1 -Configuration Debug
./tools/Test-All.ps1 -Configuration Release
dotnet publish src/RandomEverywhereInstaller.App -c Release -p:PublishProfile=InstalledWinX64 -o artifacts/installed
./tools/Build-Setup.ps1 -CompilerPath (Get-Command ISCC.exe).Source -PublishDirectory artifacts/installed
```

Creating the installer requires Windows and Inno Setup 6. The default edition follows Stable. For a portable executable, use the SlimWinX64 publish profile. Linux supports cross-compilation and the portable tests. Windows runs the WPF and audio test suites.
