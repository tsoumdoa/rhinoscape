<img src="assets/icon.svg" width="64" height="64" alt="">

# rhinoscape

Rhinoscape renders architectural stills and diagrams in a separate window
that follows the active Rhino view or lets you [walk and fly independently](docs/photo.md#navigate-the-model).
The project name and public licence
are pending review.

[Design](docs/design-doc.md) · [Release plan](docs/plan.md) · [Beta.3 checks](docs/bench/2026-12-13-beta3.md) · [Photo validation](docs/bench/2026-12-12-photo.md)

**Private Windows 0.1.0 candidate.** [Photo](docs/photo.md) and
[Line and Muted](docs/v0.md) render live in Rhino 8.
The source after that candidate adds [AO, Toon, Sketch, Blueprint, X-ray and Resin](docs/modes.md),
clay and layer surfaces, and [a background per mode](docs/backgrounds-and-ao-overlay.md).
Save the preview, render a larger PNG or export
a multi-channel OpenEXR. The [Windows packaging guide](packaging/README.md)
covers the unsigned app installer and Rhino plugin. Review the
[release blockers](docs/v0.md#before-public-distribution) before sharing binaries.

**Update both packages together.** The plugin and app now speak protocol 2.
Use [Rhino lighting or six bundled panoramas](docs/lighting.md), apply one of
[32 materials](docs/library.md), and [save settings per named view](docs/named-views.md).

**M0 passed on Windows with Rhino 8 and the Radeon 8060S.** The published app
rendered all three prepared views within the preview budget and recovered
the edited scene after an app restart. [Results and repeat instructions](docs/bench/2026-12-12-m0.md).

- [Initial implementation audit](docs/implementation-audit.md) · [Small-scene evidence](docs/bench/rhino-8-live/)
- [Original design reviews](docs/reviews/)
- [M0 spike scope and decisions](docs/m0.md)
- [Plugin ↔ app protocol](docs/protocol.md)

| Folder | What |
|---|---|
| `core/` | C++ render core (Cycles + reference CPU backend, look pipeline) behind a C API |
| `protocol/` | Shared C# protocol library |
| `plugin/` | RhinoCommon plugin (Rhino 8) |
| `app/` | Avalonia app |
| `tools/` | Benchmark and dependency build scripts |

## Run the Windows prototype

Use .NET 10 and an x64 C++ toolchain. For the Cycles backend
first follow [the dependency build](docs/cycles-build.md). For a local CPU
reference build without Cycles, use `core\build.cmd windows-release` instead.
If several builds exist the app prefers `release-cycles`.

```powershell
core\build.cmd windows-release-cycles
dotnet build rhinoscape.slnx -c Release
dotnet test rhinoscape.slnx -c Release --no-build
dotnet run --project app/src/Rhinoscape.App -c Release --no-build -- --demo
```

For live sync, load `plugin/src/Rhinoscape.Plugin/bin/Release/net7.0/Rhinoscape.rhp`
in Rhino 8. Run `RhinoscapeOpen`, then `RhinoscapeStatus` for diagnostics or
`RhinoscapeClose` to stop sync. The plugin looks for the app in the build tree.
Set `RHINOSCAPE_APP_PATH` before launching Rhino to select a specific executable.
Opening the renderer leaves the document untouched. Applying a material or
saving or forgetting named-view settings edits the Rhino document in memory.
Save in Rhino to keep the change.
