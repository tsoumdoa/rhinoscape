#! python2
# Run by capture.ps1 inside Rhino 8 (IronPython), once per step listed in ops.txt.
# Steps: init (load the plugin), info (describe the model), view (apply view.json),
# wait (until the app has saved the scene file), quit. Work only on the staged copy.
import os, time, json, traceback, System, Rhino
from Rhino.Geometry import Point3d, Vector3d
from System.Environment import GetEnvironmentVariable as env

root = env("RS_CAPTURE_DIR")

def path(name):
    return os.path.join(root, name)

def read(name):
    with open(path(name)) as f:
        return f.read()

def write(name, text, mode="w"):
    with open(path(name), mode) as f:
        f.write(text)

def log(text):
    write("capture.log", text + "\n", "a")

def scale(doc):
    # metres -> model units
    return Rhino.RhinoMath.UnitScale(Rhino.UnitSystem.Meters, doc.ModelUnitSystem)

def init(doc):
    rhp = env("RS_CAPTURE_RHP")
    rhinoscape = System.Guid("d49e31fb-c478-41f3-aa14-71dd05dfb937")
    result = "already loaded"
    loaded = Rhino.PlugIns.PlugIn.Find(rhinoscape)
    if not loaded:
        result, plugin_id = Rhino.PlugIns.PlugIn.LoadPlugIn(rhp)
        loaded = Rhino.PlugIns.PlugIn.Find(plugin_id) or Rhino.PlugIns.PlugIn.Find(rhinoscape)
    if not loaded and Rhino.PlugIns.PlugIn.LoadPlugIn(rhinoscape):
        loaded = Rhino.PlugIns.PlugIn.Find(rhinoscape)
    if not loaded:
        raise Exception("could not load %s (%s)" % (rhp, result))
    location = loaded.GetType().Assembly.Location
    if os.path.normcase(location) != os.path.normcase(rhp):
        raise Exception("Rhino loaded the plugin from %s instead of %s" % (location, rhp))
    log("plugin %s" % result)

def info(doc):
    s = 1.0 / scale(doc)  # model units -> metres
    box = doc.Objects.BoundingBox
    views = []
    vp = doc.Views.ActiveView.ActiveViewport
    vp.Size = System.Drawing.Size(1280, 720)
    for i in range(doc.NamedViews.Count):
        name = doc.NamedViews[i].Name
        doc.NamedViews.Restore(i, vp)
        loc, tgt = vp.CameraLocation, vp.CameraTarget
        frustum = vp.GetFrustum()
        views.append(dict(name=name, eye=[loc.X * s, loc.Y * s, loc.Z * s], target=[tgt.X * s, tgt.Y * s, tgt.Z * s],
                          parallel=vp.IsParallelProjection, two_point=vp.IsTwoPointPerspectiveProjection,
                          lens=vp.Camera35mmLensLength, frustum=[v for v in frustum[1:]]))
    layers = []
    for l in doc.Layers:
        if l.IsDeleted:
            continue
        objects = doc.Objects.FindByLayer(l) or []
        entry = dict(path=l.FullPath, visible=l.IsVisible, objects=len(objects))
        if objects:
            b = Rhino.Geometry.BoundingBox.Empty
            for o in objects:
                b.Union(o.Geometry.GetBoundingBox(True))
            entry.update(min=[b.Min.X * s, b.Min.Y * s, b.Min.Z * s], max=[b.Max.X * s, b.Max.Y * s, b.Max.Z * s])
        layers.append(entry)
    data = dict(file=doc.Path, units=str(doc.ModelUnitSystem), objects=doc.Objects.Count,
                bbox_min=[box.Min.X * s, box.Min.Y * s, box.Min.Z * s], bbox_max=[box.Max.X * s, box.Max.Y * s, box.Max.Z * s],
                named_views=views, layers=layers, sun_enabled=doc.Lights.Sun.Enabled, lights=doc.Lights.Count)
    write("info.json", json.dumps(data, indent=1))
    log("info written")

def view(doc):
    spec = json.loads(read("view.json"))
    rhino_view = doc.Views.ActiveView
    vp = rhino_view.ActiveViewport
    vp.Size = System.Drawing.Size(spec["width"], spec["height"])
    if spec.get("named_view"):
        index = doc.NamedViews.FindByName(spec["named_view"])
        if index < 0:
            raise Exception("no named view '%s'" % spec["named_view"])
        if not doc.NamedViews.Restore(index, rhino_view.ActiveViewport):
            raise Exception("could not restore '%s'" % spec["named_view"])
        vp.Size = System.Drawing.Size(spec["width"], spec["height"])
    else:
        k = scale(doc)
        eye = Point3d(*[v * k for v in spec["eye"]])
        target = Point3d(*[v * k for v in spec["target"]])
        parallel = spec.get("projection") == "parallel"
        shifted = spec.get("shift_y", 0.0) != 0
        if parallel:
            vp.ChangeToParallelProjection(True)
        else:
            vp.ChangeToPerspectiveProjection(True, 35)
        vp.SetCameraLocations(target, eye)
        vp.CameraUp = Vector3d.ZAxis
        vi = Rhino.DocObjects.ViewportInfo(vp)
        if shifted:
            vi.UnlockFrustumSymmetry()
        aspect = float(spec["width"]) / spec["height"]
        near = 1.0 if not parallel else 0.1 * k
        if parallel:
            h = 0.5 * spec["height_m"] * k
        else:
            import math
            h = near * math.tan(math.radians(spec["fov_y"]) * 0.5)
        shift = spec.get("shift_y", 0.0) * 2 * h  # in frame heights
        w = h * aspect
        far = (eye - target).Length * 20 + 1000 * k
        if not vi.SetFrustum(-w, w, -h + shift, h + shift, near, far):
            raise Exception("invalid frustum")
        if not vp.SetViewProjection(vi, True):
            raise Exception("camera rejected")
    rhino_view.Redraw()
    log("view %s size %s frustum %s" % (vp.Name, vp.Size, vp.GetFrustum()))

def wait(doc):
    out = env("RHINOSCAPE_SAVE_SCENE")
    deadline = time.time() + float(env("RS_CAPTURE_TIMEOUT") or "300")
    stable = None
    while time.time() < deadline:
        if os.path.exists(out):
            stamp = (os.path.getsize(out), os.path.getmtime(out))
            if stable and stable[0] == stamp and time.time() - stable[1] > 4:
                log("scene saved: %s (%d bytes)" % (out, stamp[0]))
                return
            if not stable or stable[0] != stamp:
                stable = (stamp, time.time())
        Rhino.RhinoApp.Wait()
        time.sleep(0.2)
    raise Exception("the app did not save %s" % out)

def quit(doc):
    write("finished", "yes")
    doc.Modified = False
    Rhino.RhinoApp.Exit()

try:
    ops = read("ops.txt").split()
    n = int(read("counter")) if os.path.exists(path("counter")) else 0
    write("counter", str(n + 1))
    op = ops[n]
    doc = Rhino.RhinoDoc.ActiveDoc
    if op not in ("init", "quit") and os.path.normcase(os.path.dirname(doc.Path or "")) != os.path.normcase(root):
        raise Exception("unexpected document %s" % doc.Path)
    globals()[op](doc)
except Exception as e:
    write("failure.txt", "%s\n%s" % (e, traceback.format_exc()))
    log("EXC %s" % e)
