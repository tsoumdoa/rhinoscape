# Plugin ↔ app protocol (v2)

The Rhino plugin and the app talk over one duplex named pipe. Small control
messages travel in the pipe; mesh buffers travel through memory-mapped files.
The C# library `protocol/` (`Rhinoscape.Protocol`) is the only implementation and
is shared by both sides. This document is the spec it implements.

Design goals, from the reviews (docs/reviews): a stale scene is worse than a
visible disconnect. So every connection has an identity, every update has a
revision, and any gap is repaired by a full snapshot, never by guessing.

## Roles and connection

- The **plugin is the server**. On `RhinoscapeOpen` it creates
  `\\.\pipe\rhinoscape-<rhinoProcessId>-<docSerial>` and launches the app with
  `--pipe <name>`. If the app is already running for that document it is
  focused instead.
- The **app is the client**. It connects, sends `Hello`, and reconnects with
  back-off if the pipe breaks. A broken pipe is shown in the UI as
  "Disconnected". An intentional Goodbye closes the linked window.
- One connection = one **session** (`SessionId`, a GUID minted by the plugin per
  accepted connection). Reconnecting always starts a new session and a fresh
  snapshot.

## Framing

Each frame: `u32 length (LE, bytes after this field)` · `u16 type` ·
`payload`. Payloads are a compact binary encoding written by
`Rhinoscape.Protocol` (little-endian, length-prefixed UTF-8 strings, doubles for
transforms and camera, floats for colours). Max frame 16 MiB; meshes never
travel in frames.

Encoding details: integers fixed width; `bool` = 1 byte (0/1, anything else is
a decode failure); string = u32 byte length + UTF-8, with length `0xFFFFFFFF`
meaning null for the optional fields (`BaseColorTexture`, `HdriPath`); GUID =
16 bytes in `Guid.ToByteArray()` order; colour = 3 × f32; vector = 3 × f64.
Fields are written in the order listed in the tables below; a payload with
trailing bytes is a decode failure. Type ids (u16): Hello 1, Welcome 2, Error 3,
Goodbye 4, Ping 5, Pong 6, SnapshotBegin 10, SnapshotEnd 11, DeltaBegin 12,
DeltaEnd 13, MeshDefine 20, MeshRelease 21, InstanceUpsert 22,
InstanceRemove 23, MaterialUpsert 24, LayerUpsert 25, Camera 26,
Environment 27, MaterialRemove 28, LayerRemove 29, RequestSnapshot 40,
Applied 41, MeshesReceived 42, MaterialAssign 60, MaterialAssignResult 61,
SelectionCount 62, NamedViewList 70, ViewSettingsSave 71, ViewSettingsRequest 72,
ViewSettingsApply 73, ViewSettingsResult 74.

## Handshake

| # | Direction | Message | Fields |
|---|-----------|---------|--------|
| 1 | app → plugin | `Hello` | `ProtocolVersion` (u32, =2), `AppVersion` |
| 2 | plugin → app | `Welcome` | `ProtocolVersion`, `SessionId`, `DocumentId` (GUID from a legacy tag, the saved path or an unsaved session), `DocumentName`, `RhinoVersion`, `UnitScaleToMetres` |
| 2' | plugin → app | `Error` + close | if versions differ: `Code=VersionMismatch` |

Then the plugin immediately sends a snapshot.

## Revisions, snapshots and deltas

- `Revision` is a u64 that increases by exactly 1 per plugin batch within a
  session. The snapshot has some revision `R`; the next delta is `R+1`.
- **Snapshot**: `SnapshotBegin{Revision}` · any number of definition/upsert
  messages · `SnapshotEnd{Revision, counts}`. The app builds the scene in a
  staging store and swaps it in only on `SnapshotEnd` whose counts match. A
  snapshot replaces the whole scene (maps to `rs_scene_clear` … one
  `rs_scene_commit`).
- **Snapshots are self-contained**: a snapshot contains a `MeshDefine` for
  every mesh its instances reference, even if the app received that mesh
  earlier in the session, and contains no removes (`MeshRelease`,
  `InstanceRemove`, `MaterialRemove`, `LayerRemove`). An instance referencing a
  mesh not defined in the same snapshot is a missing mesh. This makes a
  recovery snapshot a true fresh load.
- **`SnapshotEnd` counts** are exact message counts between `SnapshotBegin`
  and `SnapshotEnd`: `MeshCount` (MeshDefine), `InstanceCount`
  (InstanceUpsert), `MaterialCount` (MaterialUpsert), `LayerCount`
  (LayerUpsert), `CameraCount` (Camera, 0 or 1), `EnvironmentCount`
  (Environment, 0 or 1). Any difference, or a revision differing from
  `SnapshotBegin`, discards the snapshot and triggers `RequestSnapshot`.
- **Delta**: `DeltaBegin{Revision}` · upserts/removes · `DeltaEnd{Revision}`.
  Applied atomically on `DeltaEnd` (maps to one `rs_scene_commit`).
- **Gap rule**: if a `DeltaBegin.Revision != lastApplied + 1`, or a frame fails
  to decode, or a referenced mesh is missing, or any other ordering violation
  occurs (content outside a batch, a `DeltaBegin` or `SnapshotBegin` inside an
  open batch, a snapshot whose revision is not greater than the last applied
  one, `MeshRelease` of a mesh still referenced), the app discards staged state and sends
  `RequestSnapshot{Reason}`. It then ignores everything until the next
  `SnapshotBegin` (sending no further requests meanwhile). The plugin replies
  with a new snapshot. A revision skipped by the plugin is, by design,
  indistinguishable from a lost batch.
- The app acks applied revisions with `Applied{Revision}` (used for flow
  control: the plugin coalesces changes while more than 2 revisions are
  unacknowledged). Coalescing is last-write-wins per id; an upsert followed
  by a remove of the same id becomes the remove. A snapshot supersedes all
  earlier unacknowledged revisions.
- **Capture fence (plugin)**: while a snapshot is being captured, the plugin
  sends no deltas. When the snapshot is queued, coalesced edits committed
  before the capture began are dropped (the capture contains them) and edits
  committed during the capture are sent as the next delta. The plugin must
  update the scene it captures from before committing the delta that
  describes the update.
- **Batches are all-or-nothing on the wire**: the plugin encodes a whole
  batch before queuing any of it. If a batch cannot be built or sent (frame
  over 16 MiB, map allocation failure, snapshot capture throwing), the plugin
  drops the connection; the app reconnects into a new session and snapshot.
  Likewise the app never commits a batch from which a message was lost
  locally: it discards it and requests a snapshot.

## Scene messages

Ids: `InstanceId` = u64 derived from (Rhino object GUID, block instance path,
sub-mesh index), stable across edits of the same object. `MeshId` = u64
content hash: XxHash64 (seed 0) over a 10-byte header — u32 `VertexCount`,
u32 `TriangleCount`, u8 `HasNormals`, u8 `HasUvs` — followed by the
little-endian bytes of positions, normals (if any), uvs (if any) and indices.
The header keeps meshes whose concatenated buffers happen to coincide apart.
`MaterialId` and `LayerId` = u32 assigned by the plugin per session.

| Message | Fields | Notes |
|---|---|---|
| `MeshDefine` | `MeshId`, `VertexCount`, `TriangleCount`, `HasNormals`, `HasUvs`, `MapName`, `Offset`, `Length` | Buffer layout in the map: positions f32×3, normals f32×3, uvs f32×2, indices u32×3. In deltas, only sent if the app does not hold `MeshId`; snapshots always define what they reference. |
| `MeshRelease` | `MeshId` | No instance references it any more. |
| `InstanceUpsert` | `InstanceId`, `MeshId`, `Transform` (16 doubles, row-major, includes unit scale), `MaterialId`, `LayerId`, `ObjectIndex`, `Visible`, `CastShadows` | Nested blocks are flattened by the plugin; the mesh is shared. `Visible` is effectively always true (see below). |
| `InstanceRemove` | `InstanceId` | |
| `MaterialUpsert` | `MaterialId`, `Name`, PBR fields matching `rs_material_desc`, optional extension block (see below) | Legacy Rhino materials are converted by the plugin. See [materials.md](materials.md). |
| `MaterialRemove` | `MaterialId` | Deltas only. Removes of unknown ids are ignored. |
| `LayerUpsert` | `LayerId`, `FullPath`, `Color` (linear), `Visible` | Visible is the effective (parent-inherited) visibility; informational only (see below). |
| `LayerRemove` | `LayerId` | Deltas only. Removes of unknown ids are ignored. |
| `Camera` | fields of `rs_camera_desc` + `ViewportName`, `NamedView`, `FrustumAspect` | Projection values are 0 for perspective, 1 for parallel and 2 for two-point. Two-point uses the perspective frustum and lens shift in the core. The distinct value keeps the vertical constraint when navigating locally. `FrustumAspect` (f64) = width / height of the Rhino viewport, so the app can match framing; 0 = unknown. |
| `Environment` | Kind, sky colour and strength, direction towards the sun, solar strength and angle, optional HDRI path, rotation, ground shadow catcher flag, ground mode, ground elevation, lights | The app follows document sun or uniform light only when **Rhino sun** is selected. It never opens the remote HDRI path. Document lamps are independent of the sky choice. |

Version 2 appends a u32 ground mode (off, fixed or automatic), an f64 elevation
in metres and a u32 count followed by at most 4,096 lamps. Each 125-byte lamp
has a u32 kind (point, spot, rectangular, linear or directional, numbered from zero),
linear RGB (3 f32), centre, direction and two full edge vectors (each 3 f64),
power, full cone angle in radians and softness (3 f32), then a shadow bool.
The renderer receives world coordinates and lengths in metres.

`MaterialUpsert` may end with an optional extension block (F6). The block is
written only when an extension field differs from its default, so a plain
material keeps the original layout byte for byte. Layout: u32 block length,
then f32 `SpecularTint`, `Anisotropic`, `AnisotropicRotation`, `Sheen`,
`SheenTint`, `Clearcoat`, `ClearcoatRoughness`, `Subsurface`, colour
`SubsurfaceColor` (3 f32), f32 `SubsurfaceRadius`, `DisplacementScale`,
`DisplacementMidlevel`, u32 `DisplacementMethod`, u32 texture count (at most
64) and the texture records. Each record is a u32 record length, then u32
`Slot`, string `Path`, f32 `Amount`, u32 `Flags`, u32 `Projection`, 12 f32
`Transform` (row-major 3×4) and f32 `BoxBlend`. Readers skip bytes left at
the end of the block or of a record, so later fields can be appended. A
reader without the extension treats the block as trailing bytes and fails, so
the sender should emit it only to a peer that negotiated version 2 or later.

**Visibility.** The plugin sends `InstanceRemove` for hidden objects and
`InstanceUpsert` when they return. Rhino 8 sometimes reports a parent layer
change without removing the affected instances from the ChangeQueue. The
plugin also checks effective layer visibility, retaining those sources for
show and undo. The app treats `LayerUpsert.Visible` as informational.

**Sections.** The plugin handles one infinite clipping plane for the active
viewport. It removes excluded instances and defines new meshes for cuts.
Clearing the plane restores the source meshes through ordinary deltas.
The receiver needs no special clipping message.

Within a batch the plugin orders messages: mesh defines, material and layer
upserts, instance upserts/removes, mesh releases, material and layer removes,
camera, environment.

## Memory-mapped mesh buffers

- The plugin writes meshes into named maps `Local\rhinoscape-<sessionId>-<n>`
  (Windows; `sessionId` as 32 hex digits). A map holds one or more meshes back
  to back, each 16-byte aligned; `Offset`/`Length` in `MeshDefine` locate each.
- **A map belongs to exactly one batch** (snapshot or delta). The app copies
  each mesh out when its `MeshDefine` arrives, and sends
  `MeshesReceived{MapName}` for every map named in a batch when that batch
  ends — whether it was applied, discarded (gap, bad counts, decode failure)
  or ignored while waiting for a recovery snapshot. The plugin then disposes
  the map; all of a session's maps are disposed when the session ends.

## Liveness and errors

- Either side sends `Ping{Nonce}` every 2 s when idle; the other replies
  `Pong{Nonce}`. 3 missed pongs = disconnected.
- **Any received frame counts as proof of life**, not only `Pong`: "idle"
  means nothing received for 2 s, and the missed-pong counter resets on every
  frame. This keeps a large snapshot (which can delay the peer's pong in its
  send queue) from causing a false disconnect.
- `Error{Code, Message}` codes: `VersionMismatch`, `DecodeFailure`,
  `MissingMesh`, `Internal`.
- `Goodbye{Reason}` before a clean close (document closed, Rhino exiting).

## Material library messages (60–64)

Control messages outside the scene batches, bound to the session that sent
them (details and status codes in [library.md](library.md#protocol-messages-6064)).

| Id | Direction | Message | Fields |
| --- | --- | --- | --- |
| 60 | app → plugin | `MaterialAssign` | `RequestId` u32, `SessionId` GUID, `CatalogDigest` str, `MaterialKey` str, `Target` u8 (0 Selection, 1 Layer, 2 Ray), `LayerId` u32, `LayerPath` str, `RayOrigin` vector, `RayDirection` vector |
| 61 | plugin → app | `MaterialAssignResult` | `RequestId` u32, `Status` u8 (0–11), `MaterialName` str, `ObjectCount` u32, `Message` str |
| 62 | plugin → app | `SelectionCount` | `Count` u32 |
| 63–64 | | reserved | decode failure |

The request names a library key, never a path. A request whose `SessionId` is
not the connection's session is answered `StaleSession` by `SceneServer`
without reaching the plugin.

## App → plugin messages, summary

`Hello`, `RequestSnapshot`, `Applied`, `MeshesReceived`, `Ping`/`Pong`,
`Goodbye`, `MaterialAssign`, `ViewSettingsSave` and `ViewSettingsRequest`.
Library assignment and [named-view settings](named-views.md) run outside the
scene batches. Upgrade the plugin and the app together. A v1 peer fails the
handshake before it can decode the expanded material or environment payload.

## Tests the protocol library must pass

- Round-trip encode/decode of every message type.
- A delta with a skipped revision triggers `RequestSnapshot`.
- A snapshot whose counts do not match is discarded.
- Incremental result equals a fresh snapshot after a scripted sequence of
  upserts/removes (the "incremental vs fresh load" test from the reviews).
