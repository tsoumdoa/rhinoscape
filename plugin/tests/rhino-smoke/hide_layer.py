#! python2
import Rhino, System
def w(s):
    f = open(System.Environment.GetEnvironmentVariable("RS_SMOKE_LOG"), "a"); f.write(str(s) + "\n"); f.close()
try:
    doc = Rhino.RhinoDoc.ActiveDoc
    layer = doc.Layers[doc.Layers.FindByFullPath("Spheres", -1)]
    layer.IsVisible = False
    layer.CommitChanges()
    w("hid parent layer Spheres")
except Exception as e:
    w("EXC hide: %s" % e)
