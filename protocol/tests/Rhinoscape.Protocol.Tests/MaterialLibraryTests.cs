using System.Collections.Concurrent;
using System.Text;
using Rhinoscape.Protocol;

namespace Rhinoscape.Protocol.Tests;

/// <summary>Material library messages 60-62 (design doc F8).</summary>
public class MaterialLibraryCodecTests
{
    /// <summary>One sample per message type; also fed into <see cref="CodecTests.AllMessages"/>.</summary>
    public static IEnumerable<object[]> Samples()
    {
        yield return new object[] { new MaterialAssign
        {
            RequestId = 3, SessionId = Guid.NewGuid(), CatalogDigest = new string('a', 64), MaterialKey = "oak",
            Target = MaterialTargetKind.Ray, RayOrigin = new Vector3d(1, 2, 3), RayDirection = new Vector3d(0, 0.6, -0.8),
        } };
        yield return new object[] { new MaterialAssign
        {
            RequestId = 4, SessionId = Guid.NewGuid(), CatalogDigest = "x", MaterialKey = "board-formed-concrete",
            Target = MaterialTargetKind.Layer, LayerId = 12, LayerPath = "Außen::Fassade",
        } };
        yield return new object[] { new MaterialAssignResult { RequestId = 3, Status = MaterialAssignStatus.Applied, MaterialName = "Oak", ObjectCount = 2, Message = "Applied Oak to 2 objects." } };
        yield return new object[] { new SelectionCount { Count = 17 } };
    }

    [Theory]
    [MemberData(nameof(Samples))]
    public void Material_messages_round_trip(Message original)
    {
        var decoded = MessageCodec.DecodeFrame(MessageCodec.EncodeFrame(original));
        Assert.IsType(original.GetType(), decoded);
        Assert.Equivalent(original, decoded, strict: true);
        Assert.Equal(MessageCodec.EncodeFrame(original), MessageCodec.EncodeFrame(decoded));
    }

    [Fact]
    public void Type_ids_are_60_to_62_and_63_64_are_reserved()
    {
        Assert.Equal(60, (int)MessageType.MaterialAssign);
        Assert.Equal(61, (int)MessageType.MaterialAssignResult);
        Assert.Equal(62, (int)MessageType.SelectionCount);
        Assert.True(MaterialLibraryProtocol.IsMaterialLibrary((MessageType)63));
        Assert.True(MaterialLibraryProtocol.IsMaterialLibrary((MessageType)64));
        Assert.False(MaterialLibraryProtocol.IsMaterialLibrary((MessageType)65));
        Assert.False(MaterialLibraryProtocol.IsMaterialLibrary(MessageType.MeshesReceived));
        // Reserved ids do not decode yet.
        Assert.Throws<ProtocolDecodeException>(() => MessageCodec.DecodePayload((MessageType)63, Array.Empty<byte>(), 0, 0));
        Assert.True(MaterialLibraryProtocol.IsAppToPlugin(new MaterialAssign()));
        Assert.True(MaterialLibraryProtocol.IsPluginToApp(new MaterialAssignResult()));
        Assert.True(MaterialLibraryProtocol.IsPluginToApp(new SelectionCount()));
        Assert.False(MaterialLibraryProtocol.IsPluginToApp(new MaterialAssign()));
    }

    [Fact]
    public void Malformed_payloads_fail_to_decode()
    {
        // Unknown target byte: u32 id + 16 guid + (4+0) digest + (4+3) key = offset 31.
        var assign = MessageCodec.EncodePayload(new MaterialAssign { MaterialKey = "oak" });
        Assert.Equal(0, assign[31]);
        assign[31] = 7;
        Assert.Throws<ProtocolDecodeException>(() => MessageCodec.DecodePayload(MessageType.MaterialAssign, assign, 0, assign.Length));

        // Unknown status byte.
        var result = MessageCodec.EncodePayload(new MaterialAssignResult());
        result[4] = 200;
        Assert.Throws<ProtocolDecodeException>(() => MessageCodec.DecodePayload(MessageType.MaterialAssignResult, result, 0, result.Length));

        // Over-long key.
        var longKey = MessageCodec.EncodePayload(new MaterialAssign { MaterialKey = new string('k', 65) });
        Assert.Throws<ProtocolDecodeException>(() => MessageCodec.DecodePayload(MessageType.MaterialAssign, longKey, 0, longKey.Length));

        // Trailing bytes.
        var count = MessageCodec.EncodePayload(new SelectionCount { Count = 1 }).Concat(new byte[] { 0 }).ToArray();
        Assert.Throws<ProtocolDecodeException>(() => MessageCodec.DecodePayload(MessageType.SelectionCount, count, 0, count.Length));
    }
}

public class MaterialCatalogTests
{
    private const string Digest = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    internal static string Json(string materials) =>
        "{\"format\":\"rhinoscape-material-library\",\"version\":1,\"units\":\"x\",\"materials\":[" + materials + "]}";

    internal static string Material(string key = "oak", string extra = "", string maps = "{\"color\":\"color.jpg\"}",
        string files = "{\"color.jpg\":\"" + Digest + "\",\"swatch.jpg\":\"" + Digest + "\"}", string license = "CC0-1.0") =>
        "{\"key\":\"" + key + "\",\"name\":\"Oak\",\"category\":\"Wood\",\"baseColor\":[0.5,0.4,0.3],\"metallic\":0," +
        "\"roughness\":0.6,\"specular\":0.5,\"opacity\":1,\"ior\":1.5,\"opacityRoughness\":0,\"size\":[1.83,1.83]," +
        "\"maps\":" + maps + ",\"swatch\":\"swatch.jpg\",\"files\":" + files +
        ",\"source\":{\"name\":\"Poly Haven\",\"asset\":\"oak_veneer_01\",\"url\":\"https://polyhaven.com/a/oak_veneer_01\",\"license\":\"" + license + "\"}," +
        "\"notes\":\"n\"" + extra + "}";

    private static MaterialCatalog Parse(string json) => MaterialCatalog.Parse(Encoding.UTF8.GetBytes(json));

    [Fact]
    public void Parses_a_material_and_digests_the_bytes()
    {
        var json = Json(Material());
        var c = Parse(json);
        var m = Assert.Single(c.Materials);
        Assert.Equal("oak", m.Key);
        Assert.Equal(1.83, m.SizeX);
        Assert.Equal("color.jpg", m.ColorMap);
        Assert.Null(m.NormalMap);
        Assert.Same(m, c.Find("oak"));
        Assert.Null(c.Find("walnut"));
        Assert.Equal(MaterialCatalog.Sha256Hex(Encoding.UTF8.GetBytes(json)), c.Digest);
        Assert.Equal(64, c.Digest.Length);
    }

    [Theory]
    [InlineData("\"format\":\"rhinoscape-material-library\",\"version\":1", "\"format\":\"other\",\"version\":1")]
    [InlineData("\"version\":1", "\"version\":2")]
    [InlineData("\"key\":\"oak\"", "\"key\":\"../oak\"")]
    [InlineData("\"key\":\"oak\"", "\"key\":\"Oak\"")]
    [InlineData("\"swatch\":\"swatch.jpg\"", "\"swatch\":\"..\\\\swatch.jpg\"")]
    [InlineData("\"swatch\":\"swatch.jpg\"", "\"swatch\":\"other.jpg\"")]
    [InlineData("\"roughness\":0.6", "\"roughness\":1.6")]
    [InlineData("\"size\":[1.83,1.83]", "\"size\":[0,1.83]")]
    [InlineData("\"baseColor\":[0.5,0.4,0.3]", "\"baseColor\":[0.5,0.4]")]
    [InlineData("\"ior\":1.5", "\"ior\":1.5,\"ior\":1.6")]
    [InlineData("\"name\":\"Oak\"", "\"name\":\"\"")]
    public void Rejects_bad_catalogues(string find, string replace)
    {
        var json = Json(Material());
        Assert.Contains(find, json);
        Assert.Throws<FormatException>(() => Parse(json.Replace(find, replace)));
    }

    [Fact]
    public void Rejects_unlisted_maps_unknown_maps_non_cc0_and_duplicates()
    {
        Assert.Throws<FormatException>(() => Parse(Json(Material(maps: "{\"normal\":\"normal.jpg\"}"))));
        Assert.Throws<FormatException>(() => Parse(Json(Material(maps: "{\"height\":\"color.jpg\"}"))));
        Assert.Throws<FormatException>(() => Parse(Json(Material(files: "{\"color.jpg\":\"ABC\",\"swatch.jpg\":\"" + Digest + "\"}"))));
        Assert.Throws<FormatException>(() => Parse(Json(Material(license: "CC-BY-4.0"))));
        Assert.Throws<FormatException>(() => Parse(Json(Material() + "," + Material())));
        Assert.Throws<FormatException>(() => Parse(Json(Material()) + "x"));
        Assert.Throws<FormatException>(() => MaterialCatalog.Parse(new byte[] { 0xff, 0xfe }));
    }

    [Theory]
    [InlineData("oak", true)]
    [InlineData("board-formed-concrete", true)]
    [InlineData("", false)]
    [InlineData("-oak", false)]
    [InlineData("oak/../x", false)]
    [InlineData("OAK", false)]
    [InlineData("oak.jpg", false)]
    public void Keys_are_restricted(string key, bool ok) => Assert.Equal(ok, MaterialCatalog.IsValidKey(key));

    [Theory]
    [InlineData("color.jpg", true)]
    [InlineData("normal_gl.png", true)]
    [InlineData("..", false)]
    [InlineData("a..b", false)]
    [InlineData(".hidden", false)]
    [InlineData("a/b.jpg", false)]
    [InlineData("a\\b.jpg", false)]
    [InlineData("C:x.jpg", false)]
    public void File_names_are_restricted(string name, bool ok) => Assert.Equal(ok, MaterialCatalog.IsValidFileName(name));

    [Fact]
    public void ResolveFile_only_returns_listed_files_inside_the_material_folder()
    {
        var m = Assert.Single(Parse(Json(Material())).Materials);
        var root = Path.Combine(Path.GetTempPath(), "lib");
        Assert.Equal(Path.Combine(root, "oak", "color.jpg"), MaterialCatalog.ResolveFile(root, m, "color.jpg"));
        Assert.Null(MaterialCatalog.ResolveFile(root, m, "normal.jpg"));   // not listed
        Assert.Null(MaterialCatalog.ResolveFile(root, m, "../oak/color.jpg"));
        Assert.Null(MaterialCatalog.ResolveFile(root, m, null));
    }

    [Fact]
    public void VerifyFile_checks_the_digest()
    {
        var dir = Directory.CreateTempSubdirectory("rs-mat-");
        try
        {
            var path = Path.Combine(dir.FullName, "a.jpg");
            File.WriteAllBytes(path, new byte[] { 1, 2, 3 });
            var good = MaterialCatalog.Sha256Hex(new byte[] { 1, 2, 3 });
            Assert.True(MaterialCatalog.VerifyFile(path, good));
            Assert.False(MaterialCatalog.VerifyFile(path, Digest));
            Assert.False(MaterialCatalog.VerifyFile(path + "x", good));
        }
        finally { dir.Delete(true); }
    }

    /// <summary>The shipped library: parses, ~30 materials, every listed file exists with its digest, sizes are real-world.</summary>
    [Fact]
    public void Shipped_library_is_consistent()
    {
        var root = RepoAssets();
        var c = MaterialCatalog.Load(root);
        Assert.InRange(c.Materials.Count, 28, 40);
        foreach (var m in c.Materials)
        {
            foreach (var (name, digest) in m.Files)
            {
                var path = MaterialCatalog.ResolveFile(root, m, name);
                Assert.NotNull(path);
                Assert.True(MaterialCatalog.VerifyFile(path!, digest), $"{m.Key}/{name} does not match its digest");
            }
            Assert.Equal("CC0-1.0", m.Source.License);
            if (m.ColorMap != null) Assert.False(string.IsNullOrEmpty(m.Source.Url), $"{m.Key}: scanned materials need a source URL");
            Assert.InRange(m.SizeX, 0.1, 5);
            Assert.InRange(m.SizeY, 0.1, 5);
        }
        // Every material folder is in the catalogue (no stray, unlicensed assets).
        foreach (var dir in Directory.GetDirectories(root))
            Assert.NotNull(c.Find(Path.GetFileName(dir)));
        var sources = File.ReadAllText(Path.Combine(root, "SOURCES.txt"));
        foreach (var m in c.Materials.Where(m => m.Source.Url != null))
            Assert.Contains(m.Source.Url!, sources);
    }

    // Located from this source file: test binaries may be built under a private --artifacts-path.
    internal static string RepoAssets([System.Runtime.CompilerServices.CallerFilePath] string source = "")
    {
        for (var d = new DirectoryInfo(Path.GetDirectoryName(source)!); d != null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "rhinoscape.slnx"))) return Path.Combine(d.FullName, "assets", "materials");
        throw new InvalidOperationException("repository root not found");
    }
}

[Collection("pipes")]
public class MaterialLibraryPipeTests
{
    private static readonly PipeConnectionOptions Relaxed = new() { PingInterval = TimeSpan.FromMilliseconds(300), MaxMissedPongs = 3 };

    private sealed class NullSink : ISceneSink
    {
        public volatile int Commits;
        public void Clear() { }
        public void SetMesh(ulong id, MeshData m) { }
        public void RemoveMesh(ulong id) { }
        public void SetInstance(InstanceUpsert i) { }
        public void RemoveInstance(ulong id) { }
        public void SetMaterial(MaterialUpsert m) { }
        public void SetLayer(LayerUpsert l) { }
        public void RemoveMaterial(uint id) { }
        public void RemoveLayer(uint id) { }
        public void SetCamera(CameraMessage c) { }
        public void SetEnvironment(EnvironmentMessage e) { }
        public void Commit(ulong r) => Commits++;
    }

    [Fact]
    public async Task Requests_and_results_are_bound_to_their_session()
    {
        string pipe = $"rhinoscape-test-{Guid.NewGuid():N}";
        using var server = new SceneServer(pipe, b => { }, new SceneServerOptions { DocumentName = "materials.3dm", Connection = Relaxed });
        var atPlugin = new ConcurrentQueue<(Guid, MaterialAssign)>();
        server.MaterialAssignRequested += (id, m) => atPlugin.Enqueue((id, m));
        server.Start();

        using var client = new SceneClient(pipe, new NullSink(), new SceneClientOptions { Connection = Relaxed });
        var results = new ConcurrentQueue<(Guid, MaterialAssignResult)>();
        var counts = new ConcurrentQueue<(Guid, uint)>();
        client.MaterialAssignCompleted += (id, r) => results.Enqueue((id, r));
        client.SelectionCountReceived += (id, c) => counts.Enqueue((id, c.Count));
        var commits = 0;
        client.Committed += (_, _) => Interlocked.Increment(ref commits);
        client.Start();
        Wait.Until(() => Volatile.Read(ref commits) >= 1 && client.Session is not null, what: "first session");
        Guid session = client.Session!.SessionId;

        // app -> plugin, then the plugin answers the session it came from.
        Assert.True(client.SendMaterialAssign(new MaterialAssign { RequestId = 1, SessionId = session, MaterialKey = "oak" }));
        Wait.Until(() => atPlugin.Count == 1, what: "request at plugin");
        Assert.True(atPlugin.TryDequeue(out var req));
        Assert.Equal(session, req.Item1);
        Assert.Equal("oak", req.Item2.MaterialKey);
        Assert.True(server.SendMaterialLibrary(session, new MaterialAssignResult { RequestId = 1, Status = MaterialAssignStatus.Applied, ObjectCount = 1 }));
        Assert.True(server.SendMaterialLibrary(session, new SelectionCount { Count = 4 }));
        Wait.Until(() => results.Count == 1 && counts.Count == 1, what: "result and count at app");
        Assert.True(results.TryDequeue(out var res));
        Assert.Equal((session, 1u), (res.Item1, res.Item2.RequestId));
        Assert.True(counts.TryDequeue(out var cnt));
        Assert.Equal((session, 4u), cnt);

        // A request stamped with another session is never sent by the client...
        Assert.False(client.SendMaterialAssign(new MaterialAssign { RequestId = 2, SessionId = Guid.NewGuid(), MaterialKey = "oak" }));
        // ...and if one arrives anyway the server answers StaleSession without raising the event.
        var foreign = new MaterialAssign { RequestId = 3, SessionId = Guid.NewGuid(), MaterialKey = "oak" };
        var conn = typeof(SceneClient).GetField("_materialLibrary", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(client)!;
        var pc = (PipeConnection)conn.GetType().GetProperty("Connection")!.GetValue(conn)!;
        Assert.True(pc.Send(foreign));
        Wait.Until(() => results.Count == 1, what: "stale reply");
        Assert.True(results.TryDequeue(out var stale));
        Assert.Equal(MaterialAssignStatus.StaleSession, stale.Item2.Status);
        Assert.Equal(3u, stale.Item2.RequestId);
        Assert.True(atPlugin.IsEmpty);

        // Wrong direction is a programming error.
        Assert.Throws<ArgumentException>(() => server.SendMaterialLibrary(session, new MaterialAssign()));

        // Reconnect: the old session id no longer reaches anyone.
        client.DropConnection("test");
        Wait.Until(() => client.Session is { } s && s.SessionId != session && server.SessionId == s.SessionId, what: "second session");
        Assert.False(server.SendMaterialLibrary(session, new SelectionCount()));
        Assert.False(client.SendMaterialAssign(new MaterialAssign { RequestId = 4, SessionId = session, MaterialKey = "oak" }));

        await client.StopAsync();
        await server.StopAsync("done");
    }
}
