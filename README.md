<img src="assets/icon.svg" width="64" height="64" alt="">

# rhinoscape

An open-source renderer for Rhino (working name). A separate app, live-linked to
Rhino, built on Cycles, aimed at tasteful realistic stills and clean diagrams
with almost no setup. Private until v0.

**v0 in progress.** [Clay, Line and PNG export](docs/v0.md) now work from
the live viewport. Try `--demo --mode line` after building the app and core.

**M0 passed on Windows with Rhino 8 and the Radeon 8060S.** The published app
rendered all three prepared views within the preview budget and recovered
the edited scene after an app restart. [Results and repeat instructions](docs/bench/2026-12-12-m0.md).

- [Initial implementation audit](docs/implementation-audit.md) · [Small-scene evidence](docs/bench/rhino-8-live/)
- [Design doc](docs/design-doc.md) and the [reviews](docs/reviews/)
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

Use branch `m0-spike`, .NET 10 and an x64 C++ toolchain. For the Cycles backend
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
Opening a session adds a document ID to Rhino's string table, so use a copy for testing.
