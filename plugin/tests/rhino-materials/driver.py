#! python2
# Rhino side of the live material library check. Runs commands written by MaterialClient
# (cmd-N files in RS_MAT_DIR) from a UI timer, i.e. between commands, so Rhino stays idle and
# the plugin can serve material requests (it refuses them while a command runs). Answers ack-N.
# Commands: deselect | select <n> | material-of <guid> | layer-material <full path>
#           | material-count | undo | quit
import Rhino, System, os, time, scriptcontext
import Eto

D = System.Environment.GetEnvironmentVariable("RS_MAT_DIR")
LOG = os.path.join(D, "script.log")
TYPES = (Rhino.DocObjects.ObjectType.Brep | Rhino.DocObjects.ObjectType.Extrusion |
         Rhino.DocObjects.ObjectType.Mesh | Rhino.DocObjects.ObjectType.SubD)

def log(s):
    with open(LOG, "a") as f:
        f.write("%s %s\n" % (time.strftime("%H:%M:%S"), s))

def read(path):
    with open(path) as f:
        return f.read()

def write(path, text):
    tmp = path + ".tmp"
    with open(tmp, "w") as f:
        f.write(text)
    os.rename(tmp, path)

def pickable(doc, o):
    if o.IsLocked or o.IsHidden or not o.Visible: return False
    layer = doc.Layers[o.Attributes.LayerIndex]
    return layer.IsVisible and not layer.IsLocked

def run(cmd):
    doc = Rhino.RhinoDoc.ActiveDoc
    op, _, arg = cmd.partition(" ")
    if op == "deselect":
        doc.Objects.UnselectAll()
        doc.Views.Redraw()
        return "ok"
    if op == "select":
        doc.Objects.UnselectAll()
        s = Rhino.DocObjects.ObjectEnumeratorSettings()
        s.ObjectTypeFilter = TYPES
        s.NormalObjects = True
        s.LockedObjects = False
        s.HiddenObjects = False
        picked = []
        for o in doc.Objects.GetObjectList(s):
            if len(picked) >= int(arg): break
            if pickable(doc, o):
                o.Select(True)
                picked.append(str(o.Id))
        doc.Views.Redraw()
        return " ".join(picked)
    if op == "material-of":
        o = doc.Objects.FindId(System.Guid(arg))
        rm = o.RenderMaterial
        return "%s|%s" % (o.Attributes.MaterialSource, rm.Name if rm else "")
    if op == "lock-layer" or op == "unlock-layer":
        index = doc.Layers.FindByFullPath(arg, -1)
        if index < 0 or index == doc.Layers.CurrentLayerIndex: return "unavailable"
        layer = doc.Layers[index]
        layer.IsLocked = op == "lock-layer"
        return "ok" if doc.Layers.Modify(layer, index, True) else "failed"
    if op == "layer-material":
        i = doc.Layers.FindByFullPath(arg, -1)
        if i < 0: return "missing"
        rm = doc.Layers[i].RenderMaterial
        return rm.Name if rm else ""
    if op == "material-count":
        return str(doc.RenderMaterials.Count)
    if op == "undo":
        return "ok" if Rhino.RhinoApp.RunScript("_Undo", False) else "failed"
    if op == "quit":
        scriptcontext.sticky["rs_mat_timer"].Stop()
        doc.Modified = False   # never save: this is a copy, and the check leaves no trace
        Rhino.RhinoApp.Exit()
        return "ok"
    return "unknown command"

state = {"n": 0}

def tick(sender, e):
    if Rhino.Commands.Command.InCommand(): return
    path = os.path.join(D, "cmd-%d" % state["n"])
    if not os.path.exists(path): return
    try:
        cmd = read(path).strip()
    except IOError:
        return
    n = state["n"]
    state["n"] = n + 1
    try:
        res = run(cmd)
    except Exception as ex:
        res = "EXC %s" % ex
    log("%d %s -> %s" % (n, cmd, res))
    if cmd != "quit":
        write(os.path.join(D, "ack-%d" % n), res)

rhp = System.Environment.GetEnvironmentVariable("RS_MAT_RHP")
if rhp:
    log("LoadPlugIn: %s" % (Rhino.PlugIns.PlugIn.LoadPlugIn(rhp),))
log("model: %s" % Rhino.RhinoDoc.ActiveDoc.Path)

old = scriptcontext.sticky.get("rs_mat_timer")
if old: old.Stop()
t = Eto.Forms.UITimer()
t.Interval = 0.1
t.Elapsed += tick
scriptcontext.sticky["rs_mat_timer"] = t
t.Start()
log("driver started")
