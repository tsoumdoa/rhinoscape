using Rhinoscape.Protocol;

// Protocol between this client and the Rhino-side scripts (plain files in RS_SMOKE_DIR):
//   rhino-step-N   written by wait.py after edit N was committed; contains the step label
//   client-step-N  written here: "PASS <details>" or "FAIL <details>"; wait.py waits for it
//   client-done    written here at the end with the overall result
var dir = Environment.GetEnvironmentVariable("RS_SMOKE_DIR") ?? Path.Combine(Path.GetTempPath(), "rhinoscape-smoke");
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
Log($"smoke client started, pipe {pipe}");

int failures = 0;
try
{
    var (client, live) = Connect(pipe, Log);
    Log($"initial snapshot: {Describe(live)}; document '{client.Session?.DocumentName}' id {client.Session?.DocumentId} scale {client.Session?.UnitScaleToMetres}");
    CameraMessage? previousCamera = live.Snapshot(m => m.Camera);
    int previousInstances = live.Snapshot(m => m.Instances.Count);

    for (int step = 0; ; step++)
    {
        var label = WaitForFile(Path.Combine(dir, $"rhino-step-{step}"), TimeSpan.FromSeconds(90));
        if (label == null) { Log($"step {step}: Rhino never reached it"); failures++; break; }
        label = label.Trim();
        if (label == "end") { File.WriteAllText(Path.Combine(dir, $"client-step-{step}"), "PASS end"); break; }

        live.WaitQuiet(TimeSpan.FromMilliseconds(1000), TimeSpan.FromSeconds(15));
        var incremental = live.Describe();
        int instances = live.Snapshot(m => m.Instances.Count);
        var camera = live.Snapshot(m => m.Camera);

        // A fresh session: new connection, new snapshot, compared with what deltas produced.
        await client.StopAsync("smoke: compare with a fresh snapshot");
        client.Dispose();
        var (freshClient, fresh) = Connect(pipe, Log);
        bool same;
        string diff;
        lock (live.Model) lock (fresh.Model) same = live.Model.ContentEquals(fresh.Model, out diff);

        string extra = "";
        bool extraOk = true;
        switch (label)
        {
            case "camera":
                extraOk = camera != null && previousCamera != null && !camera.Eye.Equals(previousCamera.Eye);
                extra = $" camera eye {previousCamera?.Eye} -> {camera?.Eye}";
                break;
            case "move":
                extraOk = instances == previousInstances;
                break;
            case "delete":
            case "hide layer":
                extraOk = instances < previousInstances;
                break;
            case "undo":
                extraOk = instances > previousInstances;
                break;
        }
        extra += $" instances {previousInstances} -> {instances}";
        bool ok = same && extraOk;
        if (!ok) failures++;
        var result = $"{(ok ? "PASS" : "FAIL")} {label}: incremental {(same ? "==" : "!=")} fresh snapshot;{extra}; {incremental}" + (same ? "" : $"\n{diff}");
        Log($"step {step} {result}");
        File.WriteAllText(Path.Combine(dir, $"client-step-{step}"), result);

        (client, live) = (freshClient, fresh); // next deltas apply on top of this snapshot
        previousCamera = camera;
        previousInstances = instances;
    }

    // RhinoscapeClose should end the session with Goodbye.
    var goodbye = live.Disconnect.Task;
    if (await Task.WhenAny(goodbye, Task.Delay(TimeSpan.FromSeconds(30))) == goodbye)
    {
        var info = goodbye.Result;
        Log($"disconnected: {info} (clean={info.Clean})");
        if (!info.Clean) failures++;
    }
    else { Log("no Goodbye within 30 s"); failures++; }
    client.Dispose();
}
catch (Exception e)
{
    Log("client failed: " + e);
    failures++;
}

var summary = failures == 0 ? "PASS" : $"FAIL ({failures})";
Log("result: " + summary);
File.WriteAllText(Path.Combine(dir, "client-done"), summary);
return failures == 0 ? 0 : 1;

static (SceneClient, LiveModel) Connect(string pipe, Action<string> log)
{
    var model = new LiveModel();
    var client = new SceneClient(pipe, model, new SceneClientOptions { AppVersion = "smoke", Log = s => log("client: " + s) });
    client.Disconnected += info => model.Disconnect.TrySetResult(info);
    client.Start();
    var end = DateTime.UtcNow.AddSeconds(30);
    while (model.Commits == 0)
    {
        if (DateTime.UtcNow > end) throw new TimeoutException("no snapshot within 30 s");
        Thread.Sleep(20);
    }
    return (client, model);
}

static string? WaitForFile(string path, TimeSpan timeout)
{
    var end = DateTime.UtcNow + timeout;
    while (DateTime.UtcNow < end)
    {
        try { if (File.Exists(path)) return File.ReadAllText(path); } catch (IOException) { }
        Thread.Sleep(50);
    }
    return null;
}

static string Describe(LiveModel m) => m.Describe();

/// <summary>SceneModel behind a lock, with commit timing for quiescence detection.</summary>
sealed class LiveModel : ISceneSink
{
    public readonly SceneModel Model = new();
    public readonly TaskCompletionSource<DisconnectInfo> Disconnect = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private DateTime _lastCommit = DateTime.UtcNow;
    public int Commits;

    public T Snapshot<T>(Func<SceneModel, T> f) { lock (Model) return f(Model); }
    public string Describe() => Snapshot(m => $"r{m.Revision}: {m.Instances.Count} instances, {m.ReferencedMeshIds().Count} meshes, {m.Materials.Count} materials, {m.Layers.Count} layers ({m.Layers.Values.Count(l => !l.Visible)} hidden)");

    public void WaitQuiet(TimeSpan quiet, TimeSpan max)
    {
        var end = DateTime.UtcNow + max;
        while (DateTime.UtcNow < end)
        {
            DateTime last; lock (Model) last = _lastCommit;
            if (DateTime.UtcNow - last >= quiet) return;
            Thread.Sleep(50);
        }
    }

    public void Clear() { lock (Model) Model.Clear(); }
    public void SetMesh(ulong id, MeshData m) { lock (Model) Model.SetMesh(id, m); }
    public void RemoveMesh(ulong id) { lock (Model) Model.RemoveMesh(id); }
    public void SetInstance(InstanceUpsert i) { lock (Model) Model.SetInstance(i); }
    public void RemoveInstance(ulong id) { lock (Model) Model.RemoveInstance(id); }
    public void SetMaterial(MaterialUpsert m) { lock (Model) Model.SetMaterial(m); }
    public void RemoveMaterial(uint id) { lock (Model) Model.RemoveMaterial(id); }
    public void SetLayer(LayerUpsert l) { lock (Model) Model.SetLayer(l); }
    public void RemoveLayer(uint id) { lock (Model) Model.RemoveLayer(id); }
    public void SetCamera(CameraMessage c) { lock (Model) Model.SetCamera(c); }
    public void SetEnvironment(EnvironmentMessage e) { lock (Model) Model.SetEnvironment(e); }
    public void Commit(ulong r) { lock (Model) { Model.Commit(r); _lastCommit = DateTime.UtcNow; Commits++; } }
}
