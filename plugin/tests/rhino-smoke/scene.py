#! python2
# Loads the plug-in and builds the smoke-test scene. Run by run-smoke.ps1 inside Rhino (IronPython).
import Rhino, System
from Rhino.Geometry import Point3d, Box, BoundingBox, Sphere, Transform, Vector3d, InstanceReferenceGeometry

def w(s):
    f = open(System.Environment.GetEnvironmentVariable("RS_SMOKE_LOG"), "a"); f.write(str(s) + "\n"); f.close()

try:
    w("runtime: " + System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription)
    w("LoadPlugIn: %s" % (Rhino.PlugIns.PlugIn.LoadPlugIn(System.Environment.GetEnvironmentVariable("RS_SMOKE_RHP")),))
    doc = Rhino.RhinoDoc.ActiveDoc
    w("units: %s" % doc.ModelUnitSystem)
    a = Rhino.DocObjects.ObjectAttributes(); a.Name = "box"
    doc.Objects.AddBox(Box(BoundingBox(Point3d(0, 0, 0), Point3d(1000, 1000, 1000))), a)
    # Spheres/Ball (child layer): hidden in a later step through its parent
    parent = Rhino.DocObjects.Layer(); parent.Name = "Spheres"; pidx = doc.Layers.Add(parent)
    child = Rhino.DocObjects.Layer(); child.Name = "Ball"; child.ParentLayerId = doc.Layers[pidx].Id; cidx = doc.Layers.Add(child)
    a2 = Rhino.DocObjects.ObjectAttributes(); a2.LayerIndex = cidx
    doc.Objects.AddSphere(Sphere(Point3d(3000, 0, 0), 500), a2)
    # a layer that is off from the start: its object must never reach the app
    hl = Rhino.DocObjects.Layer(); hl.Name = "Off"; hidx = doc.Layers.Add(hl)
    a3 = Rhino.DocObjects.ObjectAttributes(); a3.LayerIndex = hidx
    doc.Objects.AddSphere(Sphere(Point3d(-3000, 0, 0), 300), a3)
    doc.Layers[hidx].IsVisible = False
    chair = doc.InstanceDefinitions.Add("chair", "", Point3d.Origin, [Box(BoundingBox(Point3d(0, 0, 0), Point3d(400, 400, 800))).ToBrep()])
    cid = doc.InstanceDefinitions[chair].Id
    table = doc.InstanceDefinitions.Add("table", "", Point3d.Origin, [
        InstanceReferenceGeometry(cid, Transform.Identity),
        InstanceReferenceGeometry(cid, Transform.Translation(Vector3d(1000, 0, 0)))])
    doc.Objects.AddInstanceObject(chair, Transform.Translation(Vector3d(0, 2000, 0)))
    doc.Objects.AddInstanceObject(chair, Transform.Translation(Vector3d(1000, 2000, 0)) * Transform.Mirror(Point3d.Origin, Vector3d(1, 0, 0)))
    doc.Objects.AddInstanceObject(table, Transform.Translation(Vector3d(0, 5000, 0)))
    w("objects: %d" % doc.Objects.Count)
except Exception as e:
    w("EXC scene: %s" % e)
