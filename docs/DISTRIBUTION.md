# Distribution and release process

CI builds `CD-Ripper-Setup.exe` with `Build-Distributable.ps1`. The EXE is a WiX bundle that embeds an MSI containing the self-contained app and the FLAC encoder. It is an installer, not a portable single-process program.

## How releases are published

1. Every push and pull request to `main` builds the app, runs the self-tests, builds the MSI and EXE, and smoke-tests an MSI install and uninstall on a Windows runner.
2. When a push to `main` succeeds, the publish job reads `Version` from `Directory.Build.props` and creates a GitHub Release tagged `v<Version>` containing `CD-Ripper-Setup.exe` and `SHA256SUMS.txt`.
3. If that release already exists nothing is overwritten. Increase `Version` in `Directory.Build.props` to publish a new release.

The in-app update checker reads the latest GitHub Release and offers the installer download when its version is newer than the installed version. It does not install updates automatically.

## Before sharing widely

- Test the EXE on a clean Windows 10/11 x64 machine and rip a real disc.
- Sign the EXE with a code-signing certificate. Unsigned installers trigger Windows SmartScreen warnings.

## Editing XML or installer files through automation

Repository tooling can rewrite literal web addresses inside files it writes, which corrupted XML in the past. The WiX sources therefore encode their namespace as numeric character references and `Build-Distributable.ps1` rebuilds the namespace at build time. Keep literal web addresses out of automated edits to those files.
