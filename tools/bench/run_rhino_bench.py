"""Opt-in benchmark on a real Rhino model: export -> Blender Cycles HIP / HIP RT + GPU OIDN.

    python run_rhino_bench.py --source C:\\path\\model.3dm --results results\\<date>-rhino-model.json
        [--devices HIP,HIPRT] [--spp 1,4] [--latency-repeats 3] [--keep]

Nothing runs unless --source is given. The source file is copied into a fresh temp directory
and only the copy is read; the export (.npz), Blender logs and optional renders stay in that
temp directory, which is deleted at the end unless --keep. Rhino is not started.
The results JSON is anonymised: no file names, paths, layer/material/view names; only counts,
timings and Cycles device lines.
Needs rhino3dm, numpy and psutil in this Python; Blender 5.2 for rendering.
"""
import argparse
import datetime as dt
import json
import os
import re
import shutil
import subprocess
import sys
import tempfile
import time

import psutil

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
from run_bench import (DEFAULT_BLENDER, DEVICE_LINE_RE, Sampler, machine_info,  # noqa: E402
                       parse_segment, top_other_processes, window_load)


def scrub(s, tmp):
    return s.replace(tmp, "<tmp>").replace(tmp.replace("\\", "/"), "<tmp>")


def run_device(blender, scene, device, tmp, spp, repeats, save, merge=False):
    cmd = [blender, "-b", "--factory-startup", "--debug-cycles", "--python",
           os.path.join(HERE, "bench_rhino_render.py"), "--", "--scene", scene, "--device", device,
           "--out", tmp, "--spp", spp, "--latency-repeats", str(repeats)] + (["--save-images"] if save else []) \
        + (["--merge-by-material"] if merge else [])
    pre = top_other_processes()
    t_launch = time.time()
    p = subprocess.Popen(cmd, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True,
                         encoding="utf-8", errors="replace", bufsize=1)
    sampler = Sampler(psutil.Process(p.pid))
    sampler.start()
    lines, info, renders, seg, cur = [], None, [], [], None
    for line in p.stdout:
        line = line.rstrip("\n")
        lines.append(line)
        if line.startswith("BENCH_INFO "):
            info = json.loads(line[11:])
        elif line.startswith("BENCH_BEGIN "):
            cur, seg = json.loads(line[12:]), []
        elif line.startswith("BENCH_END "):
            end = json.loads(line[10:])
            rec = {**end, **parse_segment(seg)}
            rec["load"] = window_load(sampler.samples, cur["t"], end["t_end"])
            renders.append(rec)
            cur = None
        elif cur is not None:
            seg.append(line)
    rc = p.wait()
    sampler.stop.set()
    sampler.join(2)
    with open(os.path.join(tmp, f"{device}{'_merged' if merge else ''}.log"), "w", encoding="utf-8") as f:
        f.write("\n".join(lines))
    first = next((i for i, l in enumerate(lines) if l.startswith("BENCH_BEGIN")), len(lines))
    errors = [l for l in lines if re.search(r"(?i)\b(error|failed|exception|traceback)\b", l)
              and "CUEW" not in l and not l.startswith("BENCH_")]
    res = {"device": device, "denoise": "gpu", "merged_by_material": merge, "returncode": rc,
           "info": info, "renders": renders,
           "preamble_device_lines": [l for l in lines[:first] if DEVICE_LINE_RE.search(l)],
           "error_lines": errors[:40], "process_wall_s": time.time() - t_launch,
           "process_peak_working_set_mb_psutil": round(sampler.peak_wset / 2**20, 1),
           "load_before_top_other_processes": pre,
           "load_whole_run": window_load(sampler.samples, t_launch, time.time())}
    if renders:
        res["time_to_first_image_s"] = renders[0]["t_end"] - t_launch
    return json.loads(scrub(json.dumps(res), tmp))


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--source", required=True, help="the .3dm to benchmark (only a temp copy is read)")
    ap.add_argument("--results", required=True)
    ap.add_argument("--blender", default=DEFAULT_BLENDER)
    ap.add_argument("--devices", default="HIP,HIPRT")
    ap.add_argument("--spp", default="1,4")
    ap.add_argument("--latency-repeats", type=int, default=3)
    ap.add_argument("--save-images", action="store_true", help="write JPEGs into the temp dir")
    ap.add_argument("--merge-by-material", action="store_true",
                    help="also run each device with all objects joined per material (BVH cost test)")
    ap.add_argument("--keep", action="store_true", help="keep the temp dir (prints its path)")
    a = ap.parse_args()

    tmp = tempfile.mkdtemp(prefix="rhinoscape-bench-")
    try:
        copy = os.path.join(tmp, "model.3dm")
        shutil.copyfile(a.source, copy)
        scene = os.path.join(tmp, "scene.npz")
        ex = subprocess.run([sys.executable, os.path.join(HERE, "rhino_export.py"), copy, scene],
                            capture_output=True, text=True)
        if ex.returncode:
            sys.exit("export failed:\n" + scrub(ex.stderr, tmp))
        stats = json.loads(next(l for l in ex.stdout.splitlines() if l.startswith("EXPORT_STATS "))[13:])
        stats["source_mb"] = round(os.path.getsize(copy) / 2**20, 1)
        print("export:", stats, flush=True)
        results = {"started": dt.datetime.now().isoformat(timespec="seconds"),
                   "machine": machine_info(a.blender), "source": "local Rhino 8 project (anonymised)",
                   "export": stats, "configs": []}
        runs = [(d, False) for d in a.devices.split(",")]
        if a.merge_by_material:
            runs += [(d, True) for d in a.devices.split(",")]
        for dev, merge in runs:
            print(f"== {dev} + GPU OIDN{' (merged by material)' if merge else ''}", flush=True)
            r = run_device(a.blender, scene, dev, tmp, a.spp, a.latency_repeats, a.save_images, merge)
            results["configs"].append(r)
            print(f"   rc={r['returncode']} first={r.get('time_to_first_image_s', 0):.2f}s "
                  f"load={r['load_whole_run']}", flush=True)
            for x in r["renders"]:
                print("   ", x["tag"], round(x["wall_s"], 2), x.get("path_tracing_on"),
                      x.get("path_tracing_hwrt"), x.get("denoising_on"), x.get("path_tracing_s"),
                      x.get("denoise_s"), x.get("sync_incl_bvh_s"), flush=True)
            for e in r["error_lines"][:5]:
                print("   ERR", e, flush=True)
        results["finished"] = dt.datetime.now().isoformat(timespec="seconds")
        os.makedirs(os.path.dirname(os.path.abspath(a.results)), exist_ok=True)
        with open(a.results, "w", encoding="utf-8") as f:
            json.dump(results, f, indent=1)
        print("results:", a.results)
    finally:
        if a.keep:
            print("temp dir kept:", tmp)
        else:
            shutil.rmtree(tmp, ignore_errors=True)
    return 0


if __name__ == "__main__":
    sys.exit(main())
