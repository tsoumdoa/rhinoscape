# Windows v0 packages

`packaging/build.ps1` defaults to two local, unsigned packages into `artifacts/packages/`, which git ignores:

| File | What it is |
| --- | --- |
| `rhinoscape-<version>-win-x64.msi` | Per-user app installer. It needs no administrator rights. It includes the self-contained .NET runtime, the native core with its Cycles, OIDN, Embree and TBB DLLs, and the Cycles HIP kernel in `lib\`. |
| `rhinoscape-<version>-rh8_<n>-win.yak` | Rhino 8 Yak package with `net48\` and `net7.0\` builds of `Rhinoscape.rhp`. |
| `rhinoscape-<version>.contents.txt` | SHA-256 hash, size and path for every file in both packages, plus the commit. |
| `rhinoscape-<version>.SHA256SUMS` | Hashes of the MSI and the .yak. |
| `rhinoscape-<version>-win-x64.wxs` | Generated WiX source, kept for review. |

```powershell
core\build.cmd windows-release-cycles      # native core + HIP kernel, if not built yet
pwsh -File packaging/build.ps1             # build both packages, then run verify.ps1
pwsh -File packaging/verify.ps1 -Msi artifacts/packages/rhinoscape-0.1.0-win-x64.msi -Yak (Get-Item artifacts/packages/rhinoscape-0.1.0-rh8_*-win.yak)
```

Requirements: PowerShell 7.4+, the .NET 10 SDK, a native core build under `core/build`, and Rhino 8. The script uses only Rhino 8's `System\Yak.exe` and never starts Rhino. The first run downloads the WiX 5 dotnet tool from nuget.org into `%TEMP%\rhinoscape-tools`. Every later run reuses that copy.

The script writes all intermediate output to a new `%TEMP%\rhinoscape-pack\<timestamp>` folder, including `obj` and `bin` through `--artifacts-path`. It leaves the checkout's build folders untouched and prints the work folder path. The build packs whatever the working tree contains. `contents.txt` records the commit and whether local changes were present.

Use `-RequireNotices` for release candidates. It uses Python 3 to check the packaged files against the component inventory and verify notice hashes. Review the [known gaps](../notices/index.txt) separately. `-AllowNoHipKernel` permits a CPU-only build. `-SkipSmoke` skips the CPU render. `-SkipVerify` skips verification. `-OutDir` and `-WorkDir` redirect the output folders.

## Installer behaviour

- The MSI installs to `%LOCALAPPDATA%\Programs\rhinoscape`. The folder is fixed: its directory ID is private, so `msiexec` cannot redirect it. The Rhino plugin's [AppLocator](../plugin/src/Rhinoscape.Plugin.Core/AppLocator.cs) checks this folder after the AppPath setting, a copy next to the plugin and a repository dev build. A Yak-installed plugin therefore needs no setting and no `RHINOSCAPE_APP_PATH`.
- The installer writes only to `HKCU\Software\rhinoscape\Installer`: component key paths, `InstallDir` and `Version`. It also adds one Start menu shortcut, which opens the demo scene.
- The MSI contains no custom actions, services, `PATH` or environment changes, or file associations. Uninstall removes the installed files and registry values. It deletes each installed folder only when that folder is empty, so it leaves files added later and the folders holding them. `MajorUpgrade` replaces only earlier packages with the same rhinoscape UpgradeCode.
- The app host uses the Windows GUI subsystem, so neither the shortcut nor the plugin opens a console window. Headless `--smoke` runs still return an exit code. Redirected output still works.

To install for real, run `msiexec /i rhinoscape-0.1.0-win-x64.msi`. Remove it with **Settings > Apps** or `msiexec /x`. Install the plugin by dragging the `.yak` into Rhino 8, or with `yak install <file>`.

## What verify.ps1 checks

The script installs nothing. It reads the MSI tables in read-only mode to check the rules above. It extracts the MSI with an administrative install (`msiexec /a`). This unpacks the files only and creates no product registration, registry values, shortcut or Apps entry. It then checks:

- Every extracted file is byte-identical to the build payload.
- The native core and its DLLs, the HIP kernel and the self-contained runtime are present, and the app host uses the GUI subsystem.
- The `.yak` contains both plugin builds and the manifest, and no RhinoCommon.
- `AppLocator`, loaded from the `.yak`, resolves the extracted install from a Yak-like plugin folder with no setting or environment override.
- ICE validation passes, except for ICE64 on the shared `%LOCALAPPDATA%\Programs` folder, which the package deliberately leaves in place. The ICE61 and ICE91 warnings are expected.
- The extracted app renders the demo scene on Cycles CPU outside the repository and loads `rhinoscape_core.dll` from its own folder.

## Optional publisher signing

For the split Windows build, select a publisher certificate with its private
key in the current user's Personal store. Supply the publisher's timestamp
service and Windows SDK SignTool path explicitly if SignTool is outside PATH.

```powershell
pwsh -File packaging/build.ps1 -SigningThumbprint $thumbprint -TimestampUrl $timestampUrl -SignTool $signTool
pwsh -File packaging/verify.ps1 -Msi $msi -Yak $yak -ExpectedSigner $thumbprint
```

The build signs the staged app host, first-party DLLs, both Rhino plugin
builds and the MSI using SHA-256 and an RFC 3161 timestamp. The Yak archive
contains signed binaries and has its own recorded SHA-256. Verification
checks the timestamp, trust status and publisher thumbprint after extraction.
Signing enables notice checks and requires the render smoke test. The
self-contained private beta uses separate packaging scripts.

## Not covered yet

- A publisher certificate is still required to validate the signed path. The private builds are unsigned.
- A clean-machine install, upgrade and uninstall still need testing. To exercise the extracted packages in Rhino 8, pass the verification directory printed by this script to `tools/m0/run.ps1 -PackageVerificationDir` with your test models.
- The hash check confirms the listed files shipped intact. It cannot determine whether the inventory covers every dependency inside a binary.
- The installer ships the HIP kernels in the local core build. The [0.1.0 candidate](../docs/bench/2026-12-12-photo.md) includes 15 AMD targets. Only gfx1151 (Radeon 8060S) has been tested on hardware. See the [device matrix](../docs/devices.md) for backend availability and CPU fallback.
- x64 Windows 10 or later only. There is no macOS package.
