#! python2
import Rhino, System
def w(s):
    f = open(System.Environment.GetEnvironmentVariable("RS_SMOKE_LOG"), "a"); f.write(str(s) + "\n"); f.close()
try:
    doc = Rhino.RhinoDoc.ActiveDoc
    t = [o for o in doc.Objects if isinstance(o, Rhino.DocObjects.InstanceObject) and o.InstanceDefinition.Name == "table"][0]
    doc.Objects.Delete(t, True)
    w("deleted table (nested blocks)")
except Exception as e:
    w("EXC delete: %s" % e)
