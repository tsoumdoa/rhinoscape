"""Synthetic benchmark fixtures for the rhinoscape M0 hardware test.

Runs inside Blender (5.2). Everything is procedural; nothing is downloaded.

    blender -b --factory-startup --python fixtures.py -- --fixture interior --save out/interior.blend

Fixtures
  interior  ~8 x 6 x 3 m room, one fully glazed wall, furniture boxes,
            sun + physical sky (Sky Texture, multiple-scattering model).
  exterior  massing blocks plus ~2000 collection instances of a small
            chair-ish mesh and a small tree mesh (mesh data shared).
  axon      orthographic axonometric of a small building, clay override
            (matte white material on every object), sky light.
"""
import math
import sys

import bpy
from mathutils import Vector

FIXTURES = ("interior", "exterior", "axon")


# ---------------------------------------------------------------- helpers
def reset_scene():
    bpy.ops.wm.read_factory_settings(use_empty=True)
    scene = bpy.context.scene
    scene.render.engine = "CYCLES"
    return scene


def mat_principled(name, color, roughness=0.5, transmission=0.0, ior=1.45, alpha=1.0):
    m = bpy.data.materials.new(name)
    m.use_nodes = True
    bsdf = m.node_tree.nodes.get("Principled BSDF")
    bsdf.inputs["Base Color"].default_value = (*color, 1.0)
    bsdf.inputs["Roughness"].default_value = roughness
    if transmission:
        bsdf.inputs["Transmission Weight"].default_value = transmission
        bsdf.inputs["IOR"].default_value = ior
    return m


def box(name, loc, size, mat=None, collection=None):
    """Axis-aligned box: loc = min corner, size = (dx, dy, dz)."""
    import bmesh

    me = bpy.data.meshes.new(name)
    bm = bmesh.new()
    bmesh.ops.create_cube(bm, size=1.0)
    for v in bm.verts:
        v.co = Vector((
            loc[0] + (v.co.x + 0.5) * size[0],
            loc[1] + (v.co.y + 0.5) * size[1],
            loc[2] + (v.co.z + 0.5) * size[2],
        ))
    bm.to_mesh(me)
    bm.free()
    ob = bpy.data.objects.new(name, me)
    (collection or bpy.context.scene.collection).objects.link(ob)
    if mat:
        me.materials.append(mat)
    return ob


def sky_world(scene, sun_elev_deg=35.0, sun_rot_deg=200.0, strength=1.0):
    world = bpy.data.worlds.new("World")
    scene.world = world
    world.use_nodes = True
    nt = world.node_tree
    bg = nt.nodes["Background"]
    sky = nt.nodes.new("ShaderNodeTexSky")
    # Physical sky; enum names differ between versions, take what exists.
    types = [i.identifier for i in sky.bl_rna.properties["sky_type"].enum_items]
    for want in ("MULTIPLE_SCATTERING", "NISHITA", "SINGLE_SCATTERING", "HOSEK_WILKIE"):
        if want in types:
            sky.sky_type = want
            break
    if hasattr(sky, "sun_elevation"):
        sky.sun_elevation = math.radians(sun_elev_deg)
        sky.sun_rotation = math.radians(sun_rot_deg)
    if hasattr(sky, "sun_disc"):
        sky.sun_disc = False  # the explicit sun lamp carries the direct light
    nt.links.new(sky.outputs["Color"], bg.inputs["Color"])
    bg.inputs["Strength"].default_value = strength
    return sky.sky_type


def sun_lamp(scene, elev_deg=35.0, rot_deg=200.0, strength=4.0):
    ld = bpy.data.lights.new("Sun", "SUN")
    ld.energy = strength
    ld.angle = math.radians(0.53)
    ob = bpy.data.objects.new("Sun", ld)
    scene.collection.objects.link(ob)
    # Sun points down -Z; tilt from zenith by (90 - elev), then spin.
    ob.rotation_euler = (math.radians(90 - elev_deg), 0.0, math.radians(rot_deg))
    return ob


def camera(scene, loc, target, lens=24.0, ortho_scale=None):
    cd = bpy.data.cameras.new("Camera")
    ob = bpy.data.objects.new("Camera", cd)
    scene.collection.objects.link(ob)
    ob.location = loc
    direction = Vector(target) - Vector(loc)
    ob.rotation_euler = direction.to_track_quat("-Z", "Y").to_euler()
    if ortho_scale:
        cd.type = "ORTHO"
        cd.ortho_scale = ortho_scale
    else:
        cd.lens = lens
    cd.clip_end = 1000.0
    scene.camera = ob
    return ob


def view_settings(scene):
    vs = scene.view_settings
    try:
        vs.view_transform = "AgX"
    except TypeError:
        vs.view_transform = "Filmic"
    vs.exposure = 0.0


# ---------------------------------------------------------------- fixtures
def build_interior():
    scene = reset_scene()
    W, D, H = 8.0, 6.0, 3.0
    t = 0.2
    plaster = mat_principled("plaster", (0.8, 0.78, 0.74), 0.8)
    floor_m = mat_principled("oak", (0.45, 0.30, 0.18), 0.35)
    frame_m = mat_principled("frame", (0.05, 0.05, 0.05), 0.4)
    glass = mat_principled("glass", (1.0, 1.0, 1.0), 0.0, transmission=1.0, ior=1.5)
    fabric = mat_principled("fabric", (0.25, 0.32, 0.45), 0.9)
    wood = mat_principled("walnut", (0.25, 0.14, 0.08), 0.3)

    box("floor", (-t, -t, -t), (W + 2 * t, D + 2 * t, t), floor_m)
    box("ceiling", (-t, -t, H), (W + 2 * t, D + 2 * t, t), plaster)
    box("wall_back", (-t, D, 0), (W + 2 * t, t, H), plaster)
    box("wall_left", (-t, 0, 0), (t, D, H), plaster)
    box("wall_right", (W, 0, 0), (t, D, H), plaster)
    # Glazed front wall (y = 0): mullions + transom + double glass panes.
    n_bays = 5
    for i in range(n_bays + 1):
        x = i * W / n_bays - 0.04
        box(f"mullion_{i}", (x, -0.1, 0), (0.08, 0.1, H), frame_m)
    box("transom", (0, -0.1, H - 0.1), (W, 0.1, 0.1), frame_m)
    box("sill", (0, -0.1, 0), (W, 0.1, 0.05), frame_m)
    box("glass_outer", (0, -0.08, 0.05), (W, 0.01, H - 0.15), glass)
    box("glass_inner", (0, -0.03, 0.05), (W, 0.01, H - 0.15), glass)
    # Outside ground so the view out is not black.
    box("ground", (-30, -40, -0.3), (70, 40, 0.1), mat_principled("grass", (0.15, 0.25, 0.08), 0.9))
    # Furniture.
    box("sofa_base", (1.0, 3.8, 0), (2.4, 0.9, 0.45), fabric)
    box("sofa_back", (1.0, 4.5, 0.45), (2.4, 0.2, 0.4), fabric)
    box("table", (4.2, 2.0, 0.72), (1.8, 0.9, 0.04), wood)
    for j, (lx, ly) in enumerate([(4.25, 2.05), (5.9, 2.05), (4.25, 2.8), (5.9, 2.8)]):
        box(f"table_leg_{j}", (lx, ly, 0), (0.05, 0.05, 0.72), wood)
    box("shelf", (7.4, 1.0, 0), (0.4, 3.0, 2.2), wood)
    box("rug", (0.8, 2.6, 0.0), (3.0, 2.0, 0.01), mat_principled("rug", (0.6, 0.55, 0.45), 1.0))
    box("cabinet", (0.2, 5.3, 0), (2.0, 0.5, 0.9), plaster)

    sky_world(scene, 30, 200, 1.0)
    sun_lamp(scene, 30, 200, 4.0)
    camera(scene, (7.2, 5.4, 1.5), (2.0, 0.5, 1.0), lens=18.0)
    view_settings(scene)
    return scene


def _chair_mesh():
    """Small chair: seat + back + 4 legs (~140 tris)."""
    import bmesh

    me = bpy.data.meshes.new("chair_mesh")
    bm = bmesh.new()
    parts = [((0, 0, 0.42), (0.45, 0.45, 0.04)), ((0, 0.41, 0.46), (0.45, 0.04, 0.45))]
    for lx in (0.0, 0.41):
        for ly in (0.0, 0.41):
            parts.append(((lx, ly, 0), (0.04, 0.04, 0.42)))
    for loc, size in parts:
        geom = bmesh.ops.create_cube(bm, size=1.0)
        for v in geom["verts"]:
            v.co = Vector((loc[0] + (v.co.x + 0.5) * size[0],
                           loc[1] + (v.co.y + 0.5) * size[1],
                           loc[2] + (v.co.z + 0.5) * size[2]))
    bm.to_mesh(me)
    bm.free()
    return me


def _tree_mesh():
    """Low-poly tree: trunk cylinder + icosphere crown (~400 tris)."""
    import bmesh

    me = bpy.data.meshes.new("tree_mesh")
    bm = bmesh.new()
    bmesh.ops.create_cone(bm, cap_ends=True, segments=8, radius1=0.12, radius2=0.08, depth=2.0,
                          matrix=__import__("mathutils").Matrix.Translation((0, 0, 1.0)))
    bmesh.ops.create_icosphere(bm, subdivisions=2, radius=1.2,
                               matrix=__import__("mathutils").Matrix.Translation((0, 0, 2.8)))
    bm.to_mesh(me)
    bm.free()
    return me


def build_exterior(n_instances=2000):
    import random

    rnd = random.Random(1)
    scene = reset_scene()
    concrete = mat_principled("concrete", (0.55, 0.55, 0.52), 0.7)
    glass = mat_principled("tinted", (0.1, 0.14, 0.16), 0.05)
    ground_m = mat_principled("paving", (0.35, 0.34, 0.32), 0.8)
    chair_m = mat_principled("chair", (0.7, 0.2, 0.1), 0.5)
    leaf_m = mat_principled("leaf", (0.12, 0.3, 0.08), 0.8)

    box("ground", (-120, -120, -0.1), (240, 240, 0.1), ground_m)
    # Massing: a grid of blocks with varied heights and glazed bands.
    for i in range(4):
        for j in range(3):
            h = 12 + rnd.random() * 30
            x, y = -60 + i * 32, 10 + j * 30
            box(f"block_{i}_{j}", (x, y, 0), (20, 18, h), concrete)
            for k in range(int(h // 3.5)):
                box(f"band_{i}_{j}_{k}", (x - 0.05, y - 0.05, k * 3.5 + 1.0), (20.1, 18.1, 1.6), glass)

    # Prototype objects live in an excluded collection; instances reference them.
    proto = bpy.data.collections.new("prototypes")
    scene.collection.children.link(proto)
    chair_coll = bpy.data.collections.new("chair_proto")
    tree_coll = bpy.data.collections.new("tree_proto")
    proto.children.link(chair_coll)
    proto.children.link(tree_coll)
    chair = bpy.data.objects.new("chair", _chair_mesh())
    chair.data.materials.append(chair_m)
    chair_coll.objects.link(chair)
    tree = bpy.data.objects.new("tree", _tree_mesh())
    tree.data.materials.append(leaf_m)
    tree_coll.objects.link(tree)
    vl = scene.view_layers[0]
    vl.layer_collection.children["prototypes"].exclude = True

    inst_coll = bpy.data.collections.new("instances")
    scene.collection.children.link(inst_coll)
    n_trees = n_instances // 4
    for n in range(n_instances):
        is_tree = n < n_trees
        e = bpy.data.objects.new(f"inst_{n}", None)
        e.instance_type = "COLLECTION"
        e.instance_collection = tree_coll if is_tree else chair_coll
        if is_tree:
            e.location = (rnd.uniform(-80, 80), rnd.uniform(-80, 5), 0)
            s = rnd.uniform(0.7, 1.4)
            e.scale = (s, s, s)
        else:
            # Plaza of chairs in rows in front of the blocks.
            r, c = divmod(n - n_trees, 50)
            e.location = (-40 + c * 1.6, -10 - r * 1.6, 0)
        e.rotation_euler = (0, 0, rnd.uniform(0, 2 * math.pi))
        inst_coll.objects.link(e)

    sky_world(scene, 40, 150, 1.0)
    sun_lamp(scene, 40, 150, 4.0)
    camera(scene, (60, -90, 35), (-10, 0, 5), lens=28.0)
    view_settings(scene)
    return scene


def build_axon():
    scene = reset_scene()
    clay = mat_principled("clay", (0.8, 0.8, 0.8), 1.0)
    coll = scene.collection
    box("site", (-15, -15, -0.2), (30, 30, 0.2))
    # Small two-storey building with a cut-out courtyard, stair core and roof plant.
    box("slab_0", (0, 0, 0), (12, 9, 0.3))
    box("slab_1", (0, 0, 3.3), (12, 9, 0.3))
    box("roof", (0, 0, 6.6), (12, 9, 0.3))
    box("wall_n", (0, 8.7, 0), (12, 0.3, 6.6))
    box("wall_w", (0, 0, 0), (0.3, 9, 6.6))
    box("wall_e_low", (11.7, 0, 0), (0.3, 4, 6.6))
    for k in range(6):
        box(f"column_{k}", (2 + k * 1.8, 0.2, 0.3), (0.3, 0.3, 3.0))
        box(f"column_up_{k}", (2 + k * 1.8, 0.2, 3.6), (0.3, 0.3, 3.0))
    box("core", (8.5, 5.5, 0), (3.0, 3.0, 8.0))
    box("plant", (2.0, 4.0, 6.9), (3.0, 2.0, 1.2))
    box("canopy", (-3, -2, 3.0), (5, 4, 0.2))
    for k in range(4):
        box(f"step_{k}", (-3, -2 - (k + 1) * 0.3, 0), (2, 0.3, 0.75 * (k + 1) / 4 * 0.6 + 0.15))
    for k in range(10):
        box(f"fin_{k}", (0.6 + k * 1.1, -0.4, 3.6), (0.08, 0.6, 3.0))
    # Clay override at view-layer level (what a diagram mode would do).
    scene.view_layers[0].material_override = clay

    world = bpy.data.worlds.new("World")
    scene.world = world
    world.use_nodes = True
    world.node_tree.nodes["Background"].inputs["Color"].default_value = (1, 1, 1, 1)
    world.node_tree.nodes["Background"].inputs["Strength"].default_value = 1.0
    # Classic 30/30-ish axonometric: elevation 35.264 (isometric), azimuth 45 deg.
    d = 60.0
    az, el = math.radians(-45), math.radians(35.264)
    target = Vector((6, 4.5, 3))
    loc = target + Vector((math.cos(az) * math.cos(el), math.sin(az) * math.cos(el), math.sin(el))) * d
    camera(scene, tuple(loc), tuple(target), ortho_scale=28.0)
    scene.view_settings.view_transform = "Standard"
    return scene


BUILDERS = {"interior": build_interior, "exterior": build_exterior, "axon": build_axon}


def build(name):
    return BUILDERS[name]()


def _main():
    argv = sys.argv[sys.argv.index("--") + 1:] if "--" in sys.argv else []
    import argparse

    ap = argparse.ArgumentParser()
    ap.add_argument("--fixture", choices=FIXTURES, required=True)
    ap.add_argument("--save", help="write a .blend here")
    a = ap.parse_args(argv)
    build(a.fixture)
    if a.save:
        bpy.ops.wm.save_as_mainfile(filepath=a.save)


if __name__ == "__main__":
    _main()
