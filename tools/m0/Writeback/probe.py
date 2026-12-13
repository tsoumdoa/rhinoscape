#! python2
# Runs only in the separate Rhino process started by writeback.ps1.
import System, Rhino, os, traceback
from Rhino.Geometry import Point3d as P, BoundingBox
root = System.Environment.GetEnvironmentVariable("RS_PROBE_DIR")
units = getattr(Rhino.UnitSystem, System.Environment.GetEnvironmentVariable("RS_PROBE_UNITS"))
assert os.path.basename(root).startswith("rs-check-")
def path(n):
    return os.path.join(root, n)
def model(phase):
    return path(os.path.basename(root) + "-" + phase + ".3dm")
def put(n, value):
    with open(path(n), "w") as f:
        f.write(value)
def save(doc, phase):
    opts = Rhino.FileIO.FileWriteOptions()
    opts.SuppressDialogBoxes = True
    assert doc.Write3dmFile(model(phase), opts)
    doc.Modified = False
def idle(sender, args):
    try:
        with open(path("phase")) as f:
            phase = f.read().strip()
        if not os.path.exists(path(phase + ".ok")):
            return
        Rhino.RhinoApp.Idle -= idle
        doc = Rhino.RhinoDoc.ActiveDoc
        assert os.path.normcase(doc.Path) == os.path.normcase(model(phase))
        obj = next(o for o in doc.Objects if o.Attributes.Name == "ProbeBox")
        assert obj.Attributes.MaterialSource == Rhino.DocObjects.ObjectMaterialSource.MaterialFromObject
        assert "oak" in obj.RenderMaterial.Name.lower(), obj.RenderMaterial.Name
        if phase == "setup":
            save(doc, "reopen")
            Rhino.RhinoApp.RunScript("_RhinoscapeClose _-Open " + model("reopen") +
                " _-RunPythonScript " + path("probe.py") + " _RhinoscapeOpen", False)
        else:
            doc.Modified = False
            put("passed", "ok")
            Rhino.RhinoApp.RunScript("_RhinoscapeClose _-Exit _No", False)
    except:
        put("error", traceback.format_exc())
try:
    doc = Rhino.RhinoDoc.ActiveDoc
    if not os.path.exists(path("created")):
        assert not doc.Path and not list(doc.Objects)
        doc.AdjustModelUnitSystem(units, False)
        plugin = System.Environment.GetEnvironmentVariable("RS_SMOKE_RHP")
        result, pid = Rhino.PlugIns.PlugIn.LoadPlugIn(plugin)
        loaded = Rhino.PlugIns.PlugIn.Find(pid)
        assert loaded and os.path.normcase(loaded.GetType().Assembly.Location) == os.path.normcase(plugin)
        a = Rhino.DocObjects.ObjectAttributes()
        a.Name = "ProbeBox"
        scale = Rhino.RhinoMath.UnitScale(Rhino.UnitSystem.Meters, units)
        doc.Objects.AddBrep(BoundingBox(P(0,0,0), P(scale,2*scale,3*scale)).ToBrep(), a)
        doc.NamedViews.Add("Probe", doc.Views.ActiveView.ActiveViewportID)
        save(doc, "setup")
        put("created", "ok")
    else:
        phase = "reopen" if os.path.exists(path("setup.ok")) else "setup"
        assert doc.ModelUnitSystem == units
        assert os.path.normcase(doc.Path) == os.path.normcase(model(phase))
        if phase == "setup":
            obj = next(o for o in doc.Objects if o.Attributes.Name == "ProbeBox")
            assert doc.Objects.Select(obj.Id)
        put("phase", phase)
        Rhino.RhinoApp.Idle += idle
except:
    put("error", traceback.format_exc())
