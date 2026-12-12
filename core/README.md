# rhinoscape core

Native render core behind the plain-C API in `include/rhinoscape/core.h`.
Produces `rhinoscape_core.dll`.

| Path | What |
|---|---|
| `include/rhinoscape/core.h` | Public C API (fixed contract) |
| `src/backend.h` | Internal backend interface (fixed contract) |
| `src/api.cpp`, `src/session.*` | C API, validation, staged scene store, commit, readback |
| `src/look/` | Look pipeline: exposure, white balance, AgX, contrast/saturation, grain, vignette |
| `src/backends/reference/` | Built-in CPU path tracer (tests, CI, fallback) |
| `src/backends/cycles/` | Cycles backend (`RS_WITH_CYCLES=ON`, owned separately) |
| `tests/` | doctest unit tests + a DLL smoke test |
| `tools/rscore-cli` | Renders a synthetic 2000-instance scene to PNG with timings |

## Build

MSVC (VS 2022) + Ninja:

```bat
core\build.cmd                    :: vcvars64 + configure + build + ctest (falls back to Zig if MSVC is unusable)
:: or by hand, from a VS x64 developer prompt:
cmake --preset windows-release && cmake --build --preset windows-release && ctest --preset windows-release
```

No MSVC or Windows SDK? The `windows-zig-release` preset builds the same code with
Zig's clang (`zig` on PATH) for `x86_64-windows-gnu`. The DLL exports the same C
ABI. Cycles cannot be built this way.

```bat
cmake --preset windows-zig-release && cmake --build --preset windows-zig-release && ctest --preset windows-zig-release
```

Options: `RS_WITH_CYCLES` (OFF; the `windows-release-cycles` preset turns it on.
It needs the Cycles build from `tools/cycles/build.ps1`, see
`docs/cycles-build.md`), `RS_BUILD_TESTS`, `RS_BUILD_TOOLS`.

```bat
build\release-cycles\bin\rscore-cli.exe --backend cycles --device hip --out out
```
Output lands in `core/build/<preset>/bin`. doctest 2.4.11 is fetched by
FetchContent (pinned tag and SHA-256).

```bat
build\zig\bin\rscore-cli.exe --backend reference --samples 64 --out out
```

## API behaviour not spelled out in core.h

- Errors: every function validates `struct_size` (must be at least the size this
  library was built with) and pointers, catches all exceptions, and sets a
  thread-local `rs_last_error()` message on failure.
- Commit: `rs_scene_commit` snapshots the staged scene into an immutable
  `rs::SceneSnapshot`. Unchanged meshes are shared by `shared_ptr` between
  revisions. Setting a value equal to the current one is not a change. Change
  flags: meshes/instances/layer visibility -> `geometry_changed`;
  materials/layer colour -> `materials_changed`; first commit or after
  `rs_scene_clear` -> everything plus `full_reset`.
- A commit fails with `RS_ERR_NOT_FOUND` if an instance references an unknown
  mesh id; the previous snapshot and the staged edits stay as they were.
  Unknown material/layer ids use defaults.
- A commit that changes something restarts a running render. A commit that
  changes nothing keeps accumulating, and later frames carry the new revision.
  Commits while no render runs only store the snapshot.
- `rs_render_start` before any commit renders an empty scene (revision 0).
- `elapsed_ms` is measured from the commit or `rs_render_start` that (re)started
  the render.
- Readback: pass a null pixel pointer to `rs_frame_read_display`/`_linear` to
  only get `rs_frame_info` (the frame size; it differs from the settings when
  `preview_scale < 1`). `rs_frame_read_pass` with null `dst` only returns the
  channel count. Pass backgrounds: depth `+inf`, object id `-1`, normal `0`.
- The look runs at `rs_frame_read_display` (lazily) or `rs_look_set` (eagerly)
  and is cached until the next frame. `rs_look_set` never touches the renderer;
  it fires the frame callback again with the same frame info.
- API 0.2 adds `rs_frame_read_display_into` / `_linear_into` / `_pass_into`, which
  take the destination capacity and return `RS_ERR_FRAME_SIZE` (with the new
  size in `out_info`) instead of overflowing when the frame size changed.
- API 0.3 adds `rs_render_get_status`: a render that stops on its own (GPU
  out of memory, device or driver error, readback allocation failure) reports
  `failed` and a message there; no frames arrive after that. The next
  `rs_render_start` (or a restarting commit) rebuilds the device, falling back
  to the CPU if the GPU stays unusable, or returns `RS_ERR_DEVICE`.
- `rs_session_destroy` must not race with `rs_frame_read_*`: stop your readers
  first (the app's `CoreSession.Dispose` does this with a reader lock).
- The frame callback runs on the render thread and blocks it while it runs.
  `rs_set_frame_callback` waits for an in-flight callback, so `user` may be
  freed once it returns.
- `preview_scale` 0 and `ao_distance` 0 mean "default" (1.0).
- Camera: `lens_shift` is in frame heights; +y moves the frame up (objects move
  down in the image). Depth is distance along the ray.
- White balance follows the camera convention: the setting names the light the
  scene was lit by, so 3200 K cools the image and 10000 K warms it. 6500 K is
  exactly the identity.

## Look pipeline

Order: exposure (log-average luminance metered to 0.18, clamped to +-16 EV, plus
the EV offset) -> white balance -> vignette -> view transform (AgX or plain
sRGB) -> saturation -> sRGB encode -> contrast (S-curve fixing 0, 0.5, 1) ->
deterministic film grain -> premultiplied RGBA8.

**AgX** is implemented for this project from published math, MIT licensed like
the rest of the repo:

- Structure (inset matrix -> log2 encoding over [-12.47393, +4.026069] EV ->
  per-channel sigmoid -> outset -> 2.2 power) follows Troy Sobotka's AgX as
  described publicly and in Benjamin Wrensch, "Minimal AgX Implementation"
  (iolite-engine.com, 2023). The inset matrix coefficients are the published
  values quoted there; the outset is the inverse of the inset.
- The sigmoid is our own closed form: two power-hyperbolic halves
  `t / (1 + t^1.5)^(1/1.5)` meeting at middle grey with slope 2.4, scaled
  analytically to pass through (0,0) and (1,1).
- No code from Blender (GPL) or its OCIO config was used. The result is close
  to, but not identical to, Blender's AgX.

White balance: CCT -> xy via the Planckian-locus approximation of Kang et al.
(2002), then a Bradford adaptation from that white to the 6500 K white of the
same locus.

## Reference backend

A compact progressive path tracer, not the product renderer.

- Binned-SAH BVH (16 bins) per mesh plus a top-level BVH over instances. Mesh
  BVHs are cached by mesh object, so all instances of one mesh share one BVH
  and BVHs survive commits that do not replace the mesh (requirement N5).
- Tiled (32x32) and multithreaded with a `std::barrier` per sample pass. Each
  pass is one sample per pixel. Frames are published for the first 4 samples,
  then about every 100 ms, and on the final sample. Cancellation is checked per
  tile, and `cancel()` joins the threads (about 2 ms in tests).
- Cameras: perspective, parallel, lens shift, near/far clip.
- Modes: CLAY (matte 0.8 white, 3-bounce diffuse, sun NEE + sky), LINE (layer
  colour x 1-ray AO, white background), PHOTO (base-colour diffuse, Schlick
  specular/metal lobe with roughness jitter, thin straight-through
  transmission, alpha cut-out, emission). PAPER renders as CLAY and MUTED as
  PHOTO for now.
- Environments: uniform, and sun + sky (an analytic gradient sky plus a sun
  disc with NEE; sun strength is irradiance). HDRI returns `RS_ERR_UNSUPPORTED`.
- Passes: depth, normal, albedo, AO (all averaged), object id (pixel centre).
- No denoiser, no textures, no lights other than the sun.
