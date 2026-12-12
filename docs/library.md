# Material library (F8)

Design doc F8: a curated library of about 30 CC0 materials at real-world scale,
applied by drag and drop. The app shows the library; the Rhino plugin writes a
Rhino **Physically Based** material into the open .3dm and assigns it, as one
undoable step. Nothing is saved: the model changes in memory like any other
edit, and you save it in Rhino if you want to keep the change.

## Using it

The **Materials** drawer sits in the side panel above *Third-party notices*.

- Pick a category or *All*, then a swatch. The details line shows the tile size
  and the source.
- **Drag a swatch onto the rendered image.** The object under the pointer gets
  the material. For geometry inside a block the whole outermost block instance
  gets it (its content shows the material where that content uses *By Parent*).
- **Drag a swatch onto a layer** in the layer list, or select a layer and click
  **Apply to layer**. This sets the layer's render material; objects whose
  material source is *By Layer* show it.
- **Apply to selection** assigns the material to the objects selected in Rhino.
  The button shows how many are selected.
- Undo in Rhino (`Ctrl+Z`). One request is one undo step, named *Apply material
  …*.

Applying the same library material again reuses the material already in the
model. It is recognised by the first line of the material's notes,
`rhinoscape-library:<key>:<fingerprint>`; the fingerprint changes when the
library entry changes, and then a new material is created. You can rename the
material in Rhino; keep the first notes line if you want it to be reused.

Requests are refused, with a message in the drawer and nothing changed, when:
nothing is selected, the drop is not on an object, the object or its layer is
locked, the layer was renamed or deleted since the list was sent, a Rhino
command is running, the app and plugin have different libraries, the
library's files are missing or changed, or the Rhino session ended. The app
sends one request at a time and gives up after 15 s without an answer.

## Materials

Sizes are the real-world width × height of one texture tile in metres. Untextured
materials (–) are pure parameters. *est.* marks scans whose source publishes no
dimensions; the size is a judgement from the scan.

| Material | Key | Category | Tile (m) | Source |
| --- | --- | --- | --- | --- |
| Oak | `oak` | Wood | 1.83 | [Poly Haven oak_veneer_01](https://polyhaven.com/a/oak_veneer_01) |
| Walnut | `walnut` | Wood | 1.8 | [Poly Haven walnut_veneer](https://polyhaven.com/a/walnut_veneer) |
| Ash | `ash` | Wood | 1 | [Poly Haven ash_veneer](https://polyhaven.com/a/ash_veneer) |
| Timber floorboards | `timber-floorboards` | Wood | 1.7 | [Poly Haven wood_floor](https://polyhaven.com/a/wood_floor) |
| Herringbone parquet | `herringbone-parquet` | Wood | 3.4 | [Poly Haven herringbone_parquet](https://polyhaven.com/a/herringbone_parquet) |
| Plywood | `plywood` | Wood | 0.5 | [Poly Haven plywood](https://polyhaven.com/a/plywood) |
| Cork | `cork` | Wood | 0.5 (est.) | [ambientCG Cork002](https://ambientcg.com/view?id=Cork002) |
| Travertine | `travertine` | Stone | 1.2 | [ambientCG Travertine009](https://ambientcg.com/view?id=Travertine009) |
| Terrazzo | `terrazzo` | Stone | 0.65 | [ambientCG Terrazzo019M](https://ambientcg.com/view?id=Terrazzo019M) |
| White marble | `marble` | Stone | 1.5 (est.) | [ambientCG Marble012](https://ambientcg.com/view?id=Marble012) |
| Slate floor | `slate` | Stone | 2.29 | [Poly Haven slate_floor](https://polyhaven.com/a/slate_floor) |
| Red brick | `red-brick` | Stone | 1.4 | [Poly Haven red_brick](https://polyhaven.com/a/red_brick) |
| Gravel | `gravel` | Stone | 2 | [Poly Haven gravel_floor_02](https://polyhaven.com/a/gravel_floor_02) |
| Board-formed concrete | `board-formed-concrete` | Concrete | 1.8 | [Poly Haven wood_textured_concrete](https://polyhaven.com/a/wood_textured_concrete) |
| Smooth concrete | `smooth-concrete` | Concrete | 2.71 | [Poly Haven concrete_wall_008](https://polyhaven.com/a/concrete_wall_008) |
| Cast concrete | `cast-concrete` | Concrete | 2 | [Poly Haven concrete_wall_004](https://polyhaven.com/a/concrete_wall_004) |
| Lime plaster | `lime-plaster` | Plaster | 1 | [Poly Haven white_plaster_02](https://polyhaven.com/a/white_plaster_02) |
| Clay plaster | `clay-plaster` | Plaster | 2 | [Poly Haven clay_plaster](https://polyhaven.com/a/clay_plaster) |
| White paint | `white-paint` | Plaster | – | rhinoscape |
| White tiles | `white-tiles` | Tiles | 1.27 | [Poly Haven long_white_tiles](https://polyhaven.com/a/long_white_tiles) |
| Terracotta tiles | `terracotta-tiles` | Tiles | 2.08 | [Poly Haven terracotta_floor_tiles](https://polyhaven.com/a/terracotta_floor_tiles) |
| Linen | `linen` | Fabric | 0.4 | [ambientCG Fabric066](https://ambientcg.com/view?id=Fabric066) |
| Wool herringbone | `wool` | Fabric | 0.27 × 0.28 | [Poly Haven poly_wool_herringbone](https://polyhaven.com/a/poly_wool_herringbone) |
| Velvet | `velvet` | Fabric | 0.28 × 0.27 | [Poly Haven velour_velvet](https://polyhaven.com/a/velour_velvet) |
| Brushed steel | `brushed-steel` | Metal | – | rhinoscape |
| Brass | `brass` | Metal | – | rhinoscape |
| Aluminium | `aluminium` | Metal | – | rhinoscape |
| Blackened steel | `blackened-steel` | Metal | – | rhinoscape |
| Clear glass | `clear-glass` | Glass | – | rhinoscape |
| Frosted glass | `frosted-glass` | Glass | – | rhinoscape |
| Fluted glass | `fluted-glass` | Glass | 0.16 | rhinoscape (generated normal map, 20 mm half-round flutes) |
| Water | `water` | Glass | 2 | rhinoscape (generated ripple normal map) |

All scans are CC0 1.0 (Poly Haven, ambientCG). The generated maps are CC0 as
well. [`assets/materials/SOURCES.txt`](../assets/materials/SOURCES.txt) lists
for every material the author, page, the exact downloaded file URLs and their
SHA-256; it ships as `ThirdPartyNotices/materials.txt`.

## What gets written into the model

For each request the plugin builds one Rhino material:

- Physically Based: base colour, metallic, roughness, specular, opacity, IOR and
  opacity roughness from the catalogue.
- Textures in the PBR *Base Color* and *Roughness* slots and the *Bump / Normal*
  slot, for textured materials. Rhino detects the normal maps (OpenGL
  convention) and uses them as normal maps.
- Every texture uses **WCS box** projection, with repeat `1 / tile size` per
  metre. RhinoCommon defines the WCS repeat per metre of the model, so the
  scale is real-world in any unit system and needs no UV mapping.
- The material's notes: the marker line, the source and licence, the tile size.

The texture paths point at the installed app's `Materials` folder. Rhino's
*Save small* / *Save with textures* (or `EmbedFilesInDocument`) embeds them if
the .3dm must travel without rhinoscape.

Assignment to objects sets *material source = object*. Assignment to a layer
changes only the layer's render material, not the objects' material sources.
Both happen inside one `BeginUndoRecord`/`EndUndoRecord`, including the
material's creation.

The change reaches the app through the normal scene sync, like an edit made
in Rhino. How the app renders the textures (WCS box mapping, normal maps) is
the material translation's job (F6); see `Materials.cs` and
`MaterialTextures.cs`.

## How it works

### Library files

`assets/materials/` holds one folder per material (`color.jpg`,
`roughness.jpg`, `normal.jpg` or `normal.png`, `swatch.jpg`) and
`library.json`. The app build copies them to `Materials/` next to
`Rhinoscape.App.exe`; the packaged app must keep that folder there, because the
plugin reads the library from the app it launches (`<app folder>/Materials`).

`library.json` (`format: rhinoscape-material-library`, `version: 1`) is parsed
by `MaterialCatalog` in the protocol library, strictly: unknown map kinds,
duplicate keys or properties, values out of range, non-CC0 licences, file names
with path separators or `..`, and maps not listed in `files` are rejected. Every
file is listed with its SHA-256. The catalogue digest is the SHA-256 of the
`library.json` bytes.

### Security model

The app never sends a path. A request names a **material key**
(`[a-z0-9][a-z0-9-]*`, ≤ 64 bytes) and the digest of the app's catalogue. The
plugin:

1. checks on the Rhino UI thread that the request belongs to the live session
   (the pipe server answers `StaleSession` itself for another session id, and
   the plugin checks again against the current server and session);
2. refuses while a Rhino command runs;
3. loads its own catalogue from `<app folder>/Materials/library.json` and
   refuses if the digest differs from the app's;
4. resolves the key's files only through the catalogue (listed names, inside
   that material's folder) and verifies each file's SHA-256 before Rhino sees
   the path.

A viewport drop sends a ray (origin and direction in scene metres), not an
object id. The plugin picks against the scene it last committed to the app, so
the hit is what the app shows, sections included. Layer targets carry the
session layer id and the full path the app showed; a renamed layer is refused.

### Protocol: messages 60–64

Control messages outside the scene batches, like the named-view messages.
`SceneServer` raises `MaterialAssignRequested(sessionId, request)` and sends
with `SendMaterialLibrary(sessionId, message)`; `SceneClient` sends with
`SendMaterialAssign(request)` (only for its live session) and raises
`MaterialAssignCompleted` and `SelectionCountReceived`.

| Id | Direction | Message | Fields |
| --- | --- | --- | --- |
| 60 | app → plugin | `MaterialAssign` | `RequestId` u32, `SessionId` GUID, `CatalogDigest` str (≤ 64 B), `MaterialKey` str (≤ 64 B), `Target` u8 (0 Selection, 1 Layer, 2 Ray), `LayerId` u32, `LayerPath` str (≤ 4096 B), `RayOrigin` vector, `RayDirection` vector |
| 61 | plugin → app | `MaterialAssignResult` | `RequestId` u32, `Status` u8, `MaterialName` str, `ObjectCount` u32, `Message` str |
| 62 | plugin → app | `SelectionCount` | `Count` u32: renderable selected objects; at session start and on selection changes |
| 63–64 | | reserved | decode failure |

`Status`: 0 Applied, 1 NothingSelected, 2 NothingHit, 3 UnknownMaterial,
4 UnknownLayer, 5 CatalogMismatch, 6 StaleSession, 7 Busy, 8 Locked,
9 LibraryUnavailable, 10 Failed, 11 Invalid. Unknown `Target` or `Status`
bytes are decode failures. `ObjectCount` is the number of objects changed, or
for a layer the number of objects on it that use the layer material.

### Code

| File | Role |
| --- | --- |
| `protocol/src/Rhinoscape.Protocol/MaterialLibraryMessages.cs` | Messages 60–64 |
| `protocol/src/Rhinoscape.Protocol/MaterialCatalog.cs` | `library.json` parser, file resolution and verification |
| `protocol/src/Rhinoscape.Protocol/SceneServer.MaterialLibrary.cs`, `SceneClient.MaterialLibrary.cs` | Session-bound send and receive |
| `plugin/src/Rhinoscape.Plugin.Core/MaterialLibrary/` | `ScenePicker` (ray picking), `MaterialLibraryPlanner` (validation, plans, markers) |
| `plugin/src/Rhinoscape.Plugin.Core/SceneStore.MaterialLibrary.cs` | Committed-scene visit, instance → root object, layer id → Rhino layer |
| `plugin/src/Rhinoscape.Plugin/MaterialLibraryLink.cs` | Rhino side: UI thread, undo, material creation, selection count |
| `app/src/Rhinoscape.App/Library/` | Catalogue loading, viewport rays, layer list, drag data |
| `app/src/Rhinoscape.App/ViewModels/MaterialLibraryViewModel.cs` | Drawer state, one request at a time |
| `app/src/Rhinoscape.App/Views/MaterialLibraryView.axaml`, `MaterialDrop.cs` | Drawer and viewport drop |
| `app/src/Rhinoscape.App/Sync/MaterialLibrarySession.cs` | Wires the drawer to the protocol client |

Tests: `MaterialLibraryTests.cs` in the protocol, plugin core and app test
projects. The protocol test checks the shipped library: every file exists with
its digest, every folder is catalogued, every source URL is in `SOURCES.txt`.

## Checking it live

`plugin/tests/rhino-materials/run-materials.ps1 -Model <model.3dm>` copies the
model to a temp folder, opens only the copy in Rhino 8 and plays the app with
`MaterialClient`: refusals, selection assignment with reuse and two undos, a
layer assignment and undo, a viewport drop that must change only the object
hit, and a miss. Rhino quits without saving, and the script checks the copy is
unchanged on disk. It needs the plug-in built and a licensed Rhino.

Check scale by eye as well, on a model copy in millimetres and one in metres:
drop *Red brick* on a wall and compare the brick size in Rhino's Rendered
viewport with the app's image. They must match in both units.

## Rebuilding the library

```powershell
python -I tools/materials/build_library.py --cache <scratch folder>
```

The script downloads the listed Poly Haven (1k JPG) and ambientCG (1K-JPG)
assets (cached; Poly Haven downloads are checked against their published size
and MD5), resizes them (colour 1024 px, fabrics
512 px; roughness and normal 512 px), generates the fluted-glass and water
normal maps and the swatches (0.5 m at real scale), and rewrites
`library.json` and `SOURCES.txt`. Run the protocol tests afterwards. The
library is about 6.4 MB.

## Limits

- Box mapping, not UV: long thin boards keep the scan's grain direction in
  world X/Y/Z, not along the object.
- Scans whose source gives no size (cork, marble) are estimated.
- A drop on block content assigns to the outermost block instance; content
  with its own material does not change. Edit the block to change it.
- The texture paths are absolute to this installation. Moving or uninstalling
  the app leaves the .3dm's textures missing unless they were embedded.
