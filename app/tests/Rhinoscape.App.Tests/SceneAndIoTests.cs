using System.Buffers.Binary;
using System.IO.Compression;
using Rhinoscape.App.Interop;
using Rhinoscape.App.Rendering;
using Rhinoscape.App.Scene;

namespace Rhinoscape.App.Tests;

public class SceneAndIoTests
{
    [Fact]
    public void Box_and_icosphere_are_well_formed()
    {
        var box = MeshFactory.Box();
        Assert.Equal(24, box.VertexCount);
        Assert.Equal(12, box.TriangleCount);
        Assert.All(box.Indices, i => Assert.True(i < box.VertexCount));

        var sphere = MeshFactory.Icosphere(2);
        Assert.Equal(162, sphere.VertexCount);
        Assert.Equal(320, sphere.TriangleCount);
        Assert.All(sphere.Indices, i => Assert.True(i < sphere.VertexCount));
        Assert.Equal(sphere.Positions.Length, sphere.Normals!.Length);
    }

    [Fact]
    public void Box_faces_wind_outwards()
    {
        var m = MeshFactory.Box();
        for (int t = 0; t < m.TriangleCount; t++)
        {
            var (a, b, c) = (V(m, m.Indices[t * 3]), V(m, m.Indices[t * 3 + 1]), V(m, m.Indices[t * 3 + 2]));
            var n = Vec3.Cross(b - a, c - a);
            var centre = (a + b + c) * (1.0 / 3) - new Vec3(0, 0, 0.5);
            Assert.True(n.X * centre.X + n.Y * centre.Y + n.Z * centre.Z > 0, $"triangle {t} faces inwards");
        }
        static Vec3 V(MeshData m, uint i) => new(m.Positions[i * 3], m.Positions[i * 3 + 1], m.Positions[i * 3 + 2]);
    }

    private sealed class RecordingSink : ISceneSink
    {
        public int Meshes, Instances, Materials, Layers, Cameras, Environments, Clears, Commits;
        public void Clear() => Clears++;
        public void UpsertMesh(ulong meshId, MeshData mesh) => Meshes++;
        public void RemoveMesh(ulong meshId) { }
        public void UpsertInstance(ulong instanceId, InstanceData instance) => Instances++;
        public void RemoveInstance(ulong instanceId) { }
        public void UpsertMaterial(uint materialId, MaterialData material) => Materials++;
        public void UpsertLayer(uint layerId, LayerData layer) => Layers++;
        public void SetCamera(CameraData camera) => Cameras++;
        public void SetEnvironment(EnvironmentData environment) => Environments++;
        public void Commit(ulong revision) => Commits++;
    }

    [Fact]
    public void Demo_scene_stages_everything_without_committing()
    {
        var sink = new RecordingSink();
        var env = Look.Presets.Default.Environment(12);
        DemoScene.Build(sink, new OrbitCamera().ToCameraData(), env);
        Assert.Equal(1, sink.Clears);
        Assert.Equal(3, sink.Meshes);
        Assert.Equal(1 + 6 + 64, sink.Instances);
        Assert.Equal(5, sink.Layers);
        Assert.Equal(1, sink.Cameras);
        Assert.Equal(1, sink.Environments);
        Assert.Equal(0, sink.Commits);
    }

    [Fact]
    public unsafe void Records_map_onto_native_structs()
    {
        var t = Transforms.ScaleTranslate(2, 3, 4, 10, 20, 30);
        var inst = CoreSceneSink.ToNative(new InstanceData(42, t, 3, 4, 5, Visible: false));
        Assert.Equal(168u, inst.struct_size);
        Assert.Equal(42ul, inst.mesh_id);
        Assert.Equal(10, inst.transform[3]);   // row 0, column 3 = tx
        Assert.Equal(30, inst.transform[11]);
        Assert.Equal(0, inst.visible);
        Assert.Equal(1, inst.cast_shadows);

        var cam = CoreSceneSink.ToNative(new CameraData(new Vec3(1, 2, 3), new Vec3(4, 5, 6), Vec3.UnitZ, Projection.Parallel, OrthoHeight: 25, LensShiftY: 0.1));
        Assert.Equal(RsProjection.Parallel, cam.projection);
        Assert.Equal(3, cam.eye[2]);
        Assert.Equal(6, cam.target[2]);
        Assert.Equal(25, cam.ortho_height);
        Assert.Equal(0.1, cam.lens_shift[1]);

        var env = CoreSceneSink.ToNative(new EnvironmentData(EnvironmentKind.SunSky, Rgb.Gray(1), 1, new Vec3(0, 0, 5), 3));
        Assert.Equal(RsEnvKind.SunSky, env.kind);
        Assert.Equal(1.0, env.sun_direction[2], 9); // normalised

        var mat = CoreSceneSink.ToNative(new MaterialData(new Rgb(0.1f, 0.2f, 0.3f), Metallic: 1, ThinWalled: true));
        Assert.Equal(0.3f, mat.base_color[2]);
        Assert.Equal(1f, mat.metallic);
        Assert.Equal(1, mat.thin_walled);
        Assert.True(mat.base_color_texture == null);
    }

    [Fact]
    public void Png_writer_produces_a_valid_rgba_png()
    {
        const int w = 5, h = 3, stride = w * 4 + 8; // padded stride
        var px = new byte[stride * h];
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            int i = y * stride + x * 4;
            px[i] = (byte)(x * 50); px[i + 1] = (byte)(y * 100); px[i + 2] = 7; px[i + 3] = 255;
        }
        px[3] = 128; px[0] = 64; // a premultiplied half-transparent pixel at (0,0)

        using var ms = new MemoryStream();
        PngWriter.Write(ms, px, w, h, stride);
        var png = ms.ToArray();

        Assert.Equal(new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A }, png[..8]);
        Assert.Equal("IHDR", System.Text.Encoding.ASCII.GetString(png, 12, 4));
        Assert.Equal(w, BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16)));
        Assert.Equal(h, BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20)));

        // Find IDAT, inflate, check the scanlines.
        int pos = 8;
        byte[]? idat = null;
        while (pos < png.Length)
        {
            int len = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(pos));
            string type = System.Text.Encoding.ASCII.GetString(png, pos + 4, 4);
            if (type == "IDAT") idat = png.AsSpan(pos + 8, len).ToArray();
            pos += 12 + len;
        }
        Assert.NotNull(idat);
        using var z = new ZLibStream(new MemoryStream(idat!), CompressionMode.Decompress);
        using var raw = new MemoryStream();
        z.CopyTo(raw);
        var rows = raw.ToArray();
        Assert.Equal(h * (1 + w * 4), rows.Length);
        Assert.Equal(0, rows[0]);         // filter none
        Assert.Equal(128, rows[1]);       // 64 un-premultiplied by alpha 128
        Assert.Equal(128, rows[4]);       // alpha kept
        int r2 = 2 * (1 + w * 4);
        Assert.Equal(200, rows[r2 + 1 + 4 * 4]); // (4,2) red = 4*50
        Assert.Equal(200, rows[r2 + 1 + 4 * 4 + 1]); // green = 2*100
    }

    [Fact]
    public void Options_parse_smoke_arguments()
    {
        var o = AppOptions.Parse(["--demo", "--smoke", "out.png", "--samples", "16", "--size", "640x360", "--core", "C:/x", "--backend", "reference"]);
        Assert.True(o.Demo);
        Assert.True(o.IsSmoke);
        Assert.Equal("out.png", o.SmokeOutput);
        Assert.Equal(16u, o.Samples);
        Assert.Equal((640u, 360u), (o.Width, o.Height));
        Assert.Equal("C:/x", o.CoreDir);
        Assert.Equal(RsBackendKind.Reference, o.Backend);
        Assert.Throws<ArgumentException>(() => AppOptions.Parse(["--bogus"]));
        Assert.Throws<ArgumentException>(() => AppOptions.Parse(["--samples"]));
        Assert.Throws<ArgumentException>(() => AppOptions.Parse(["--deltas", "-1"]));
        Assert.Throws<ArgumentException>(() => AppOptions.Parse(["--timeout", "NaN"]));
    }

    [Fact]
    public void Dev_build_search_finds_the_repo_root()
    {
        var root = CoreLibrary.FindRepoRoot(AppContext.BaseDirectory);
        Assert.NotNull(root);
        Assert.True(File.Exists(Path.Combine(root!, "core", "include", "rhinoscape", "core.h")));
    }
}
