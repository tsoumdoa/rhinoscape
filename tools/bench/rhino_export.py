"""Export the cached render meshes of a Rhino .3dm into a compact .npz for bench_rhino_render.py.

Host side, needs `rhino3dm` and `numpy` (pip). Does not start Rhino and never writes the .3dm.
Run it on a COPY of the model (run_rhino_bench.py makes one in a temp directory):

    python rhino_export.py copy.3dm scene.npz

What is exported
  - every visible object (object and layer visible) whose geometry is a Mesh, or a Brep /
    Extrusion with a cached render mesh (Rhino saves these unless "save small" was used).
    Objects without a cached mesh are skipped and counted; nothing is re-meshed.
  - one Blender object per Rhino object, triangulated, in metres (model units scaled).
  - per-object material from the layer or object (diffuse colour, transparency, shine).
    Textures, render-content materials, lights and Rhino's sun are not exported.
  - no names, layer names, paths or user text: the .npz only holds numbers.

Prints one `EXPORT_STATS {json}` line with anonymous counts (used for the results file).
"""
import argparse
import json
import sys
import time

import numpy as np
import rhino3dm as r

UNIT_TO_M = {"Millimeters": 1e-3, "Centimeters": 1e-2, "Meters": 1.0, "Inches": 0.0254,
             "Feet": 0.3048, "Kilometers": 1e3, "Micrometers": 1e-6, "Yards": 0.9144}


def mesh_arrays(m):
    """Vertices (n,3) and triangles (t,3) of a rhino3dm Mesh, quads split."""
    v = np.array([(p.X, p.Y, p.Z) for p in m.Vertices], dtype=np.float64)
    tris = []
    for i in range(m.Faces.Count):
        a, b, c, d = m.Faces[i]
        tris.append((a, b, c))
        if c != d:
            tris.append((a, c, d))
    return v, np.array(tris, dtype=np.int64).reshape(-1, 3)


def object_meshes(g):
    if isinstance(g, r.Mesh):
        return [g]
    if isinstance(g, r.Brep):
        ms = [f.GetMesh(r.MeshType.Render) or f.GetMesh(r.MeshType.Any) for f in g.Faces]
        return None if any(x is None for x in ms) else ms
    if isinstance(g, r.Extrusion):
        m = g.GetMesh(r.MeshType.Render) or g.GetMesh(r.MeshType.Any)
        return None if m is None else [m]
    return []  # curves, points, annotations, ... : not renderable


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("src")
    ap.add_argument("out")
    a = ap.parse_args()
    t0 = time.perf_counter()
    model = r.File3dm.Read(a.src)
    if model is None:
        sys.exit("could not read the .3dm")
    t_read = time.perf_counter() - t0
    unit = str(model.Settings.ModelUnitSystem).split(".")[-1]
    scale = UNIT_TO_M.get(unit)
    if scale is None:
        sys.exit(f"unsupported model unit {unit}")

    layers = model.Layers
    mats = model.Materials
    # material table: index -1 (Rhino default) -> slot 0, Rhino material i -> slot i + 1
    rgb = [(0.8, 0.8, 0.8)]
    alpha = [0.0]
    rough = [0.5]
    for m in mats:
        c = m.DiffuseColor
        rgb.append((c[0] / 255.0, c[1] / 255.0, c[2] / 255.0))
        alpha.append(float(m.Transparency))
        rough.append(float(max(0.05, 1.0 - (m.Shine / 255.0) ** 0.5)))  # Shine 0..255 -> roughness

    P, T, v_off, t_off, o_mat = [], [], [0], [0], []
    stats = {"objects_total": len(model.Objects), "geometry_types": {}, "skipped_hidden": 0,
             "skipped_no_render_mesh": 0, "skipped_not_renderable": 0, "unit": unit,
             "materials": len(mats), "layers": len(layers), "instance_definitions": len(model.InstanceDefinitions)}
    for o in model.Objects:
        g, at = o.Geometry, o.Attributes
        t = type(g).__name__
        stats["geometry_types"][t] = stats["geometry_types"].get(t, 0) + 1
        lay = layers[at.LayerIndex] if 0 <= at.LayerIndex < len(layers) else None
        if not at.Visible or (lay is not None and not lay.Visible):
            stats["skipped_hidden"] += 1
            continue
        ms = object_meshes(g)
        if ms is None:
            stats["skipped_no_render_mesh"] += 1
            continue
        if not ms:
            stats["skipped_not_renderable"] += 1
            continue
        vs, ts, n = [], [], 0
        for m in ms:
            v, tr = mesh_arrays(m)
            vs.append(v)
            ts.append(tr + n)
            n += len(v)
        v = np.concatenate(vs) * scale
        tr = np.concatenate(ts)
        if not len(tr):
            continue
        P.append(v)
        T.append(tr)
        v_off.append(v_off[-1] + len(v))
        t_off.append(t_off[-1] + len(tr))
        if "MaterialFromObject" in str(at.MaterialSource):
            mi = at.MaterialIndex
        else:
            mi = lay.RenderMaterialIndex if lay is not None else -1
        o_mat.append(mi + 1 if 0 <= mi < len(mats) else 0)

    P = np.concatenate(P).astype(np.float32)
    T = np.concatenate(T).astype(np.int32)
    lo, hi = P.min(0), P.max(0)
    np.savez(a.out, P=P, T=T, v_off=np.array(v_off, np.int64), t_off=np.array(t_off, np.int64),
             o_mat=np.array(o_mat, np.int32), mat_rgb=np.array(rgb, np.float32),
             mat_alpha=np.array(alpha, np.float32), mat_rough=np.array(rough, np.float32),
             bbox=np.array([lo, hi], np.float32))
    stats.update({"objects_exported": len(o_mat), "vertices": int(len(P)), "triangles": int(len(T)),
                  "bbox_size_m": [round(float(x), 1) for x in (hi - lo)],
                  "read_s": round(t_read, 2), "export_s": round(time.perf_counter() - t0, 2),
                  "rhino3dm": r.__version__, "archive_version": model.ArchiveVersion})
    print("EXPORT_STATS " + json.dumps(stats), flush=True)


if __name__ == "__main__":
    main()
