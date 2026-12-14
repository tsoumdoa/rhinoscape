using System.Buffers.Binary;
using Rhinoscape.App.Look;
using Rhinoscape.App.Scene;
using P = Rhinoscape.Protocol;

namespace Rhinoscape.App.Tests;

public class SceneFileTests
{
    private static SceneSnapshot Sample()
    {
        var lights = new[]
        {
            new P.DocumentLight(P.LampKind.Spot, new P.Color3(1f, 0.8f, 0.6f), new P.Vector3d(1, 2, 3), new P.Vector3d(0, 0, -1),
                new P.Vector3d(0.5, 0, 0), new P.Vector3d(0, 0.25, 0), 120f, 0.7f, 0.2f, true),
            new P.DocumentLight(P.LampKind.Rectangle, new P.Color3(0.2f, 0.3f, 0.4f), new P.Vector3d(-1, 0, 2.5), new P.Vector3d(0, 1, 0),
                new P.Vector3d(1, 0, 0), new P.Vector3d(0, 0, 0.5), 40f, 0f, 0f, false),
        };
        var environment = new EnvironmentData(EnvironmentKind.SunSky, new Rgb(0.6f, 0.7f, 0.9f), 1.25f,
            new Vec3(0.6, 0, 0.8), 3f, 0.6f, "C:/sky/clouds.hdr", 45f, GroundShadowCatcher: true, GroundMode: 2,
            GroundElevation: -0.25, Lights: lights);
        var camera = new CameraData(new Vec3(14.5, -22, 8.8), new Vec3(0, -0.4, 1.3), Vec3.UnitZ, Projection.Perspective,
            36.5, 0, 0.01, 0.15, 0.001, 1500);
        var plain = new MaterialData(Rgb.Gray(0.5f), Name: "Plaster");
        var rich = new MaterialData(new Rgb(0.8f, 0.4f, 0.2f), 0.1f, 0.35f, 0.6f, 0.2f, 1.45f, 0.9f, new Rgb(1f, 0.5f, 0f), 2f,
            ThinWalled: true, BaseColorTexture: "C:/tex/wood.png", Name: "Wood", SpecularTint: 0.1f, Anisotropic: 0.2f,
            AnisotropicRotation: 0.3f, Sheen: 0.4f, SheenTint: 0.5f, Clearcoat: 0.6f, ClearcoatRoughness: 0.7f, Subsurface: 0.05f,
            SubsurfaceColor: new Rgb(0.9f, 0.3f, 0.3f), SubsurfaceRadius: 0.01f, DisplacementScale: 0.02f,
            DisplacementMidlevel: 0.5f, DisplacementMethod: 1,
            Textures:
            [
                new TextureData(2, "C:/tex/rough.png", 0.75f, 1, 1, [1, 0, 0, 0.5f, 0, 2, 0, 0, 0, 0, 1, 0], 0.3f),
                new TextureData(8, "C:/tex/bump.png", 0.2f, 16),
            ]);
        var withAll = new MeshData([0, 0, 0, 1, 0, 0, 0, 1, 0], [0, 1, 2], [0, 0, 1, 0, 0, 1, 0, 0, 1], [0, 0, 1, 0, 0, 1]);
        var bare = new MeshData([0, 0, 0, 1, 0, 0, 1, 1, 0, 0, 1, 0], [0, 1, 2, 0, 2, 3]);
        var uvsOnly = new MeshData([0, 0, 0, 2, 0, 0, 0, 2, 0], [0, 1, 2], Uvs: [0, 0, 1, 0, 0, 1]);
        return new SceneSnapshot(camera, 16.0 / 9, environment,
            [(1u, new LayerData(Rgb.FromSrgb8(200, 200, 196), FullPath: "Site::Ground")),
             (2u, new LayerData(Rgb.Gray(0.3f), Visible: false, FullPath: "Tategu::Glass", Ghost: true)),
             (3u, new LayerData(Rgb.Gray(0.6f)))],
            [(1u, plain), (7u, rich)],
            [(10ul, withAll), (11ul, bare), (12ul, uvsOnly)],
            [(100ul, new InstanceData(10, Transforms.ScaleTranslate(2, 2, 2, 1, 2, 3), 7, 1, 0)),
             (101ul, new InstanceData(11, Transforms.RotateZScaleTranslate(0.5, 1, -1, 0, 0), 1, 2, 1, Visible: false, CastShadows: false)),
             (102ul, new InstanceData(12, Transforms.Identity(), 1, 3, 2))]);
    }

    private static byte[] Bytes(SceneSnapshot scene)
    {
        using var stream = new MemoryStream();
        SceneFile.Write(stream, scene);
        return stream.ToArray();
    }

    private static SceneSnapshot ReadBytes(byte[] bytes) => SceneFile.Read(new MemoryStream(bytes));

    [Fact]
    public void Round_trip_keeps_every_record()
    {
        var original = Sample();
        var bytes = Bytes(original);
        var read = ReadBytes(bytes);

        Assert.Equal(original.Camera, read.Camera);
        Assert.Equal(16.0 / 9, read.FrustumAspect);

        var e = read.Environment!;
        var o = original.Environment!;
        Assert.Equal((o.Kind, o.SkyColor, o.Strength, o.SunStrength, o.SunAngleDeg, o.HdriPath, o.HdriRotationDeg),
                     (e.Kind, e.SkyColor, e.Strength, e.SunStrength, e.SunAngleDeg, e.HdriPath, e.HdriRotationDeg));
        Assert.Equal((o.GroundShadowCatcher, o.GroundMode, o.GroundElevation), (e.GroundShadowCatcher, e.GroundMode, e.GroundElevation));
        Assert.Equal(o.SunDirection.Normalized(), e.SunDirection); // as the core receives it
        Assert.Equal(o.Lights, e.Lights);

        // Layers carry the flags the core received: glass by path, ghost by override.
        Assert.Equal([1u, 2u, 3u], read.Layers.Select(l => l.Id));
        Assert.Equal(0u, read.Layers[0].Layer.Flags);
        Assert.Equal(3u, read.Layers[1].Layer.Flags);
        Assert.True(read.Layers[1].Layer.Ghost);
        Assert.False(read.Layers[1].Layer.Visible);
        Assert.Equal("Site::Ground", read.Layers[0].Layer.FullPath);
        Assert.Null(read.Layers[2].Layer.FullPath);
        foreach (var ((_, before), (_, after)) in original.Layers.Zip(read.Layers))
            Assert.Equal(CoreSceneSink.ToNative(before).flags, CoreSceneSink.ToNative(after).flags);

        // Materials: the base-colour image becomes a slot-0 texture.
        var plain = read.Materials[0].Material;
        Assert.Equal(original.Materials[0].Material, plain);
        var rich = read.Materials[1].Material;
        var expected = original.Materials[1].Material;
        Assert.Null(rich.BaseColorTexture);
        Assert.Equal(expected with { BaseColorTexture = null, Textures = null }, rich with { Textures = null });
        Assert.Equal(3, rich.Textures!.Count);
        Assert.Equal(new TextureData(0, "C:/tex/wood.png"), rich.Textures[0]);
        Assert.Equal(expected.Textures![0] with { Transform = null }, rich.Textures[1] with { Transform = null });
        Assert.Equal(expected.Textures[0].Transform, rich.Textures[1].Transform);
        Assert.Equal(expected.Textures[1], rich.Textures[2]); // zero transform reads as identity (null)

        Assert.Equal(original.Meshes.Select(m => m.Id), read.Meshes.Select(m => m.Id));
        foreach (var ((_, a), (_, b)) in original.Meshes.Zip(read.Meshes))
        {
            Assert.Equal(a.Positions, b.Positions);
            Assert.Equal(a.Indices, b.Indices);
            Assert.Equal(a.Normals, b.Normals);
            Assert.Equal(a.Uvs, b.Uvs);
        }

        Assert.Equal(original.Instances.Select(i => i.Id), read.Instances.Select(i => i.Id));
        foreach (var ((_, a), (_, b)) in original.Instances.Zip(read.Instances))
        {
            Assert.Equal(a.Transform, b.Transform);
            Assert.Equal(a with { Transform = b.Transform }, b);
        }

        // Writing what was read gives the same bytes.
        Assert.Equal(bytes, Bytes(read));
    }

    [Fact]
    public void Header_and_empty_scene_follow_the_spec()
    {
        var bytes = Bytes(new SceneSnapshot(null, 0, null, [], [], [], []));
        Assert.Equal("RSSCENE\0"u8.ToArray(), bytes[..8]);
        Assert.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(8)));
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(12)));
        Assert.Equal(16 + 2 * 4 + 4 * 4, bytes.Length); // camera/env absent, four empty counts
        var read = ReadBytes(bytes);
        Assert.Null(read.Camera);
        Assert.Null(read.Environment);
        Assert.Empty(read.Instances);
    }

    [Fact]
    public void Truncated_file_is_rejected()
    {
        var bytes = Bytes(Sample());
        foreach (int length in new[] { 0, 7, 12, 20, 100, bytes.Length / 2, bytes.Length - 1 })
            Assert.Throws<InvalidDataException>(() => ReadBytes(bytes[..length]));
    }

    [Fact]
    public void Other_versions_and_files_are_rejected()
    {
        var bytes = Bytes(Sample());
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(8), 2);
        var ex = Assert.Throws<InvalidDataException>(() => ReadBytes(bytes));
        Assert.Contains("version 2", ex.Message);

        var other = Bytes(Sample());
        other[0] = (byte)'X';
        Assert.Throws<InvalidDataException>(() => ReadBytes(other));
    }

    [Fact]
    public void Atomic_write_replaces_the_file()
    {
        var dir = Directory.CreateTempSubdirectory("rsscene-test-").FullName;
        try
        {
            var path = Path.Combine(dir, "a.rsscene");
            SceneFile.WriteAtomic(path, new SceneSnapshot(null, 0, null, [], [], [], []));
            SceneFile.WriteAtomic(path, Sample());
            Assert.Equal(3, SceneFile.Read(path).Instances.Count);
            Assert.Single(Directory.GetFiles(dir)); // no temp file left behind
        }
        finally { Directory.Delete(dir, true); }
    }

    private sealed class FailingSink : ISceneSink
    {
        public bool Fail;
        public void Clear() { }
        public void UpsertMesh(ulong meshId, MeshData mesh) { }
        public void RemoveMesh(ulong meshId) { }
        public void UpsertInstance(ulong instanceId, InstanceData instance) { }
        public void RemoveInstance(ulong instanceId) { }
        public void UpsertMaterial(uint materialId, MaterialData material) { }
        public void UpsertLayer(uint layerId, LayerData layer) { }
        public void SetCamera(CameraData camera) { }
        public void SetEnvironment(EnvironmentData environment) { }
        public void Commit(ulong revision) { if (Fail) throw new InvalidOperationException("rejected"); }
    }

    [Fact]
    public void Recorder_keeps_only_committed_edits_and_replays()
    {
        var inner = new FailingSink();
        var recorder = new SceneRecorder(inner);
        SceneFile.Replay(Sample(), recorder);
        recorder.Commit(1);
        Assert.Equal(3, recorder.Snapshot().Instances.Count);

        recorder.RemoveInstance(100);
        recorder.RemoveMesh(10);
        recorder.Commit(2);
        var after = recorder.Snapshot();
        Assert.Equal([101ul, 102ul], after.Instances.Select(i => i.Id));
        Assert.Equal([11ul, 12ul], after.Meshes.Select(m => m.Id));

        inner.Fail = true;
        recorder.Clear();
        Assert.Throws<InvalidOperationException>(() => recorder.Commit(3));
        Assert.Equal(2, recorder.Snapshot().Instances.Count); // the rejected batch never landed

        inner.Fail = false;
        recorder.Clear();
        recorder.Commit(4);
        Assert.Empty(recorder.Snapshot().Instances);

        var camera = new CameraData(new Vec3(1, 2, 3), default, Vec3.UnitZ);
        var snapshot = recorder.Snapshot(camera, 1.5);
        Assert.Equal(camera, snapshot.Camera);
        Assert.Equal(1.5, snapshot.FrustumAspect);
    }

    [Fact]
    public void Saver_ends_with_the_latest_scene()
    {
        var dir = Directory.CreateTempSubdirectory("rsscene-test-").FullName;
        try
        {
            var saver = new SceneFileSaver(Path.Combine(dir, "live.rsscene"));
            var empty = new SceneSnapshot(null, 0, null, [], [], [], []);
            for (int i = 0; i < 5; i++) saver.Save(empty);
            saver.Save(Sample());
            Assert.True(saver.Flush(TimeSpan.FromSeconds(30)));
            Assert.Equal(3, SceneFile.Read(saver.Path).Instances.Count);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Document_lamps_and_ground_survive_preset_lighting()
    {
        var file = Sample().Environment!;
        var preset = Presets.MorningSun.Environment(9);
        var lit = SceneFile.WithDocumentLighting(preset, file);
        Assert.Equal(preset.SkyColor, lit.SkyColor);
        Assert.Equal(file.Lights, lit.Lights);
        Assert.Equal((2u, -0.25), (lit.GroundMode, lit.GroundElevation));
        Assert.Same(preset, SceneFile.WithDocumentLighting(preset, preset));
    }

    [Fact]
    public void Scene_options_parse_and_validate()
    {
        var o = AppOptions.Parse(["--scene", "a.rsscene", "--smoke", "x.png", "--preset", "golden-hour", "--hour", "16.5",
            "--exposure", "-0.5", "--lighting", "scene", "--save-scene", "b.rsscene"]);
        Assert.Equal("a.rsscene", o.ScenePath);
        Assert.Equal("b.rsscene", o.SaveScenePath);
        Assert.Same(Presets.GoldenHour, o.Preset);
        Assert.Equal(16.5, o.PresetHour);
        Assert.Equal(-0.5, o.ExposureEv);
        Assert.True(o.Lighting.IsScene);
        Assert.Equal(Presets.MorningSun.DefaultHour, AppOptions.Parse(["--preset", "morning-sun"]).PresetHour);

        Assert.Throws<ArgumentException>(() => AppOptions.Parse(["--lighting", "scene"]));
        Assert.Throws<ArgumentException>(() => AppOptions.Parse(["--scene", "a.rsscene", "--demo"]));
        Assert.Throws<ArgumentException>(() => AppOptions.Parse(["--scene", "a.rsscene", "--pipe", "p"]));
        Assert.Throws<ArgumentException>(() => AppOptions.Parse(["--scene", "a.png"]));
        Assert.Throws<ArgumentException>(() => AppOptions.Parse(["--preset", "noon"]));
        Assert.Throws<ArgumentException>(() => AppOptions.Parse(["--hour", "23"]));
        Assert.Throws<ArgumentException>(() => AppOptions.Parse(["--exposure", "9"]));
    }

    [Fact]
    public void Scene_lighting_resolves_to_the_saved_environment()
    {
        var saved = Sample().Environment!;
        var source = LightingSource.ForScene(saved);
        Assert.True(source.IsScene);
        Assert.Same(saved, source.Resolve(Presets.MorningSun, 9, 0));
        Assert.Equal(Presets.MorningSun.Environment(9), LightingSource.Scene.Resolve(Presets.MorningSun, 9, 0));
    }
}
