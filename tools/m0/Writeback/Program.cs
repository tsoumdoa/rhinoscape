// Separate test client. Never shipped or loaded by the interactive app.
using Rhinoscape.Protocol;
using System.Collections.Concurrent;

string? root = Environment.GetEnvironmentVariable("RS_PROBE_DIR");
if (args is not ["--pipe", var pipe] || root == null ||
    !Path.GetFileName(root).StartsWith("rs-check-", StringComparison.Ordinal) ||
    !File.Exists(Path.Combine(root, "probe.py"))) return 2;

string PathInRun(string file) => Path.Combine(root, file);
void Log(string text) => File.AppendAllText(PathInRun("client.log"), text + Environment.NewLine);
try
{
    using var messages = new BlockingCollection<Message>();
    var scene = new SceneModel();
    using var c = new SceneClient(pipe, scene, new SceneClientOptions { Log = Log });
    var oak = new TaskCompletionSource<MaterialUpsert>(TaskCreationOptions.RunContinuationsAsynchronously);
    c.Committed += (_, _) =>
    {
        Log("Scene " + string.Join(", ", scene.Instances.Values.Select(i => $"instance material #{i.MaterialId}")) +
            " materials " + string.Join(", ", scene.Materials.Select(kv => $"#{kv.Key} {kv.Value.Name} ({kv.Value.Textures.Count} maps)")));
        foreach (var instance in scene.Instances.Values)
            if (scene.Materials.TryGetValue(instance.MaterialId, out var material) &&
                (material.Name?.Contains("Oak", StringComparison.OrdinalIgnoreCase) == true || material.Textures.Count > 0))
                oak.TrySetResult(material);
    };
    c.ViewSettingsReceived += (_, m) => messages.Add(m);
    c.MaterialAssignCompleted += (_, m) => messages.Add(m);
    c.SelectionCountReceived += (_, m) => messages.Add(m);
    c.Start();
    T Read<T>(Func<T, bool> match) where T : Message
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < deadline && messages.TryTake(out var msg, 20000))
        {
            Log(msg.ToString()!);
            if (msg is T typed && match(typed)) return typed;
        }
        throw new TimeoutException(typeof(T).Name);
    }
    const string view = "Probe";
    var list = Read<NamedViewList>(m => m.Views.Any(v => v.Name == view));
    var session = c.Session ?? throw new Exception("Disconnected");
    var phase = File.ReadAllText(PathInRun("phase")).Trim();
    if (phase is not ("setup" or "reopen") ||
        !string.Equals(session.DocumentName, Path.GetFileName(root) + "-" + phase + ".3dm",
            StringComparison.OrdinalIgnoreCase)) throw new Exception("Unexpected document " + session.DocumentName);
    void Send(Message message)
    {
        if (!c.SendViewSettings(session.SessionId, message)) throw new Exception("Lost view session");
    }
    if (phase == "setup")
    {
        Send(new ViewSettingsSave { RequestId = 1, ViewName = view, Settings = new ViewSettings
        {
            Mode = "Paper", Lighting = "preset", PresetId = "overcast-soft", ExposureEv = 1.25,
            TimeOfDay = 12, MaxSamples = 32,
        }});
        if (Read<ViewSettingsResult>(m => m.RequestId == 1).Status != ViewSettingsStatus.Saved)
            throw new Exception("Save failed");
        var catalog = MaterialCatalog.Load(Path.Combine(AppContext.BaseDirectory, "Materials"));
        if (!c.SendMaterialAssign(new MaterialAssign
        {
            SessionId = session.SessionId, RequestId = 2, CatalogDigest = catalog.Digest,
            MaterialKey = "oak", Target = MaterialTargetKind.Selection,
        })) throw new Exception("Lost material session");
        var result = Read<MaterialAssignResult>(m => m.RequestId == 2);
        if (result.Status != MaterialAssignStatus.Applied || result.ObjectCount != 1)
            throw new Exception("Assignment failed: " + result.Message);
    }
    else
    {
        if (!list.Views.Any(v => v.Name == view && v.HasSettings)) throw new Exception("Lost view data");
        var auto = Read<ViewSettingsApply>(m => m.Reason == ViewSettingsReason.SessionStart);
        if (auto.Settings.Mode != "Paper" || auto.Settings.ExposureEv != 1.25) throw new Exception("Wrong auto recall");
    }
    var material = await oak.Task.WaitAsync(TimeSpan.FromSeconds(20));
    foreach (var t in material.Textures)
        Log($"{t.Slot} {Path.GetFileName(t.Path)} amount={t.Amount} projection={t.Projection} transform={string.Join(',', t.Transform ?? [])}");
    foreach (var slot in new[] { TextureSlot.BaseColor, TextureSlot.Roughness, TextureSlot.Normal })
    {
        var t = material.TextureFor(slot);
        if (t == null || t.Amount <= 0 || !File.Exists(t.Path) || t.Projection != TextureProjection.WorldBox)
            throw new Exception($"Missing or incorrectly mapped oak {slot}");
        if (t.Transform == null || Math.Abs(t.Transform[0] - 1 / 1.83) > .0001 ||
            Math.Abs(t.Transform[5] - 1 / 1.83) > .0001)
            throw new Exception("Oak must repeat every 1.83 metres in both directions");
    }
    Send(new ViewSettingsRequest { RequestId = 3, ViewName = view });
    var recalled = Read<ViewSettingsApply>(m => m.RequestId == 3);
    if (recalled.Settings.Mode != "Paper" || recalled.Settings.ExposureEv != 1.25)
        throw new Exception("Wrong recall");
    if (phase == "reopen")
    {
        Send(new ViewSettingsSave { RequestId = 4, Remove = true, ViewName = view });
        if (Read<ViewSettingsResult>(m => m.RequestId == 4).Status != ViewSettingsStatus.Removed)
            throw new Exception("Forget failed");
    }
    File.WriteAllText(PathInRun(phase + ".ok"), "ok");
    return 0;
}
catch (Exception e)
{
    File.WriteAllText(PathInRun("error"), e.ToString());
    return 1;
}
