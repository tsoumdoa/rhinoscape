"""In-Blender half of the benchmark: one process = one (fixture, device, denoiser) config.

    blender -b --factory-startup --debug-cycles --python bench_render.py -- \
        --fixture interior --device HIP --denoise gpu --out out/run1 [--hiprt]

Prints one machine-readable line per render to stdout:
    BENCH_BEGIN {"tag": ...}
    BENCH_END {"tag": ..., "wall_s": ..., ...}
Everything Cycles logs between BEGIN and END (with --debug-cycles) belongs to that
render; run_bench.py parses the "Full path tracing report" from it.
"""
import argparse
import ctypes
import ctypes.wintypes as wt
import json
import os
import sys
import time

import bpy

T_SCRIPT = time.time()
HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
import fixtures  # noqa: E402


class PMC(ctypes.Structure):
    _fields_ = [("cb", wt.DWORD), ("PageFaultCount", wt.DWORD),
                ("PeakWorkingSetSize", ctypes.c_size_t), ("WorkingSetSize", ctypes.c_size_t),
                ("QuotaPeakPagedPoolUsage", ctypes.c_size_t), ("QuotaPagedPoolUsage", ctypes.c_size_t),
                ("QuotaPeakNonPagedPoolUsage", ctypes.c_size_t), ("QuotaNonPagedPoolUsage", ctypes.c_size_t),
                ("PagefileUsage", ctypes.c_size_t), ("PeakPagefileUsage", ctypes.c_size_t),
                ("PrivateUsage", ctypes.c_size_t)]


def proc_mem():
    try:
        c = PMC()
        c.cb = ctypes.sizeof(PMC)
        k32 = ctypes.windll.kernel32
        k32.GetCurrentProcess.restype = wt.HANDLE
        gpmi = ctypes.windll.psapi.GetProcessMemoryInfo
        gpmi.argtypes = [wt.HANDLE, ctypes.POINTER(PMC), wt.DWORD]
        gpmi(k32.GetCurrentProcess(), ctypes.byref(c), c.cb)
        return {"peak_working_set_mb": c.PeakWorkingSetSize / 2**20,
                "working_set_mb": c.WorkingSetSize / 2**20,
                "peak_commit_mb": c.PeakPagefileUsage / 2**20}
    except Exception as e:  # pragma: no cover
        return {"error": str(e)}


def emit(kind, obj):
    sys.stdout.write(f"{kind} {json.dumps(obj)}\n")
    sys.stdout.flush()
    sys.stderr.flush()


def setup_device(scene, device, denoise, preview_quality=False):
    prefs = bpy.context.preferences.addons["cycles"].preferences
    info = {"requested_device": device, "requested_denoise": denoise}
    # Enable the HIP GPU in preferences whenever HIP is involved, including CPU path
    # tracing + GPU denoise (Cycles picks the denoise device from enabled GPUs).
    want_gpu = device in ("HIP", "HIPRT") or denoise == "gpu"
    try:
        prefs.compute_device_type = "HIP" if want_gpu else "NONE"
    except Exception as e:
        info["compute_device_type_error"] = str(e)
    prefs.get_devices()
    for d in prefs.devices:
        d.use = (d.type == "HIP") if want_gpu else False
    prefs.use_hiprt = device == "HIPRT"
    info["prefs_devices"] = [{"name": d.name, "type": d.type, "id": d.id, "use": d.use} for d in prefs.devices]
    info["prefs_compute_device_type"] = prefs.compute_device_type
    info["prefs_use_hiprt"] = prefs.use_hiprt
    try:
        info["has_oidn_gpu_devices"] = bool(prefs.has_oidn_gpu_devices())
    except Exception as e:
        info["has_oidn_gpu_devices"] = f"error: {e}"
    scene.cycles.device = "GPU" if device in ("HIP", "HIPRT") else "CPU"
    scene.cycles.use_adaptive_sampling = False
    scene.cycles.use_denoising = denoise != "none"
    if denoise != "none":
        scene.cycles.denoiser = "OPENIMAGEDENOISE"
        scene.cycles.denoising_use_gpu = denoise == "gpu"
        scene.cycles.denoising_input_passes = "RGB_ALBEDO_NORMAL"
        scene.cycles.denoising_prefilter = "ACCURATE"
        scene.cycles.denoising_quality = "HIGH"
        if preview_quality:  # what an interactive preview would use (viewport defaults)
            scene.cycles.denoising_prefilter = "FAST"
            scene.cycles.denoising_quality = "BALANCED"
    scene.render.use_persistent_data = False  # every render re-syncs: measures sync each time
    return info


def render_once(scene, tag, res, spp, out_dir, save):
    scene.render.resolution_x, scene.render.resolution_y = res
    scene.render.resolution_percentage = 100
    scene.cycles.samples = spp
    stats = []
    h = lambda s: stats.append(s)  # noqa: E731
    bpy.app.handlers.render_stats.append(h)
    emit("BENCH_BEGIN", {"tag": tag, "t": time.time()})
    t0 = time.perf_counter()
    bpy.ops.render.render()
    wall = time.perf_counter() - t0
    t_end = time.time()
    bpy.app.handlers.render_stats.remove(h)
    path = None
    if save:
        path = os.path.join(out_dir, f"{tag}.jpg")
        img = bpy.data.images["Render Result"]
        scene.render.image_settings.file_format = "JPEG"
        scene.render.image_settings.quality = 90
        img.save_render(filepath=path, scene=scene)
    emit("BENCH_END", {"tag": tag, "res": list(res), "spp": spp, "wall_s": wall, "t_end": t_end,
                       "last_stats": stats[-1] if stats else None, "image": path, **proc_mem()})


def main():
    argv = sys.argv[sys.argv.index("--") + 1:]
    ap = argparse.ArgumentParser()
    ap.add_argument("--fixture", required=True, choices=fixtures.FIXTURES)
    ap.add_argument("--device", required=True, choices=("CPU", "HIP", "HIPRT"))
    ap.add_argument("--denoise", required=True, choices=("cpu", "gpu", "none"))
    ap.add_argument("--out", required=True)
    ap.add_argument("--spp", default="1,16,128")
    ap.add_argument("--latency-repeats", type=int, default=3)
    ap.add_argument("--preview-quality", action="store_true",
                    help="OIDN prefilter FAST + quality BALANCED (Cycles viewport defaults) instead of ACCURATE/HIGH")
    a = ap.parse_args(argv)
    os.makedirs(a.out, exist_ok=True)

    t_b = time.time()
    scene = fixtures.build(a.fixture)
    info = setup_device(scene, a.device, a.denoise, a.preview_quality)
    info.update({"fixture": a.fixture, "t_script_start": T_SCRIPT, "fixture_build_s": time.time() - t_b,
                 "blender": bpy.app.version_string, "build_hash": bpy.app.build_hash.decode(),
                 "objects": len(scene.objects), "preview_quality": a.preview_quality,
                 "denoising_prefilter": scene.cycles.denoising_prefilter,
                 "denoising_quality": scene.cycles.denoising_quality})
    emit("BENCH_INFO", info)

    stem = f"{a.fixture}_{a.device}_{a.denoise}" + ("_pq" if a.preview_quality else "")
    for spp in [int(s) for s in a.spp.split(",") if s]:
        render_once(scene, f"{stem}_720p_{spp}spp", (1280, 720), spp, a.out, save=True)
    for i in range(a.latency_repeats):
        render_once(scene, f"{stem}_1080p_1spp_r{i}", (1920, 1080), 1, a.out, save=(i == 0))
    emit("BENCH_DONE", {"t": time.time(), **proc_mem()})


main()
