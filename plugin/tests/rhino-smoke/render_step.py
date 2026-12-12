#! python2
# Run in a new, unsaved smoke document. Each call waits for the previous
# edit to reach the Avalonia bitmap, then makes one more edit.
import os, time, System, Rhino
from System.Diagnostics import Stopwatch
from Rhino.Geometry import Point3d, Transform, Vector3d

root = System.Environment.GetEnvironmentVariable("RS_SMOKE_RENDER_DIR")
log = os.path.join(root, "steps.txt")
failure = os.path.join(root, "failure.txt")

def step():
    if os.path.exists(failure):
        return
    with open(os.path.join(root, "start.txt")) as f:
        start = int(f.read())
    n = 0
    if os.path.exists(log):
        with open(log) as f:
            n = len(f.readlines())
    deadline = time.time() + 30
    while True:
        frames = []
        for name in os.listdir(root):
            if name.startswith("frame-") and name.endswith(".txt"):
                with open(os.path.join(root, name)) as f:
                    data = f.read().split()
                if int(data[0]) >= start:
                    frames.append((int(data[1]), name, data))
        if frames:
            break
        if time.time() >= deadline:
            raise Exception("No denoised UI frame for step %d" % n)
        time.sleep(0.01)
    displayed, name, data = min(frames)
    ms = 1000.0 * (displayed - start) / Stopwatch.Frequency
    label = "initial" if n == 0 else ("move" if n == 1 else "camera")
    with open(log, "a") as f:
        f.write("%s %.2f %s %s\n" % (label, ms, name, " ".join(data[2:])))
    if n >= 21:
        return

    doc = Rhino.RhinoDoc.ActiveDoc
    view = doc.Views.ActiveView
    start = Stopwatch.GetTimestamp()
    if n == 0:
        box = [o for o in doc.Objects if o.Attributes.Name == "box"][0]
        if doc.Objects.Transform(box.Id, Transform.Translation(Vector3d(0, 0, 1000)), True) == System.Guid.Empty:
            raise Exception("Box move failed")
    else:
        view.ActiveViewport.SetCameraLocations(Point3d(500, 2500, 0), Point3d(-8000 + n * 400, -6000, 5000))
    view.Redraw()
    with open(os.path.join(root, "start.txt"), "w") as f:
        f.write(str(start))

try:
    step()
except Exception as e:
    with open(failure, "w") as f:
        f.write(str(e))
