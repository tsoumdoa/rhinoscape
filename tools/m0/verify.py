"""Check M0 evidence from run.ps1. Keep model paths, images and GUIDs local."""
import argparse
import hashlib
import json
import math
from pathlib import Path

CAMERAS = {"interior": (-2.55, .026), "exterior": (43.7, .62), "section": (16.5, .35)}
SYNC = ("baseline", "move", "undo", "hide", "block", "reconnect", "switched",
        "restored", "fresh-move", "fresh-hide", "fresh-block")


def require(condition, message):
    if not condition:
        raise ValueError(message)


def close(a, b):
    if isinstance(a, dict):
        return a.keys() == b.keys() and all(close(a[k], b[k]) for k in a)
    return math.isclose(a, b, abs_tol=1e-7)


def verify(root, case, device="hip"):
    host = json.loads((root / "host.json").read_text())
    require(host["driver"] and host["rhino"].startswith("8."), "Missing driver or wrong Rhino version")
    fixtures = list(CAMERAS) if case == "all" else [case] if case in CAMERAS else []
    if case == "stress":
        fixtures = ["exterior"]
    labels = []
    for name in fixtures:
        labels.extend([name] + [f"{name}-{n}" for n in range(1, 21)])
        if name == "section":
            labels.append("unclipped")
    if case in ("all", "sync", "stress"):
        labels.extend(SYNC)
    if case == "motion":
        labels.append("flight")
    if case == "locked":
        labels.extend(["locked", "moved"])
    if case == "diagrams":
        labels.extend(["Clay", "Line", "Paper", "Muted"])
    if case == "sun":
        labels.extend(["morning", "evening", "dim", "disabled", "restored"])
    if case == "lamps":
        labels.extend(["unlit", "warm", "blue", "off"])
    if case == "photos":
        labels.extend(["morning-sun", "golden-hour", "overcast-soft", "gallery-white", "dusk-interior"])
    data = [json.loads(line) for line in (root / "results.jsonl").read_text().splitlines()]
    require([r["label"] for r in data] == labels, "Missing, duplicate or out-of-order captures")
    rows = {r["label"]: r for r in data}
    images = {}
    for label, r in rows.items():
        expected = ("Cycles", "Cpu", "Cpu") if device == "cpu" else ("Cycles", "Hip", "Gpu")
        require((r["backend"], r["device"], r["denoise"]) == expected
                and (device == "cpu" or "8060S" in r["gpu"]), f"{label}: unexpected device or fallback")
        require(r["size"] == "1280x720" and r["samples"] >= 1 and 0 < r["hits"] <= 1280 * 720
                and r["Scene"]["Instances"] > 0, f"{label}: empty or wrong size")
        require(r["ms"] > 0 and r["PeakWorkingSet64"] > 0 and r["FailedCommits"] == 0
                and r["CamerasApplied"] > 0 and close(r["FrustumAspect"], 16 / 9),
                f"{label}: bad commit, camera or timing")
        png = (root / (r["frame"] + ".png")).read_bytes()
        require(png.startswith(b"\x89PNG\r\n\x1a\n") and png[16:24] == b"\x00\x00\x05\x00\x00\x00\x02\xd0",
                f"{label}: missing or wrong bitmap")
        images[label] = hashlib.sha256(png).digest()

    if case == "photos":
        from PIL import Image
        exports = set()
        for label, row in rows.items():
            path = root / (row["frame"] + "-large.png")
            with Image.open(path) as photo:
                lo, hi = photo.convert("L").getextrema()
                require(photo.size == (1920, 1080) and hi - lo > 50, label + ": empty or wrong size")
            exports.add(hashlib.sha256(path.read_bytes()).digest())
        require(len(exports) == len(rows), "Photo presets rendered identically")
    if case == "diagrams":
        # Pillow is only needed for comparing decoded export pixels.
        from PIL import Image, ImageChops
        for label, row in rows.items():
            name = row["frame"]
            require(row["AppliedCamera"]["Projection"] == 1, f"{label}: wrong projection")
            with Image.open(root / (name + ".png")) as actual, Image.open(root / (name + "-shown.png")) as saved:
                require(all(channel.getbbox() is None for channel in
                            ImageChops.difference(actual.convert("RGBA"), saved.convert("RGBA")).split()),
                        f"{label}: As shown differs from preview")
            with Image.open(root / (name + "-large.png")) as large:
                require(large.size == (1920, 1080) and large.convert("L").getextrema()[0] < 200,
                        f"{label}: wrong or empty high resolution image")
            if host.get("printChecks"):
                with Image.open(root / (name + "-print.png")) as sheet:
                    require(sheet.size == (3840, 2160) and sheet.convert("L").getextrema()[0] < 200,
                            f"{label}: wrong or empty print image")
                if label == "Line":
                    from PIL import ImageStat
                    def mean(suffix):
                        with Image.open(root / (name + "-" + suffix + ".png")) as img:
                            return ImageStat.Stat(img.convert("L")).mean[0]
                    require(mean("thin") > mean("large") > mean("bold"), "Line weight did not increase ink coverage")
            require(rows["Clay"]["Scene"] == row["Scene"] and
                    close(rows["Clay"]["AppliedCamera"], row["AppliedCamera"]),
                    f"{label}: diagram comparison changed the scene or camera")
        require(len(set(images.values())) == len(labels), "Diagram modes rendered identically")
        passes = root / (rows["Line"]["frame"] + "-passes.exr")
        with passes.open("rb") as f:
            require(f.read(4) == b"\x76\x2f\x31\x01" and passes.stat().st_size > 1920*1080*17*4,
                    "Missing or truncated Line EXR")
    summary = dict(host, case=case, device=data[0]["gpu"], denoiser=data[0]["denoise"].upper() + " OIDN",
                   captures=len(data), samples=sorted(set(r["samples"] for r in data)),
                   peak_app_working_set_bytes=max(r["PeakWorkingSet64"] for r in data), fixtures={})
    if case == "motion":
        stats = json.loads((root / "motion.json").read_text())
        row = rows["flight"]
        require(stats["frames"] > 0 and stats["settleMs"] > 0 and stats["inputs"] > 1,
                "Missing motion or settled frame")
        summary["motion"] = dict(stats, open_ms=row["ms"],
                                 scene={k: v for k, v in row["Scene"].items() if k != "Hash"})
    if case in ("locked", "stress"):
        from PIL import Image
        with Image.open(root / (data[0]["frame"] + "-large.png")) as large:
            require(large.size == (1920, 1080) and large.convert("L").getextrema()[0] < 200,
                    "Wrong or empty export")
        summary["export_ms"] = int((root / "export-ms").read_text())
        if case == "locked":
            require((root / "cancellation.ok").exists() and (root / "navigation.ok").exists()
                    and rows["moved"]["Scene"] != rows["locked"]["Scene"]
                    and close(rows["locked"]["AppliedCamera"], rows["moved"]["AppliedCamera"]),
                    "Locked camera, geometry change or cancellation check failed")
            prefix = data[0]["frame"]
            with Image.open(root / (prefix + "-free.png")) as free, Image.open(root / (prefix + "-sync.png")) as synced:
                require((root / "resync.ok").exists() and free.size == synced.size == (640, 360)
                        and free.tobytes() != synced.tobytes(), "Free and synced exports did not differ")
        else:
            require(rows["exterior"]["Scene"]["Instances"] >= 5000, "Missing tower copies")
    if case == "diagrams":
        summary["line_exr_bytes"] = passes.stat().st_size
        summary["diagrams"] = {
            label: dict(open_ms=row["ms"], preview_hits=row["hits"], preview_size=row["size"],
                        shown_pixels_match=True, export_size="1920x1080",
                        export_bytes=(root / (row["frame"] + "-large.png")).stat().st_size)
            for label, row in rows.items()
        }
    if case == "sun":
        summary["sun"] = {}
        for label, expected in zip(labels, [3, 3, .75, 0, 3]):
            row = rows[label]
            light = row["Light"]
            require(row["Id"] == rows["morning"]["Id"] and row["Scene"] == rows["morning"]["Scene"]
                    and close(row["AppliedCamera"], rows["morning"]["AppliedCamera"]), f"{label}: scene changed")
            require(light["Kind"] == int(expected > 0) and close(light["SunStrength"], expected),
                    f"{label}: incorrect light {light}")
            direction = json.loads((root / f"sun-{label}.json").read_text())
            if expected:
                require(all(close(light["SunDirection"][k], direction[k]) for k in "XYZ"),
                        f"{label}: incorrect direction {light}")
            summary["sun"][label] = dict(strength=light["SunStrength"], ms=row["ms"],
                                        direction=direction if expected else None)
        require(summary["sun"]["morning"]["direction"]["X"] > .8 and
                summary["sun"]["evening"]["direction"]["X"] < -.8, "Sun did not reverse direction")
        require(len({images[k] for k in labels[:4]}) == 4,
                "Lighting changes did not affect the render")
        require(close(summary["sun"]["morning"]["direction"], summary["sun"]["restored"]["direction"]),
                "Sun did not return to its original direction")
    if case == "lamps":
        require(not rows["unlit"]["Lamps"] and not rows["off"]["Lamps"], "Lamp was not switched off")
        for name in labels:
            row = rows[name]
            require(row["Id"] == rows["unlit"]["Id"] and row["Scene"] == rows["unlit"]["Scene"]
                    and close(row["AppliedCamera"], rows["unlit"]["AppliedCamera"]), name + ": scene changed")
        for name, channel in [("warm", "R"), ("blue", "B")]:
            lamp, = rows[name]["Lamps"]
            require(lamp["Kind"] == 0 and close(lamp["Z"], 1.7) and lamp["Power"] > 0 and
                    close(lamp[channel], 1), name + ": wrong lamp " + str(lamp))
        require(len({images[k] for k in labels[:3]}) == 3, "Lamp did not change the image")
        summary["lamps"] = {k: rows[k]["Lamps"] for k in labels}
    # Check every scene and recovery pair even if a launch was slow.
    timing_errors = []
    for name in fixtures:
        group = [rows[name]] + [rows[f"{name}-{n}"] for n in range(1, 21)]
        first = group[0]
        scene = first["Scene"]
        if first["ms"] > 10000:
            timing_errors.append(f"{name}: file open {first['ms']} ms exceeded 10 s")
        require(len({images[r["label"]] for r in group}) == 21, f"{name}: repeated frame")
        x0, dx = CAMERAS[name]
        for n, r in enumerate(group):
            cam = r["AppliedCamera"]
            require(r["Id"] == first["Id"] and r["Scene"] == scene and
                    cam["Projection"] == int(name == "section") and close(cam["Eye"]["X"], x0 + n * dx),
                    f"{r['label']}: stale camera, restart or unexpected scene change")
        edits = [r["ms"] for r in group[1:]]
        p95 = sorted(edits)[18]  # nearest rank ceil(0.95 * 20)
        if p95 > 1000:
            timing_errors.append(f"{name}: p95 {p95} ms exceeds 1 s")
        summary["fixtures"][name] = dict(open_ms=first["ms"], edits_ms=edits, p95_ms=p95,
                                         first_frame_hits=first["hits"],
                                         peak_app_working_set_bytes=max(r["PeakWorkingSet64"] for r in group),
                                         scene={k: v for k, v in scene.items() if k != "Hash"})

    if "interior" in fixtures:
        interior = rows["interior"]["Scene"]
        require(interior["Mapped"] and interior["Transmissive"], "Missing UV-mapped finish or glazing")
    if "exterior" in fixtures:
        exterior = rows["exterior"]["Scene"]
        require(exterior["Instances"] > exterior["Meshes"] and exterior["Transmissive"],
                "Missing exterior instancing or glass facade")
    if "section" in fixtures:
        cut, full = rows["section-20"], rows["unclipped"]
        require(close(cut["AppliedCamera"], full["AppliedCamera"]) and
                cut["Scene"]["Instances"] < full["Scene"]["Instances"] and
                cut["hits"] != full["hits"], "Section removal had no effect at the same camera")
        summary["section_instances_after_removing_plane"] = full["Scene"]["Instances"]

    if case in ("all", "sync", "stress"):
        pairs = [("baseline", "undo"), ("baseline", "restored"), ("move", "fresh-move"),
                 ("hide", "fresh-hide"), ("block", "reconnect"), ("block", "fresh-block")]
        if case == "all":
            pairs.extend([("interior", "switched"), ("exterior", "baseline")])
        if case == "stress":
            pairs.append(("exterior", "baseline"))
        for a, b in pairs:
            require(rows[a]["Scene"] == rows[b]["Scene"] and
                    close(rows[a]["AppliedCamera"], rows[b]["AppliedCamera"]) and
                    rows[a]["hits"] == rows[b]["hits"], f"{a} differs from {b}")
        require(len({rows[k]["Scene"]["Hash"] for k in ("baseline", "move", "hide", "block", "switched")}) == 5,
                "Edit or switch had no effect")
        require(rows["hide"]["Scene"]["Instances"] < rows["undo"]["Scene"]["Instances"],
                "Hiding layer removed no geometry")
        require(len({rows[k]["Id"] for k in SYNC[:5]}) == 1 and
                rows["block"]["Id"] != rows["reconnect"]["Id"], "Unexpected session lifetime")
        summary["matches"] = pairs
        summary["sync"] = {k: dict(ms=rows[k]["ms"], instances=rows[k]["Scene"]["Instances"],
                                   hits=rows[k]["hits"], hash=rows[k]["Scene"]["Hash"]) for k in SYNC}
    if timing_errors:
        summary["timing_errors"] = timing_errors
        (root / "failed-timing.json").write_text(json.dumps(summary, indent=2) + "\n", encoding="utf-8")
        raise ValueError("Scene checks passed. Timing failed. " + ", ".join(timing_errors))
    return summary


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("root", type=Path)
    parser.add_argument("--case", default="all", choices=[*CAMERAS, "all", "sync", "diagrams", "sun", "lamps", "photos", "locked", "stress", "motion"])
    parser.add_argument("--device", default="hip", choices=["hip", "cpu"])
    args = parser.parse_args()
    result = verify(args.root, args.case, args.device)
    (args.root / "summary.json").write_text(json.dumps(result, indent=2) + "\n", encoding="utf-8")
    print(f"PASS ({args.case}), {result['captures']} denoised frames")
    for fixture, stats in result["fixtures"].items():
        print(f"{fixture}: open {stats['open_ms']} ms, edit p95 {stats['p95_ms']} ms")
