"""In-Blender half of the real-Rhino-model benchmark (one process = one device config).

    blender -b --factory-startup --debug-cycles --python bench_rhino_render.py -- \
        --scene scene.npz --device HIP --out <tempdir> [--spp 1,4] [--latency-repeats 3]

Loads the .npz written by rhino_export.py, adds a sun + physical sky and a fitted 3/4
perspective camera (Rhino's named views are not read), then renders with GPU OIDN.
Speaks the same BENCH_INFO / BENCH_BEGIN / BENCH_END / BENCH_DONE protocol as bench_render.py,
so run_bench.parse_segment can read the Cycles report.
"""
import argparse
import math
import os
import sys
import time

import bpy
import numpy as np
from mathutils import Vector

T_SCRIPT = time.time()
HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
import fixtures  # noqa: E402

# bench_render.py runs main() on import, so its helpers are duplicated here.


def emit(kind, obj):
    import json
    sys.stdout.write(f"{kind} {json.dumps(obj)}\n")
    sys.stdout.flush()
    sys.stderr.flush()


def proc_mem():
    import ctypes
    import ctypes.wintypes as wt

    class PMC(ctypes.Structure):
        _fields_ = [("cb", wt.DWORD), ("PageFaultCount", wt.DWORD),
                    ("PeakWorkingSetSize", ctypes.c_size_t), ("WorkingSetSize", ctypes.c_size_t),
                    ("a", ctypes.c_size_t), ("b", ctypes.c_size_t), ("c", ctypes.c_size_t),
                    ("d", ctypes.c_size_t), ("PagefileUsage", ctypes.c_size_t),
                    ("PeakPagefileUsage", ctypes.c_size_t), ("PrivateUsage", ctypes.c_size_t)]
    try:
        c = PMC()
        c.cb = ctypes.sizeof(PMC)
        k32 = ctypes.windll.kernel32
        k32.GetCurrentProcess.restype = wt.HANDLE
        gpmi = ctypes.windll.psapi.GetProcessMemoryInfo
        gpmi.argtypes = [wt.HANDLE, ctypes.POINTER(PMC), wt.DWORD]
        gpmi(k32.GetCurrentProcess(), ctypes.byref(c), c.cb)
        return {"peak_working_set_mb": c.PeakWorkingSetSize / 2**20}
    except Exception as e:  # pragma: no cover
        return {"error": str(e)}


def merge_by_material(P, T, v_off, t_off, o_mat):
    """One object per material (tests per-object BVH cost; Rhino objects -> fewer, bigger meshes)."""
    Ps, Ts, nv, nt, mats = [], [], [0], [0], []
    for m in np.unique(o_mat):
        vs, ts, n = [], [], 0
        for i in np.nonzero(o_mat == m)[0]:
            vs.append(P[v_off[i]:v_off[i + 1]])
            ts.append(T[t_off[i]:t_off[i + 1]] + n)
            n += v_off[i + 1] - v_off[i]
        Ps.append(np.concatenate(vs))
        Ts.append(np.concatenate(ts))
        nv.append(nv[-1] + n)
        nt.append(nt[-1] + len(Ts[-1]))
        mats.append(m)
    return np.concatenate(Ps), np.concatenate(Ts), np.array(nv), np.array(nt), np.array(mats)


def build_scene(path, merge=False):
    scene = fixtures.reset_scene()
    d = np.load(path)
    P, T, v_off, t_off, o_mat = d["P"], d["T"], d["v_off"], d["t_off"], d["o_mat"]
    if merge:
        P, T, v_off, t_off, o_mat = merge_by_material(P, T, v_off, t_off, o_mat)
    mats = []
    for i, (rgb, a, rough) in enumerate(zip(d["mat_rgb"], d["mat_alpha"], d["mat_rough"])):
        lin = [c ** 2.2 for c in rgb]  # Rhino colours are sRGB
        m = fixtures.mat_principled(f"M{i}", lin, roughness=float(rough),
                                    transmission=float(a), ior=1.5)
        mats.append(m)
    col = scene.collection
    for i in range(len(o_mat)):
        v = P[v_off[i]:v_off[i + 1]]
        t = T[t_off[i]:t_off[i + 1]]
        me = bpy.data.meshes.new(f"O{i}")
        me.vertices.add(len(v))
        me.vertices.foreach_set("co", v.ravel())
        me.loops.add(t.size)
        me.loops.foreach_set("vertex_index", t.ravel())
        me.polygons.add(len(t))
        me.polygons.foreach_set("loop_start", np.arange(0, t.size, 3, dtype=np.int32))
        me.update(calc_edges=True)
        me.validate(verbose=False)
        me.materials.append(mats[o_mat[i]])
        ob = bpy.data.objects.new(f"O{i}", me)
        col.objects.link(ob)
    lo, hi = Vector(d["bbox"][0].tolist()), Vector(d["bbox"][1].tolist())
    centre, radius = (lo + hi) / 2, (hi - lo).length / 2
    # 3/4 view from the south-east, 20 deg above the horizon, 35 mm lens, fitted to the bbox sphere.
    lens, sensor = 35.0, 36.0
    half_fov = math.atan(sensor / 2 / lens) * (720 / 1280)  # vertical half-angle at 16:9
    dist = radius / math.sin(half_fov) * 0.85
    az, el = math.radians(-45), math.radians(20)
    loc = centre + Vector((math.cos(el) * math.cos(az), math.cos(el) * math.sin(az), math.sin(el))) * dist
    fixtures.camera(scene, tuple(loc), tuple(centre), lens=lens)
    fixtures.sky_world(scene, 35, 200, 1.0)
    fixtures.sun_lamp(scene, 35, 200, 4.0)
    fixtures.view_settings(scene)
    return scene, {"objects": len(o_mat), "triangles": int(len(T))}


def setup_device(scene, device):
    """HIP / HIP RT path tracing with OIDN on the GPU (same as bench_render.setup_device)."""
    prefs = bpy.context.preferences.addons["cycles"].preferences  # factory-startup: not saved
    prefs.compute_device_type = "HIP"
    prefs.get_devices()
    for dv in prefs.devices:
        dv.use = dv.type == "HIP"
    prefs.use_hiprt = device == "HIPRT"
    info = {"requested_device": device, "requested_denoise": "gpu",
            "prefs_devices": [{"name": dv.name, "type": dv.type, "use": dv.use} for dv in prefs.devices],
            "prefs_use_hiprt": prefs.use_hiprt, "has_oidn_gpu_devices": bool(prefs.has_oidn_gpu_devices())}
    c = scene.cycles
    c.device = "GPU"
    c.use_adaptive_sampling = False
    c.use_denoising = True
    c.denoiser = "OPENIMAGEDENOISE"
    c.denoising_use_gpu = True
    c.denoising_input_passes = "RGB_ALBEDO_NORMAL"
    c.denoising_prefilter = "ACCURATE"
    c.denoising_quality = "HIGH"
    scene.render.use_persistent_data = False  # every render re-syncs, as in bench_render.py
    return info


def render_once(scene, tag, res, spp, out_dir, save):
    scene.render.resolution_x, scene.render.resolution_y = res
    scene.render.resolution_percentage = 100
    scene.cycles.samples = spp
    emit("BENCH_BEGIN", {"tag": tag, "t": time.time()})
    t0 = time.perf_counter()
    bpy.ops.render.render()
    wall = time.perf_counter() - t0
    t_end = time.time()
    path = None
    if save:  # only into the caller's temp dir, never the repo
        path = os.path.join(out_dir, f"{tag}.jpg")
        scene.render.image_settings.file_format = "JPEG"
        bpy.data.images["Render Result"].save_render(filepath=path, scene=scene)
    emit("BENCH_END", {"tag": tag, "res": list(res), "spp": spp, "wall_s": wall, "t_end": t_end,
                       "image": bool(path), **proc_mem()})


def main():
    argv = sys.argv[sys.argv.index("--") + 1:]
    ap = argparse.ArgumentParser()
    ap.add_argument("--scene", required=True)
    ap.add_argument("--device", required=True, choices=("HIP", "HIPRT"))
    ap.add_argument("--out", required=True)
    ap.add_argument("--spp", default="1,4")
    ap.add_argument("--latency-repeats", type=int, default=3)
    ap.add_argument("--save-images", action="store_true")
    ap.add_argument("--merge-by-material", action="store_true")
    a = ap.parse_args(argv)
    t_b = time.time()
    scene, sinfo = build_scene(a.scene, a.merge_by_material)
    sinfo["merged_by_material"] = a.merge_by_material
    info = setup_device(scene, a.device)
    info.update(sinfo)
    info.update({"scene_build_s": time.time() - t_b, "t_script_start": T_SCRIPT,
                 "blender": bpy.app.version_string, "build_hash": bpy.app.build_hash.decode()})
    emit("BENCH_INFO", info)
    for spp in [int(s) for s in a.spp.split(",") if s]:
        render_once(scene, f"rhino_{a.device}_gpu_720p_{spp}spp", (1280, 720), spp, a.out, a.save_images)
    for i in range(a.latency_repeats):
        render_once(scene, f"rhino_{a.device}_gpu_1080p_1spp_r{i}", (1920, 1080), 1, a.out,
                    a.save_images and i == 0)
    emit("BENCH_DONE", {"t": time.time(), **proc_mem()})


main()
