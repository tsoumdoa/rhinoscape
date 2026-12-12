<img src="assets/icon.svg" width="64" height="64" alt="">

# rhinoscape

An open-source renderer for Rhino (working name). A separate app, live-linked to
Rhino, built on Cycles, aimed at tasteful realistic stills and clean diagrams
with almost no setup. Private until v0.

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
