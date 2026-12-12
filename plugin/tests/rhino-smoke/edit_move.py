#! python2
import Rhino, System
from Rhino.Geometry import Transform, Vector3d
def w(s):
    f = open(System.Environment.GetEnvironmentVariable("RS_SMOKE_LOG"), "a"); f.write(str(s) + "\n"); f.close()
try:
    doc = Rhino.RhinoDoc.ActiveDoc
    box = [o for o in doc.Objects if o.Attributes.Name == "box"][0]
    doc.Objects.Transform(box.Id, Transform.Translation(Vector3d(0, 0, 500)), True)
    w("moved box")
except Exception as e:
    w("EXC move: %s" % e)
