# Windows packaging

## Single-package Yak beta

The beta bundles both Rhino plugin builds, the renderer, assets, notices and
the .NET runtime. Rhino 8.36 or later on Windows x64 is required. No MSI is
needed. An explicit AppPath or RHINOSCAPE_APP_PATH still takes precedence.

For a local beta, drag the chosen .yak into Rhino, install and restart Rhino.
For a published beta, use PackageManager, enable **Include pre-releases**,
search for **rhinoscape**, install the beta and restart. Run **RhinoscapeOpen**
on a copy of the model. Use **RhinoscapeStatus** for diagnostics and
**RhinoscapeClose** before updating or removing the package. Keep copies of
textures used by saved projects before deleting a package version.

Build either variant in PowerShell 7.4 or later. Each command creates a local
artifact. It never signs, installs or publishes it.

```powershell
core\build.cmd windows-release
pwsh -File packaging/build.ps1 -YakBeta 1 -Reference

core\build.cmd windows-release-cycles
pwsh -File packaging/build.ps1 -YakBeta 1
```

- **artifacts/beta/cpu** contains the CPU preview tracer. It renders the
  live scene with simplified materials and sunlight. No texture sampling,
  HDR panoramas, document lamps, Cycles or GPU denoising.
- **artifacts/beta/cycles** is for local evaluation while the native
  redistribution items in [the plan](../docs/plan.md) remain open.

The two variants have the same package identity. Use only one per release
number and increment the beta number for subsequent uploads. Keep their
directories separate. The verifier compares extracted payloads, checks
the locator and runs the packaged CPU smoke scene. For a live test pass
the printed verification directory to `tools/m0/run.ps1 -Case interior
-PackageVerificationDir <directory> -House <model>` and add `-Reference`
for the CPU variant. The test uses a copy and checks the actual running
executable without setting app or core overrides.

## Separate MSI and connector

`packaging/build.ps1` builds two local, unsigned packages into `artifacts/packages/`, which git ignores:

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

## Not covered yet

- No code signing. Windows SmartScreen will warn about the MSI.
- A clean-machine install, upgrade and uninstall still need testing. To exercise the extracted packages in Rhino 8, pass the verification directory printed by this script to `tools/m0/run.ps1 -PackageVerificationDir` with your test models.
- The hash check confirms the listed files shipped intact. It cannot determine whether the inventory covers every dependency inside a binary.
- The installer ships HIP kernels only for the architectures in the local core build, currently gfx1151. Other AMD GPUs, NVIDIA GPUs and CPU-only machines fall back as the core decides.
- x64 Windows 10 or later only. There is no macOS package.
