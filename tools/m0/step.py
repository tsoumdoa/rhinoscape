#! python2
# One IronPython invocation per operation, so Rhino closes each undo record
# and flushes the ChangeQueue between edits. Only work on staged documents.
import os, time, json, traceback, System, Rhino
from Rhino.Geometry import Point3d as P, Vector3d as V, Transform, Plane
from System.Diagnostics import Stopwatch, Process
from System.Environment import GetEnvironmentVariable as env

root = env("RS_M0_DIR")
def path(name):
    return os.path.join(root, name)
def read(name):
    with open(path(name)) as f:
        return f.read()
def write(name, value, mode="w"):
    with open(path(name), mode) as f:
        f.write(str(value))
def log(text):
    write("run.log", text + "\n", "a")

def camera(doc, scene, n):
    view = doc.Views.ActiveView
    vp = view.ActiveViewport
    if scene == "motion":
        vp.Size = System.Drawing.Size(1280, 720)
        vp.ChangeToPerspectiveProjection(True, 35)
        vp.SetCameraDirection(V(-1, 1, -.6), True)
        vp.CameraUp = V.ZAxis
        vp.ZoomExtents()
        view.Redraw()
        return
    if scene in ("interior", "room"):
        eye, target, height = P(-2550 + 26*n, 910, 1700), P(-3600, -2270, 1390), 1.02
    elif scene == "facade":
        eye, target, height = P(14500, -22000, 8800), P(0, -400, 1300), .66
    elif scene == "exterior":
        eye, target, height = P(43700 + 620*n, -35200, 25800), P(12000, 9000, 8900), 0.59
    else:
        eye, target, height = P(16500 + 350*n, -22000, 20700), P(0, 0, 1000), 15400.0
    if n == 0:
        vp.Size = System.Drawing.Size(1280, 720)
        if scene == "section":
            vp.ChangeToParallelProjection(True)
        else:
            vp.ChangeToPerspectiveProjection(True, 35)
    vp.SetCameraLocations(target, eye)
    vp.CameraUp = V.ZAxis
    vi = Rhino.DocObjects.ViewportInfo(vp)
    h = height * 0.5
    w = h * 16.0 / 9
    if not vi.SetFrustum(-w, w, -h, h, 1, 150000):
        raise Exception("invalid projection")
    if not vp.SetViewProjection(vi, True):
        raise Exception("camera rejected")
    view.Redraw()
    if n == 0:
        log("viewport %s %s" % (vp.Size, vp.GetFrustum()))

def save(doc, name):
    options = Rhino.FileIO.FileWriteOptions()
    options.SuppressDialogBoxes = True
    options.WriteSelectedObjectsOnly = False
    if not doc.Write3dmFile(path(name + ".3dm"), options):
        raise Exception("write failed: " + name)

def prepare(doc, scene):
    camera(doc, scene, 0)
    if scene == "exterior":
        # The sample's default opaque panels completely mask the repeated
        # window blocks and slabs. Use a glass facade on the staged copy.
        layer = next(l for l in doc.Layers if l.Name == "Panels")
        mat = Rhino.DocObjects.Material()
        mat.Name = "Facade glass"
        mat.Transparency = 0.85
        mat.IndexOfRefraction = 1.45
        mat.TransparentColor = System.Drawing.Color.FromArgb(170, 201, 218)
        render = Rhino.Render.RenderMaterial.CreateBasicMaterial(mat, doc)
        doc.RenderMaterials.Add(render)
        layer.RenderMaterial = render
        layer.CommitChanges()
        if env("RS_M0_CASE") == "stress":
            # Retain the original camera and add 15 translated copies, sharing definitions.
            original = [o.Id for o in doc.Objects if not o.IsInstanceDefinitionGeometry]
            for x in range(4):
                for y in range(4):
                    if x == y == 0:
                        continue
                    move = Transform.Translation(V(-36000*x, 30000*y, 0))
                    for oid in original:
                        if doc.Objects.Transform(oid, move, False) == System.Guid.Empty:
                            raise Exception("failed to copy tower object")
    if scene == "interior":
        # The project has layer materials and glass but no bitmap. Add a small
        # high-contrast weave to the existing floor finish on the test copy.
        from System.Drawing import Bitmap, Color
        tex = path("weave.png")
        bmp = Bitmap(64, 64)
        for x in range(64):
            for y in range(64):
                c = 22 if (x // 4 + y // 8) % 2 == 0 else 0
                bmp.SetPixel(x, y, Color.FromArgb(188 + c, 167 + c, 110 + c))
        bmp.Save(tex, System.Drawing.Imaging.ImageFormat.Png)
        bmp.Dispose()
        layer = next(l for l in doc.Layers if l.Name == "Tatami_Mat")
        mat = Rhino.DocObjects.Material(doc.Materials[layer.RenderMaterialIndex])
        if not mat.SetBitmapTexture(tex):
            raise Exception("could not assign floor texture")
        render = Rhino.Render.RenderMaterial.CreateBasicMaterial(mat, doc)
        doc.RenderMaterials.Add(render)
        layer.RenderMaterial = render
        layer.CommitChanges()
    if scene == "section":
        # Rhino keeps the side along the plane normal. Retain the rooms below the cut.
        plane = Plane(P(0, 0, 2160), -V.ZAxis)
        cid = doc.Objects.AddClippingPlane(plane, 18000, 16000, doc.Views.ActiveView.ActiveViewportID)
        if cid == System.Guid.Empty:
            raise Exception("clipping plane rejected")
    save(doc, scene)
    doc.Modified = False

def change_sun(doc, label):
    sun = doc.Lights.Sun
    sun.ManualControlOn = True
    sun.North = 90.0
    sun.Azimuth = 90.0 if label in ("morning", "restored") else 270.0
    sun.Altitude = 35.0
    sun.Intensity = 0.25 if label == "dim" else 1.0
    sun.Enabled = label != "disabled"
    doc.Views.Redraw()
    light = doc.Lights.Sun.Light
    direction = light.Direction
    direction.Unitize()
    log("sun %s on=%s direction=%s intensity=%s" % (label, sun.Enabled, direction, sun.Intensity))
    write("sun-" + label + ".json", json.dumps(dict(
        X=-direction.X, Y=-direction.Y, Z=-direction.Z)))

def start(folder):
    if folder:
        os.mkdir(path(folder))
        photo = folder in ("morning-sun", "golden-hour", "overcast-soft", "gallery-white", "dusk-interior")
        mode = "Photo" if photo else folder if folder in ("Clay", "Line", "Paper", "Muted") else None
        System.Environment.SetEnvironmentVariable("RS_SMOKE_DIAGRAM", mode)
        System.Environment.SetEnvironmentVariable("RS_SMOKE_PRESET", folder if photo else None)
        System.Environment.SetEnvironmentVariable("RS_SMOKE_RENDER_DIR", path(folder))
    write("start", Stopwatch.GetTimestamp())

def capture(label):
    folder = env("RS_SMOKE_RENDER_DIR")
    started = int(read("start"))
    deadline = time.time() + (120 if env("RS_SMOKE_DIAGRAM") or env("RS_M0_CASE") in ("stress", "motion") else 35)
    while time.time() < deadline:
        for name in sorted(os.listdir(folder)):
            if not name.startswith("frame-") or not name.endswith(".txt"):
                continue
            stem = os.path.join(folder, name[:-4])
            try:
                with open(stem + ".txt") as f:
                    fields = f.read().split()
                if int(fields[0]) < started:
                    continue
                with open(stem + ".json") as f:
                    row = json.loads(f.read())
            except IOError as ex:
                # The rename is visible before Windows releases the handle.
                if ex.errno != 32:
                    raise
                continue
            executable = Process.GetProcessById(row["Id"]).MainModule.FileName
            if os.path.normcase(executable) != os.path.normcase(env("RS_M0_EXE")):
                raise Exception("unexpected renderer executable")
            ms = (int(fields[1]) - started) * 1000.0 / Stopwatch.Frequency
            row.update(label=label, ms=round(ms, 2), size=fields[2], samples=int(fields[3]),
                       backend=fields[4], device=fields[5], denoise=fields[6], hits=int(fields[7]),
                       gpu=" ".join(fields[8:]), frame=os.path.relpath(stem, root))
            write("results.jsonl", json.dumps(row) + "\n", "a")
            log("%s %.1fms %s hits=%d %s" % (label, ms, fields[2], row["hits"], row["Scene"]))
            return
        time.sleep(0.01)
    raise Exception("no denoised frame for " + label)

def execute(args):
    op, scene = args[0], args[1]
    doc = Rhino.RhinoDoc.ActiveDoc
    if op == "init":
        plugin = env("RS_SMOKE_RHP")
        loaded = Rhino.PlugIns.PlugIn.Find(System.Guid("d49e31fb-c478-41f3-aa14-71dd05dfb937"))
        if not loaded:
            result, plugin_id = Rhino.PlugIns.PlugIn.LoadPlugIn(plugin)
            log("load %s" % result)
            loaded = Rhino.PlugIns.PlugIn.Find(plugin_id)
        if not loaded or os.path.normcase(loaded.GetType().Assembly.Location) != os.path.normcase(plugin):
            raise Exception("unexpected plugin assembly")
        return
    if op == "finish":
        write("finished", "yes")
        return
    if doc.Path and os.path.normcase(os.path.dirname(doc.Path)) != os.path.normcase(root):
        raise Exception("unexpected document outside M0 staging")
    if op == "open":
        doc.Modified = False
        start(scene)
    elif op == "prepare":
        prepare(doc, scene)
    elif op == "check":
        if os.path.basename(doc.Path) != scene + ".3dm":
            raise Exception("wrong document " + doc.Path)
        camera(doc, args[2], 0)
        if env("RS_SMOKE_SUN") == "1":
            change_sun(doc, "morning")
    elif op == "lamp":
        start(None)
        lamp = Rhino.Geometry.Light()
        lamp.LightStyle = Rhino.Geometry.LightStyle.WorldPoint
        lamp.Location = P(0, 0, 1700)
        lamp.Intensity = 1.0
        lamp.PowerWatts = 1000
        lamp.Diffuse = System.Drawing.Color.OrangeRed if scene == "warm" else System.Drawing.Color.Blue
        lamp.IsEnabled = scene != "off"
        if scene == "warm":
            i = doc.Lights.Add(lamp)
            if i < 0:
                raise Exception("could not add lamp")
            write("lamp-index", i)
        elif not doc.Lights.Modify(int(read("lamp-index")), lamp):
            raise Exception("could not change lamp")
        doc.Views.Redraw()
    elif op == "sun":
        start(None)
        change_sun(doc, scene)
    elif op == "capture":
        capture(scene)
        if scene == "moved" and env("RS_M0_CASE") == "locked":
            write("moved.ok", "ok")
    elif op == "await":
        deadline = time.time() + 100
        while not os.path.exists(path(scene + ".ok")):
            if os.path.exists(path("failure.txt")) or time.time() > deadline:
                raise Exception("missing marker: " + scene)
            time.sleep(.02)
    elif op == "camera":
        start(None)
        camera(doc, scene, int(args[2]))
    elif op == "save":
        save(doc, scene)
    elif op == "move":
        obj = next(o for o in doc.Objects if doc.Layers[o.Attributes.LayerIndex].Name == "Core")
        start(None)
        if doc.Objects.Transform(obj.Id, Transform.Translation(V(3000, 0, 4500)), True) == System.Guid.Empty:
            raise Exception("transform failed")
    elif op == "hide":
        layer = next(l for l in doc.Layers if l.Name == "Panels")
        start(None)
        layer.IsVisible = False
        layer.SetPersistentVisibility(False)
        layer.CommitChanges()
    elif op == "before":
        start(None)
    elif op == "block":
        # The desk is a solid inside the repeated nested Workstation block.
        block = next(b for b in doc.InstanceDefinitions if b.Name == "Desk")
        objects = block.GetObjects()
        geos = [o.Geometry.Duplicate() for o in objects]
        for g in geos:
            g.Transform(Transform.Translation(V(0, -900, 0)))
        start(None)
        if not doc.InstanceDefinitions.ModifyGeometry(block.Index, geos, [o.Attributes.Duplicate() for o in objects]):
            raise Exception("block modification failed")
    elif op == "kill":
        row = json.loads(read("results.jsonl").splitlines()[-1])
        process = Process.GetProcessById(row["Id"])
        if not System.IO.FileInfo(process.MainModule.FileName).FullName.lower() == env("RS_M0_EXE").lower():
            raise Exception("unexpected executable")
        process.Kill()
        if not process.WaitForExit(5000):
            raise Exception("app did not terminate")
        start(scene)
    elif op == "unclip":
        obj = next(o for o in doc.Objects if isinstance(o.Geometry, Rhino.Geometry.ClippingPlaneSurface))
        start(None)
        if not doc.Objects.Delete(obj.Id, True):
            raise Exception("clip removal failed")
    else:
        raise Exception("unexpected step " + op)

try:
    if not os.path.exists(path("failure.txt")):
        n = int(read("index")) if os.path.exists(path("index")) else 0
        args = read("steps.txt").splitlines()[n].split()
        log("step %d %s" % (n, " ".join(args)))
        execute(args)
        write("index", n + 1)
except Exception:
    # Preserve the renderer's original failure when an awaited marker never arrived.
    if not os.path.exists(path("failure.txt")):
        write("failure.txt", traceback.format_exc())
    log(traceback.format_exc())
