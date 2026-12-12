using System.Collections.Concurrent;
using Rhinoscape.Protocol;

// Live check of material library assignment (F8), driven from run-materials.ps1 on a COPY of a
// model. Plays the app: sends MaterialAssign requests and checks the replies, Rhino's state (via
// driver.py, which answers commands between Rhino commands) and the re-synced scene.
// Files in RS_MAT_DIR: cmd-N / ack-N for driver commands, client.log, client-done (PASS/FAIL).
var dir = Environment.GetEnvironmentVariable("RS_MAT_DIR") ?? Path.Combine(Path.GetTempPath(), "rhinoscape-materials");
Directory.CreateDirectory(dir);
var logPath = Path.Combine(dir, "client.log");
void Log(string s)
{
    var line = $"{DateTime.Now:HH:mm:ss.fff} {s}";
    Console.WriteLine(line);
    lock (logPath) File.AppendAllText(logPath, line + Environment.NewLine);
}

string? pipe = null;
for (int i = 0; i < args.Length - 1; i++) if (args[i] == "--pipe") pipe = args[i + 1];
if (pipe == null) { Log("usage: --pipe <name>"); return 2; }

int failures = 0, warnings = 0, cmdIndex = 0;
void Check(bool ok, string what) { Log((ok ? "PASS " : "FAIL ") + what); if (!ok) failures++; }
void Warn(string what) { Log("WARN " + what); warnings++; }

string Rhino(string cmd, int seconds = 30)
{
    int n = cmdIndex++;
    var path = Path.Combine(dir, $"cmd-{n}");
    File.WriteAllText(path + ".tmp", cmd);
    File.Move(path + ".tmp", path);
    if (cmd == "quit") return "";
    var ack = Path.Combine(dir, $"ack-{n}");
    var end = DateTime.UtcNow.AddSeconds(seconds);
    while (DateTime.UtcNow < end)
    {
        try { if (File.Exists(ack)) { var r = File.ReadAllText(ack).Trim(); Log($"rhino: {cmd} -> {r}"); return r; } }
        catch (IOException) { }
        Thread.Sleep(50);
    }
    throw new TimeoutException($"Rhino did not run '{cmd}' (is driver.py running?)");
}

var catalog = MaterialCatalog.Load(Path.Combine(AppContext.BaseDirectory, "Materials"));
Log($"material client started, pipe {pipe}, catalogue {catalog.Digest[..12]} with {catalog.Materials.Count} materials");

var model = new SceneModel();
var lastCommit = DateTime.UtcNow;
var client = new SceneClient(pipe, new LockedSink(model, () => lastCommit = DateTime.UtcNow), new SceneClientOptions { AppVersion = "materials", Log = s => Log("client: " + s) });
var results = new BlockingCollection<MaterialAssignResult>();
uint selectionCount = uint.MaxValue;
client.MaterialAssignCompleted += (_, r) => results.Add(r);
client.SelectionCountReceived += (_, c) => Volatile.Write(ref selectionCount, c.Count);
client.Start();

try
{
    Wait(() => model.CommitCount > 0 && client.Session != null, 60, "first snapshot");
    Wait(() => Volatile.Read(ref selectionCount) != uint.MaxValue, 10, "selection count at session start");
    var session = client.Session!.SessionId;
    lock (model) Log($"scene: {model.Instances.Count} instances, {model.Layers.Count} layers, {model.Materials.Count} materials");
    uint nextId = 1;

    MaterialAssignResult Assign(string key, MaterialTargetKind target, Action<MaterialAssign>? fill = null, string? digest = null)
    {
        var req = new MaterialAssign { RequestId = nextId++, SessionId = session, CatalogDigest = digest ?? catalog.Digest, MaterialKey = key, Target = target };
        fill?.Invoke(req);
        if (!client.SendMaterialAssign(req)) throw new InvalidOperationException("send failed: session ended");
        if (!results.TryTake(out var r, TimeSpan.FromSeconds(20))) throw new TimeoutException($"no answer to request {req.RequestId}");
        Log($"assign {key} -> {target}: {r.Status} '{r.MaterialName}' x{r.ObjectCount}: {r.Message}");
        if (r.RequestId != req.RequestId) { Check(false, $"answer for request {r.RequestId}, expected {req.RequestId}"); }
        Settle();
        return r;
    }

    void Settle()
    {
        // The undo command is queued on Rhino's UI thread. The previous commit
        // may already be old by the time the command is acknowledged.
        var start = DateTime.UtcNow;
        while (DateTime.UtcNow - start < TimeSpan.FromSeconds(10))
        {
            lock (model)
                if (DateTime.UtcNow - (lastCommit > start ? lastCommit : start) >= TimeSpan.FromMilliseconds(800))
                    break;
            Thread.Sleep(50);
        }
    }

    // 1. Requests the plugin must refuse without touching the model.
    Rhino("deselect");
    Wait(() => Volatile.Read(ref selectionCount) == 0, 10, "selection count 0");
    var countBefore = Rhino("material-count");
    Check(Assign("oak", MaterialTargetKind.Selection).Status == MaterialAssignStatus.NothingSelected, "nothing selected is refused");
    Check(Assign("unobtainium", MaterialTargetKind.Selection).Status == MaterialAssignStatus.UnknownMaterial, "unknown material is refused");
    Check(Assign("oak", MaterialTargetKind.Selection, digest: new string('0', 64)).Status == MaterialAssignStatus.CatalogMismatch, "other catalogue is refused");
    Check(Rhino("material-count") == countBefore, "refusals add no material");

    // 2. Selection: two objects, reuse on a second drop, then undo both.
    var ids = Rhino("select 2").Split(' ', StringSplitOptions.RemoveEmptyEntries);
    if (ids.Length == 0) { Warn("no selectable objects in this model; skipping the selection checks"); }
    else
    {
        Wait(() => Volatile.Read(ref selectionCount) == (uint)ids.Length, 10, $"selection count {ids.Length}");
        Check(true, $"selection count {ids.Length} reached the app");
        var before = ids.Select(id => Rhino("material-of " + id)).ToList();
        var r = Assign("oak", MaterialTargetKind.Selection);
        Check(r.Status == MaterialAssignStatus.Applied && r.ObjectCount == ids.Length, "selection assignment applied");
        foreach (var id in ids) Check(Rhino("material-of " + id) == "MaterialFromObject|" + r.MaterialName, $"{id} uses {r.MaterialName}");
        var countAfter = Rhino("material-count");
        Check(int.Parse(countAfter) - int.Parse(countBefore) is 0 or 1, $"at most one material added ({countBefore} -> {countAfter})");
        Check(Assign("oak", MaterialTargetKind.Selection).Status == MaterialAssignStatus.Applied && Rhino("material-count") == countAfter, "second drop reuses the material");
        lock (model) Check(model.Materials.Values.Any(m => m.Name == r.MaterialName), "the synced scene has the material");
        Rhino("undo"); Rhino("undo");
        Settle();
        Check(ids.Select(id => Rhino("material-of " + id)).SequenceEqual(before), "two undos restore the objects' materials");
        Rhino("deselect");
    }

    // 3. Layer target, including a stale path.
    LayerUpsert? layer;
    lock (model)
    {
        var used = model.Instances.Values.Select(i => i.LayerId).ToHashSet();
        layer = model.Layers.Values.Where(l => used.Contains(l.LayerId) && l.Visible).OrderBy(l => l.FullPath).FirstOrDefault();
    }
    if (layer == null) Warn("no layer with geometry; skipping the layer checks");
    else
    {
        var beforeLayer = Rhino("layer-material " + layer.FullPath);
        foreach (var candidate in LayerNames())
        {
            if (Rhino("lock-layer " + candidate.FullPath) != "ok") continue;
            var count = Rhino("material-count");
            var refused = Assign("brushed-steel", MaterialTargetKind.Layer,
                q => { q.LayerId = candidate.LayerId; q.LayerPath = candidate.FullPath; });
            Check(refused.Status == MaterialAssignStatus.Locked, "locked layer is refused");
            Check(Rhino("material-count") == count, "refusal creates no material");
            Check(Rhino("unlock-layer " + candidate.FullPath) == "ok", "unlocked the test layer");
            break;
        }
        LayerUpsert[] LayerNames() { lock (model) return model.Layers.Values.Where(l => l.Visible).ToArray(); }
        Check(Assign("brushed-steel", MaterialTargetKind.Layer, q => { q.LayerId = layer.LayerId; q.LayerPath = layer.FullPath + "-stale"; }).Status == MaterialAssignStatus.UnknownLayer, "stale layer path is refused");
        Check(Assign("brushed-steel", MaterialTargetKind.Layer, q => { q.LayerId = 999_999; q.LayerPath = layer.FullPath; }).Status == MaterialAssignStatus.UnknownLayer, "unknown layer id is refused");
        var r = Assign("brushed-steel", MaterialTargetKind.Layer, q => { q.LayerId = layer.LayerId; q.LayerPath = layer.FullPath; });
        Check(r.Status == MaterialAssignStatus.Applied, $"layer '{layer.FullPath}' assignment applied ({r.ObjectCount} objects use it)");
        Check(Rhino("layer-material " + layer.FullPath) == r.MaterialName, "the layer has the material");
        Rhino("undo");
        Settle();
        Check(Rhino("layer-material " + layer.FullPath) == beforeLayer, "undo restores the layer material");
    }

    // 4. Viewport drop: a ray through the centre of a visible triangle, then a ray that misses.
    var aim = AimAtNearest(model);
    if (aim == null) Warn("no camera or geometry to aim at; skipping the drop checks");
    else
    {
        var (origin, direction, expected) = aim.Value;
        Dictionary<ulong, uint> materialsBefore;
        lock (model) materialsBefore = model.Instances.ToDictionary(kv => kv.Key, kv => kv.Value.MaterialId);
        var r = Assign("brass", MaterialTargetKind.Ray, q => { q.RayOrigin = origin; q.RayDirection = direction; });
        Check(r.Status == MaterialAssignStatus.Applied && r.ObjectCount == 1, "drop on the image applies to one object");
        List<InstanceUpsert> changed;
        lock (model) changed = model.Instances.Values.Where(i => materialsBefore.TryGetValue(i.InstanceId, out var m) && m != i.MaterialId).ToList();
        if (changed.Count == 0) Warn("no instance changed material (a block whose content has its own materials?)");
        Check(changed.All(i => i.ObjectIndex == expected.ObjectIndex), $"only the hit object changed ({changed.Count} instances, object {expected.ObjectIndex})");
        Rhino("undo");
        Settle();
        lock (model) Check(model.Instances.Values.All(i => !materialsBefore.TryGetValue(i.InstanceId, out var m) || m == i.MaterialId), "undo restores the dropped-on object");

        Vector3d far;
        lock (model) far = FarCorner(model);
        Check(Assign("brass", MaterialTargetKind.Ray, q => { q.RayOrigin = far; q.RayDirection = new Vector3d(1, 1, 1); }).Status == MaterialAssignStatus.NothingHit, "a drop that misses changes nothing");
    }
    Check(client.Session?.SessionId == session, "one session throughout");
}
catch (Exception e)
{
    Log("FAIL " + e);
    failures++;
}

var summary = failures == 0 ? "PASS" : $"FAIL {failures}";
Log($"done: {summary}, {warnings} warning(s)");
File.WriteAllText(Path.Combine(dir, "client-done"), summary);
try { Rhino("quit"); } catch (Exception) { }
await client.StopAsync("materials check done");
return failures == 0 ? 0 : 1;

void Wait(Func<bool> condition, int seconds, string what)
{
    var end = DateTime.UtcNow.AddSeconds(seconds);
    while (!Locked(condition))
    {
        if (DateTime.UtcNow > end) throw new TimeoutException("timed out waiting for " + what);
        Thread.Sleep(20);
    }
}

bool Locked(Func<bool> f) { lock (model) return f(); }

// Ray from the camera eye through the centre of the triangle nearest to the eye along that ray.
static (Vector3d Origin, Vector3d Direction, InstanceUpsert Hit)? AimAtNearest(SceneModel model)
{
    lock (model)
    {
        if (model.Camera is not { } cam) return null;
        var eye = cam.Eye;
        var forward = Sub(cam.Target, eye);
        foreach (var inst in model.Instances.Values.OrderBy(i => i.InstanceId))
        {
            if (!model.Meshes.TryGetValue(inst.MeshId, out var mesh) || mesh.Indices.Length < 3) continue;
            var c = Centroid(inst.Transform, mesh, 0);
            var dir = Sub(c, eye);
            if (Dot(dir, forward) <= 0) continue;  // behind the camera
            Vector3d origin = eye;
            if (cam.Projection == Projection.Parallel) { dir = forward; origin = Sub(c, Scale(forward, 1e4 / Len(forward))); }
            var hit = Nearest(model, origin, dir);
            if (hit != null) return (origin, dir, hit);
        }
        return null;
    }
}

static InstanceUpsert? Nearest(SceneModel model, Vector3d o, Vector3d d)
{
    InstanceUpsert? best = null;
    double bestT = double.PositiveInfinity;
    foreach (var inst in model.Instances.Values)
    {
        if (!inst.Visible || !model.Meshes.TryGetValue(inst.MeshId, out var mesh)) continue;
        for (int k = 0; k + 2 < mesh.Indices.Length; k += 3)
        {
            var a = Point(inst.Transform, mesh, mesh.Indices[k]);
            var b = Point(inst.Transform, mesh, mesh.Indices[k + 1]);
            var c = Point(inst.Transform, mesh, mesh.Indices[k + 2]);
            var t = Triangle(o, d, a, b, c);
            if (t is { } v && v < bestT) { bestT = v; best = inst; }
        }
    }
    return best;
}

static Vector3d FarCorner(SceneModel model)
{
    double m = 0;
    foreach (var inst in model.Instances.Values)
        if (model.Meshes.TryGetValue(inst.MeshId, out var mesh))
            for (int v = 0; v < mesh.Positions.Length / 3; v++)
            {
                var p = Point(inst.Transform, mesh, (uint)v);
                m = Math.Max(m, Math.Max(Math.Abs(p.X), Math.Max(Math.Abs(p.Y), Math.Abs(p.Z))));
            }
    var f = m + 1000;
    return new Vector3d(f, f, f);
}

static Vector3d Centroid(double[] t, MeshData mesh, int tri)
{
    var a = Point(t, mesh, mesh.Indices[tri * 3]);
    var b = Point(t, mesh, mesh.Indices[tri * 3 + 1]);
    var c = Point(t, mesh, mesh.Indices[tri * 3 + 2]);
    return new Vector3d((a.X + b.X + c.X) / 3, (a.Y + b.Y + c.Y) / 3, (a.Z + b.Z + c.Z) / 3);
}

static Vector3d Point(double[] t, MeshData mesh, uint i)
{
    double x = mesh.Positions[i * 3], y = mesh.Positions[i * 3 + 1], z = mesh.Positions[i * 3 + 2];
    return new Vector3d(t[0] * x + t[1] * y + t[2] * z + t[3], t[4] * x + t[5] * y + t[6] * z + t[7], t[8] * x + t[9] * y + t[10] * z + t[11]);
}

static double? Triangle(Vector3d o, Vector3d d, Vector3d a, Vector3d b, Vector3d c)
{
    var e1 = Sub(b, a); var e2 = Sub(c, a);
    var p = Cross(d, e2);
    var det = Dot(e1, p);
    if (Math.Abs(det) < 1e-15) return null;
    var inv = 1 / det;
    var s = Sub(o, a);
    var u = Dot(s, p) * inv;
    if (u < 0 || u > 1) return null;
    var q = Cross(s, e1);
    var v = Dot(d, q) * inv;
    if (v < 0 || u + v > 1) return null;
    var t = Dot(e2, q) * inv;
    return t > 1e-9 ? t : null;
}

static Vector3d Sub(Vector3d a, Vector3d b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
static Vector3d Scale(Vector3d a, double s) => new(a.X * s, a.Y * s, a.Z * s);
static double Dot(Vector3d a, Vector3d b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;
static double Len(Vector3d a) => Math.Sqrt(Dot(a, a));
static Vector3d Cross(Vector3d a, Vector3d b) => new(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);

/// <summary>SceneModel behind its own lock (the pipe thread writes, the test reads).</summary>
sealed class LockedSink(SceneModel model, Action committed) : ISceneSink
{
    public void Clear() { lock (model) model.Clear(); }
    public void SetMesh(ulong id, MeshData m) { lock (model) model.SetMesh(id, m); }
    public void RemoveMesh(ulong id) { lock (model) model.RemoveMesh(id); }
    public void SetInstance(InstanceUpsert i) { lock (model) model.SetInstance(i); }
    public void RemoveInstance(ulong id) { lock (model) model.RemoveInstance(id); }
    public void SetMaterial(MaterialUpsert m) { lock (model) model.SetMaterial(m); }
    public void RemoveMaterial(uint id) { lock (model) model.RemoveMaterial(id); }
    public void SetLayer(LayerUpsert l) { lock (model) model.SetLayer(l); }
    public void RemoveLayer(uint id) { lock (model) model.RemoveLayer(id); }
    public void SetCamera(CameraMessage c) { lock (model) model.SetCamera(c); }
    public void SetEnvironment(EnvironmentMessage e) { lock (model) model.SetEnvironment(e); }
    public void Commit(ulong r) { lock (model) { model.Commit(r); committed(); } }
}
