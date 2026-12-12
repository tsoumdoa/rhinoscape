#! python2
import Rhino, System
from Rhino.Geometry import Point3d
def w(s):
    f = open(System.Environment.GetEnvironmentVariable("RS_SMOKE_LOG"), "a"); f.write(str(s) + "\n"); f.close()
try:
    view = Rhino.RhinoDoc.ActiveDoc.Views.ActiveView
    view.ActiveViewport.SetCameraLocations(Point3d(500, 2500, 0), Point3d(-8000, -6000, 5000))
    view.Redraw()
    w("moved camera of %s" % view.ActiveViewport.Name)
except Exception as e:
    w("EXC camera: %s" % e)
