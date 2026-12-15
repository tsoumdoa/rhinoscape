# Settings per named view (F10)

Save a set of render settings for a Rhino named view. The settings live in
the .3dm. Recall updates the look while Rhino controls the camera.

## What is stored

| Setting | Stored as |
| --- | --- |
| Mode | `Photo`, `Muted`, `Ao`, `Toon`, `Line`, `Sketch`, `Blueprint`, `XRay` or `Resin`. A legacy `Clay` loads as Photo with a clay surface. |
| Mode style | the mode's own settings, only those that differ from the defaults (see below) |
| Lighting | `preset` (preset lighting), `rhino` (Rhino sun) or a bundled panorama id (`cloudy`, `midday`, `sunset`, `dusk`, `studio`, `warehouse`) |
| Preset | preset id, e.g. `golden-hour` |
| Rotation | panorama rotation, degrees |
| Time of day | hours |
| Exposure | EV |
| Shadows, Transparent background | flags |
| Max samples, Resolution scale | Advanced values |

The preset, time of day and rotation are stored for every lighting source, so
switching lighting after a recall restores them as well. Camera lock, export
options and the Rhino-lights checkboxes are not stored.

## Using it

Open **Advanced → Named view settings** during a live session.

- The picker lists the model's named views. **•** marks a view with saved
  settings, and *(current)* marks the view the active Rhino viewport shows now.
  When Rhino moves onto another named view, the picker selects it.
- **Save** stores the current settings with the selected view. This only changes
  the model in Rhino's memory, so Rhino shows it as modified. Nothing is
  written to disk until you save the .3dm in Rhino.
- **Recall** applies the selected view's saved settings. It does not move the
  Rhino camera.
- **Forget** removes the selected view's settings from the model.
- **Auto-recall settings** (on by default): restoring a named view
  with saved settings in Rhino applies those settings in the app. When the app
  first connects and the active viewport already shows such a view, the app
  starts with its settings. After a reconnect in the same app process, the app
  keeps its current settings instead.

If a saved id is not available (for example, a panorama that is not installed,
or Rhino sun when the app is not connected), that setting stays as it is and
the status line names it. Out-of-range values are clamped to the slider ranges.

## How it works

### Storage in the .3dm

Each view's settings are one document data string: `RhinoDoc.Strings`, section
`rhinoscape.views`. They are separate from Document User Text, so the
Attribute User Text panel does not show them.

- The entry is `id:<NamedViewId>` when the view has an id that no other named
  view shares, so the settings survive renaming the view. Otherwise it is
  `name:<percent-escaped name>`. A later save of a view that has gained a unique
  id moves its name entry to the id key.
- The value is a percent-escaped `key=value` list with a version:
  `v=1;view=Entrance;mode=Clay;preset=golden-hour;lighting=sunset;rotation=135;hour=17.5;ev=-0.7;shadows=0;transparent=1;samples=1024;scale=0.75`.
  The mode style follows as further keys, e.g. `;sf=clay;tb=4;bg=ffffff%2Cd5dade`.
  Version 1 ignores unknown keys, so an older plugin still reads the rest of the
  record. Save and Forget refuse unreadable or
  unsupported versions, including legacy entries during migration.
- The plugin writes only when the app sends **Save** or **Forget**, and skips
  the write when the stored value is already identical. Listing, matching,
  recall and polling only read. The plugin never saves the file.

### Which named view Rhino is showing

RhinoCommon has no "named view restored" event, so the plugin compares the
active viewport's camera with every named view every 250 ms while an app is
connected. A view matches when camera location, direction, up vector and
projection are equal within a small tolerance. The location tolerance is
relative to the distance from the origin, bounded between 1e-6 and 0.01 model units. Lens and
frustum are not compared, because Rhino refits them to the target viewport on
restore. Returning from an unnamed view to the last matched view preserves
unsaved adjustments. Use **Recall** to reapply that view’s saved settings.

### Protocol: messages 70–74

These are control messages outside the snapshot and delta batches. They carry
no revision and can arrive between any two frames, including inside a batch.
Both sides route them before the scene sync code. `SceneServer` and
`SceneClient` raise `ViewSettingsReceived(sessionId, message)` and send with
`SendViewSettings(sessionId, message)`. A send returns false if that session is
no longer live. Each message belongs to the session that sent it. The plugin
answers only the session that asked. The app drops pending requests on a new
session and ignores replies to requests it did not make in that session.

`ViewSettings` is encoded as: `Mode` str, `PresetId` str, `Lighting` str,
`RotationDeg` f64, `TimeOfDay` f64, `ExposureEv` f64, `Shadows` bool,
`TransparentBackground` bool, `MaxSamples` u32 (0 = no limit),
`ResolutionScale` f64. Non-finite numbers are decode failures.

The mode style rides in the `Mode` string as `Mode?key=value&key=value`, so the
payload layout and protocol version did not change. A plugin that predates it
stores and returns the combined string unchanged (a 128-character cap applies;
the keys are short so that the longest style fits, which a test checks). An app
that does not know a style key or value skips it and names it on the status line.

| Style key | Values | Default | Modes |
| --- | --- | --- | --- |
| `sf` | surface: `material`, `clay`, `layer` | `material` | Photo, AO, Toon, X-ray, Resin |
| `clay` | sRGB hex `rrggbb`. Not stored in views saved in Resin, which does not use it; a Resin view leaves the current clay colour alone | `efebe4` | with a clay surface, and as the base under a faded colour (not Resin) |
| `ca` | colour amount (0.1–1): how strongly the material or layer colour shows over the clay colour | `0.5` | AO, Toon with a material or layer surface |
| `ao` | AO distance, metres (0.05–20), or `auto` | `auto` (from the model's size) | AO, and the overlay |
| `aos` | AO strength (0.25–4) | `1.2` | AO, and the overlay |
| `aoo` | `1` = ambient occlusion overlay on | off | Photo, Muted, Toon |
| `tb` | tone steps (2–5) | `3` | Toon |
| `key` | key light: `sun`, `camera` | `camera` | Toon, Sketch |
| `ink` | `1` = ink outlines on | off | Photo, Muted, AO, Resin |
| `lw` | line weight (0.25–4) | `1` | modes that draw outlines |
| `gr` | `0` = no generated ground | on | AO, Toon |
| `soft` | `1` = soft edges on | off | Photo, Resin |
| `op` | resin opacity (0.05–1). Stored only in views saved in Resin; a view from another mode leaves the current opacity alone | `0.5` | Resin |
| `rc` | resin colour, sRGB hex `rrggbb`, its own setting apart from `clay`. Stored only in views saved in Resin; a view from another mode leaves the current resin colour alone | `35b8b0` (aqua) | Resin with a clay surface |
| `bg` | `rrggbb` (solid) or `rrggbb,rrggbb` (gradient, top then bottom) | scene | all; transparent uses the `transparent` flag. A named preset is stored as its colours and is recognised again on load. In Sketch and Blueprint the colour is the sheet |

| Id | Direction | Message | Fields |
| --- | --- | --- | --- |
| 70 | plugin → app | `NamedViewList` | u32 count (≤ 4096) × (`Name` str, `HasSettings` bool), `ActiveView` nullable str. Sent at session start and whenever the list, a saved flag or the matched view changes. |
| 71 | app → plugin | `ViewSettingsSave` | `RequestId` u32 (non-zero), `ViewName` str, `Remove` bool, `ViewSettings`. Answered by `ViewSettingsResult`. |
| 72 | app → plugin | `ViewSettingsRequest` | `RequestId` u32, `ViewName` str. Answered by `ViewSettingsApply` (Requested), or by `ViewSettingsResult` (NotFound). |
| 73 | plugin → app | `ViewSettingsApply` | `RequestId` u32 (0 = unsolicited), `Reason` u8 (0 Requested, 1 ViewRestored, 2 SessionStart), `ViewName` str, `ViewSettings` |
| 74 | plugin → app | `ViewSettingsResult` | `RequestId` u32, `Status` u8 (0 Saved, 1 Removed, 2 Unchanged, 3 NotFound, 4 Failed), `ViewName` str, `Message` str |

Unknown `Reason` or `Status` bytes are decode failures. Sending a message in
the wrong direction throws `ArgumentException`. A message received in the wrong
direction is logged and dropped.

### Why it cannot loop

- The app never answers `ViewSettingsApply`, and applying settings only sets the
  view model's properties, so the only result is renderer pushes. The app saves
  only when you click **Save** or **Forget**.
- The plugin sends an unsolicited `ViewSettingsApply` only when the matched
  named view changes, plus once for a fresh session. A save never causes an
  apply, even for the view Rhino is showing.
- An unchanged list is not sent again, and a save with identical settings
  leaves the model unmodified (`Unchanged`).

### Code

| Where | What |
| --- | --- |
| `protocol/src/Rhinoscape.Protocol/ViewSettingsMessages.cs` | Messages 70–74, `ViewSettings` |
| `protocol/src/Rhinoscape.Protocol/SceneServer.ViewSettings.cs`, `SceneClient.ViewSettings.cs` | Session-bound send and receive |
| `plugin/src/Rhinoscape.Plugin.Core/NamedViews/` | Storage format, camera matching, the session-bound service (no RhinoCommon) |
| `plugin/src/Rhinoscape.Plugin/NamedViewSync.cs` | RhinoDoc adapter; hooked into `Session.cs` (attach in `Build`, poll in `Tick`, dispose in `Close`) |
| `app/src/Rhinoscape.App/ViewModels/MainViewModel.NamedViews.cs` | Capture and apply, picker state, commands |
| `app/src/Rhinoscape.App/Sync/NamedViewLink.cs` | App-side session binding; attached in `App.StartClient` |

Tests: `ViewSettingsTests.cs` (protocol: codec, malformed payloads, a real pipe
with session binding and reconnect), `NamedViewSettingsTests.cs` (plugin core:
format, matching, writes, echo, stale sessions, rename and duplicate ids) and
`NamedViewTests.cs` (app: capture/apply, clamping, request binding, toggle,
reconnect).

## Checking it live

Work on **copies** of the staged models, for example the
[M0 models](bench/2026-12-12-m0.md#how-the-check-works) you use with
`tools/m0/run.ps1`. Saving the .3dm is the only step that changes a file on
disk, and only you do it. Build the plugin and app from the same working tree,
or a package, because the protocol version must match on both sides.

Watch the plugin log during the checks:

```powershell
Get-Content "$env:LOCALAPPDATA\rhinoscape\logs\plugin.log" -Wait -Tail 20
```

Lines starting `named views:` show each save and each unsolicited apply. Each
should appear once per action.

1. **Prepare views.** In a copy of the house model, run `-_NamedView _Save`
   three times, from different cameras: `Street`, `Garden` and `Plan`. Make
   `Plan` a Top parallel view. Run `RhinoscapeOpen` and open **Advanced** in
   the app. Expected: the picker lists the three views without **•**. If the
   active viewport still shows the last saved view, that view is marked
   *(current)*.
2. **Save.** Restore `Street` (`-_NamedView _Restore Street _Enter`), and in the
   app pick Clay, Golden hour, 18:00, −0.5 EV and Shadows off. Click **Save**.
   Expected: the status reads "Saved settings to 'Street'…", the picker shows
   `Street •`, and Rhino's title bar shows the model as modified. Check that the
   file's timestamp on disk has not changed. Click **Save** again. Expected:
   "already has these settings", with no new save line in the log.
3. **Restore applies.** Change the app to Photo, Overcast soft, +1 EV. In Rhino,
   restore `Garden`. Expected: the app settings do not change, and the picker
   selects `Garden`. Restore `Street`. Expected: Clay, Golden hour, 18:00,
   −0.5 EV and Shadows off come back, and the status reads "Applied the settings
   of 'Street'." Restore `Street` once more without moving the camera. Expected:
   nothing happens, because the matched view has not changed. Orbit slightly and
   restore it again. Your adjustments should remain. Switch to another named
   view and back to trigger auto-recall. Try the Named Views
   panel (double-click) and an animated restore as well. Both should match once
   the animation ends.
4. **No echo.** While Rhino shows `Street`, change the exposure in the app and
   click **Save**. Expected: one save line in the log and no apply line, and the
   sliders do not jump back.
5. **Recall and Forget.** Select `Street` in the picker with Rhino elsewhere, and
   click **Recall**. Expected: the settings apply and the Rhino camera stays
   where it is. **Forget**. Expected: the **•** goes away, and restoring
   `Street` no longer changes the app.
6. **Lighting variants.** Save `Garden` with a panorama such as Venice sunset
   rotated to 90°, and `Plan` with Rhino sun and Line mode. Switch between the
   views in Rhino. Expected: lighting, rotation and mode follow. Start the app
   with the reference backend, where panoramas are unavailable, and restore
   `Garden`. Expected: the status names the lighting that was skipped, and the
   other settings still apply.
7. **Rename.** `-_NamedView _Rename Garden Back`. Expected: within about a
   quarter of a second the picker shows `Back •`, and its settings still apply.
8. **Persistence.** Save the copy in Rhino, close it, reopen it, restore
   `Street` and run `RhinoscapeOpen`. Expected: the app starts with Street's
   settings (SessionStart). Close only the app and run `RhinoscapeOpen` again.
   Expected: it starts with Street's settings again, because this is a new app
   process.
9. **Reconnect keeps edits.** With the app connected, change the settings
   without saving, then change the model units, which rebuilds the scene and
   reconnects. Expected: the app keeps your unsaved settings.
10. **Untouched without saving.** Open a model that has named views, connect,
    browse the views and recall some settings, then close the model. Expected:
    if you made no save or forget, Rhino does not ask to save changes because of
    Rhinoscape. Opening a session reads any existing document ID without writing a tag.
11. **Undo** (informational). Run Undo after a **Save** and record whether Rhino
    reverts the document string and whether the **•** disappears. The poll
    reflects the result either way.

To inspect what is stored, run this in Rhino's ScriptEditor (Python 3). It only
reads:

```python
import scriptcontext as sc
sec = "rhinoscape.views"
for e in sc.doc.Strings.GetEntryNames(sec) or []:
    print(e, "=", sc.doc.Strings.GetValue(sec, e))
for i in range(sc.doc.NamedViews.Count):
    v = sc.doc.NamedViews[i]
    print(i, v.Name, v.NamedViewId)
```

## Limits

- A named view counts as restored only while the camera is unchanged. To return
  to saved settings after tweaking them on the same view, click **Recall**.
- If several named views match the same pose, choose a view manually and
  use **Recall**. Automatic recall skips ambiguous poses.
- Views without a unique id (very old files, copied views) are keyed by name. If
  you rename such a view, it loses its settings until you save them again.
- Layout detail viewports are not matched. Only the active model viewport is
  compared.
