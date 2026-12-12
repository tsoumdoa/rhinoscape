#! python2
import Rhino, System
Rhino.RhinoDoc.ActiveDoc.Modified = False
root = System.Environment.GetEnvironmentVariable("RS_SMOKE_RENDER_DIR")
if root:
    System.IO.File.WriteAllText(System.IO.Path.Combine(root, "finished"), "done")
Rhino.RhinoApp.Exit()
