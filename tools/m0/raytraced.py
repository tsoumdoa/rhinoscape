#! python2
# Reference for the photos case. Runs in a separate Rhino process on a temp copy.
import os, System, Rhino, traceback, time
root = System.Environment.GetEnvironmentVariable("RS_COMPARE_DIR")
assert os.path.basename(root).startswith("rs-compare-")
try:
    doc = Rhino.RhinoDoc.ActiveDoc
    assert os.path.normcase(os.path.dirname(doc.Path)) == os.path.normcase(root)
    name = os.path.splitext(os.path.basename(doc.Path))[0]
    assert name in ("facade", "room")
    view = doc.Views.ActiveView
    vp = view.ActiveViewport
    vp.Size = System.Drawing.Size(1280, 720)
    expected = (14500, -22000, 8800) if name == "facade" else (-2550, 910, 1700)
    assert vp.CameraLocation.DistanceTo(Rhino.Geometry.Point3d(*expected)) < .01
    target = (0, -400, 1300) if name == "facade" else (-3600, -2270, 1390)
    assert vp.CameraTarget.DistanceTo(Rhino.Geometry.Point3d(*target)) < .01
    h = .33 if name == "facade" else .51
    w = h * 16.0 / 9
    projection = Rhino.DocObjects.ViewportInfo(vp)
    assert projection.SetFrustum(-w, w, -h, h, 1, 150000)
    assert vp.SetViewProjection(projection, True)
    mode = Rhino.Display.DisplayModeDescription.GetDisplayMode(Rhino.Display.DisplayModeDescription.RaytracedId)
    assert mode
    vp.DisplayMode = mode
    view.Redraw()
    assert vp.DisplayMode.Id == mode.Id
    # Request the display mode explicitly. ViewCapture can otherwise return
    # the previous display mode while a hidden viewport is switching.
    start = time.time()
    active = False
    while time.time() - start < 15:
        Rhino.RhinoApp.Wait()
        renderer = view.RealtimeDisplayMode
        if (vp.DisplayMode.Id == mode.Id and renderer is not None and
                renderer.IsRendererStarted() and renderer.LastRenderedPass() > 0):
            active = True
            break
        time.sleep(.05)
    if active:
        capture = Rhino.Display.ViewCapture()
        capture.Width = 1920
        capture.Height = 1080
        capture.DrawAxes = False
        capture.DrawGrid = False
        capture.DrawGridAxes = False
        capture.RealtimeRenderPasses = 64
        image = capture.CaptureToBitmap(view)
        active = vp.DisplayMode.Id == mode.Id and view.RealtimeDisplayMode == renderer
    else:
        image = view.CaptureToBitmap(System.Drawing.Size(1920, 1080), mode)
    assert image and image.Width == 1920 and image.Height == 1080
    image.Save(os.path.join(root, name + ".png"), System.Drawing.Imaging.ImageFormat.Png)
    image.Dispose()
    rendered = Rhino.Display.DisplayModeDescription.GetDisplayMode(Rhino.Display.DisplayModeDescription.RenderedId)
    control = view.CaptureToBitmap(System.Drawing.Size(1920, 1080), rendered)
    assert control
    control.Save(os.path.join(root, name + "-control.png"), System.Drawing.Imaging.ImageFormat.Png)
    control.Dispose()
    with open(os.path.join(root, "reference.log"), "a") as f:
        f.write("%s Raytraced mode %s %s s %s\n" % (name, mode.Id, time.time()-start, vp.GetFrustum()))
        if active:
            f.write("%s active renderer %s\n" % (name, renderer))
        else:
            f.write("%s could not verify renderer, control run only\n" % name)
    doc.Modified = False
except:
    open(os.path.join(root, "error"), "w").write(traceback.format_exc())
