using System.Text;
using Rhinoscape.App.Interop;
using P = Rhinoscape.Protocol;

namespace Rhinoscape.App.Scene;

/// <summary>
/// One complete scene as the render core receives it (docs/scene-file.md).
/// Collections are ordered by id. <see cref="FrustumAspect"/> is the source
/// viewport's width / height, 0 when unknown.
/// </summary>
public sealed record SceneSnapshot(
    CameraData? Camera,
    double FrustumAspect,
    EnvironmentData? Environment,
    IReadOnlyList<(uint Id, LayerData Layer)> Layers,
    IReadOnlyList<(uint Id, MaterialData Material)> Materials,
    IReadOnlyList<(ulong Id, MeshData Mesh)> Meshes,
    IReadOnlyList<(ulong Id, InstanceData Instance)> Instances)
{
    public long TriangleCount => Meshes.Sum(m => (long)m.Mesh.TriangleCount);

    /// <summary>Triangles as rendered: each instance counts its mesh once.</summary>
    public long InstancedTriangleCount
    {
        get
        {
            var tris = Meshes.ToDictionary(m => m.Id, m => (long)m.Mesh.TriangleCount);
            return Instances.Sum(i => tris.GetValueOrDefault(i.Instance.MeshId));
        }
    }

    public double? Aspect => double.IsFinite(FrustumAspect) && FrustumAspect > 0 ? FrustumAspect : null;

    /// <summary>World bounds of the visible instances, or null for an empty scene.</summary>
    public Bounds3? Bounds()
    {
        var local = new Dictionary<ulong, Bounds3>();
        foreach (var (id, mesh) in Meshes)
        {
            var p = mesh.Positions;
            if (p.Length < 3) continue;
            var b = new Bounds3(new(p[0], p[1], p[2]), new(p[0], p[1], p[2]));
            for (int i = 3; i + 2 < p.Length; i += 3) b = b.Include(new(p[i], p[i + 1], p[i + 2]));
            local[id] = b;
        }
        Bounds3? result = null;
        foreach (var (_, instance) in Instances)
        {
            if (!instance.Visible || !local.TryGetValue(instance.MeshId, out var b) || instance.Transform.Length != 16) continue;
            var m = instance.Transform;
            for (int c = 0; c < 8; c++)
            {
                var v = b.Corner(c);
                var w = new Vec3(m[0] * v.X + m[1] * v.Y + m[2] * v.Z + m[3],
                                 m[4] * v.X + m[5] * v.Y + m[6] * v.Z + m[7],
                                 m[8] * v.X + m[9] * v.Y + m[10] * v.Z + m[11]);
                result = result is { } r ? r.Include(w) : new Bounds3(w, w);
            }
        }
        return result;
    }
}

/// <summary>Reads and writes <c>.rsscene</c> files, version 1 (docs/scene-file.md).</summary>
public static class SceneFile
{
    public const uint Version = 1;
    public const string Extension = ".rsscene";
    private static readonly byte[] Magic = "RSSCENE\0"u8.ToArray();

    // ---- writing ----

    /// <summary>Writes to a temporary file next to <paramref name="path"/>, then replaces it,
    /// so a reader never sees a partial file.</summary>
    public static void WriteAtomic(string path, SceneSnapshot scene)
    {
        var full = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        var temp = full + $".{Environment.ProcessId}.tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
                Write(stream, scene);
            File.Move(temp, full, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    public static unsafe void Write(Stream stream, SceneSnapshot scene)
    {
        using var w = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        w.Write(Magic);
        w.Write(Version);
        w.Write(0u); // flags

        // Camera
        if (scene.Camera is { } camera)
        {
            var c = CoreSceneSink.ToNative(camera);
            w.Write(1u);
            w.Write((int)c.projection);
            Doubles(w, c.eye, 3); Doubles(w, c.target, 3); Doubles(w, c.up, 3);
            w.Write(c.fov_y_deg);
            w.Write(c.ortho_height);
            Doubles(w, c.lens_shift, 2);
            w.Write(c.near_clip);
            w.Write(c.far_clip);
            w.Write(scene.Aspect ?? 0);
        }
        else w.Write(0u);

        // Environment
        if (scene.Environment is { } environment)
        {
            var e = CoreSceneSink.ToNative(environment);
            w.Write(1u);
            w.Write((int)e.kind);
            Floats(w, e.sky_color, 3);
            w.Write(e.strength);
            Doubles(w, e.sun_direction, 3);
            w.Write(e.sun_strength);
            w.Write(e.sun_angle_deg);
            Str(w, environment.HdriPath);
            w.Write(e.hdri_rotation_deg);
            w.Write((uint)e.ground_shadow_catcher);
            w.Write(e.ground_mode);
            w.Write(e.ground_elevation);
            var lights = environment.Lights ?? [];
            w.Write((uint)lights.Length);
            foreach (var light in lights)
            {
                var l = rs_light_desc.From(light);
                w.Write(l.kind);
                Floats(w, l.color, 3);
                Doubles(w, l.location, 3); Doubles(w, l.direction, 3); Doubles(w, l.u, 3); Doubles(w, l.v, 3);
                w.Write(l.power);
                w.Write(l.spot_angle);
                w.Write(l.smooth);
                w.Write((uint)l.cast_shadows);
            }
        }
        else w.Write(0u);

        // Layers
        w.Write((uint)scene.Layers.Count);
        foreach (var (id, layer) in scene.Layers)
        {
            var l = CoreSceneSink.ToNative(layer);
            w.Write(id);
            Floats(w, l.color, 3);
            w.Write((uint)l.visible);
            w.Write(l.flags);
            Str(w, layer.FullPath);
        }

        // Materials
        w.Write((uint)scene.Materials.Count);
        foreach (var (id, material) in scene.Materials)
        {
            var m = CoreSceneSink.ToNative(material);
            w.Write(id);
            Str(w, material.Name);
            Floats(w, m.base_color, 3);
            w.Write(m.metallic); w.Write(m.roughness); w.Write(m.specular); w.Write(m.transmission);
            w.Write(m.ior); w.Write(m.alpha);
            Floats(w, m.emission_color, 3);
            w.Write(m.emission_strength);
            w.Write((uint)m.thin_walled);
            w.Write(m.specular_tint); w.Write(m.anisotropic); w.Write(m.anisotropic_rotation);
            w.Write(m.sheen); w.Write(m.sheen_tint); w.Write(m.clearcoat); w.Write(m.clearcoat_roughness);
            w.Write(m.subsurface);
            Floats(w, m.subsurface_color, 3);
            w.Write(m.subsurface_radius);
            w.Write(m.displacement_scale); w.Write(m.displacement_midlevel); w.Write(m.displacement_method);

            var textures = TexturesOf(material);
            w.Write((uint)textures.Count);
            foreach (var t in textures)
            {
                w.Write(t.Slot);
                Str(w, t.Path);
                w.Write(t.Amount);
                w.Write(t.Flags);
                w.Write(t.Projection);
                for (int k = 0; k < 12; k++) w.Write(t.Transform is { Length: 12 } tf ? tf[k] : 0f);
                w.Write(t.BoxBlend);
            }
        }

        // Meshes
        w.Write((uint)scene.Meshes.Count);
        foreach (var (id, mesh) in scene.Meshes)
        {
            int vertices = mesh.VertexCount;
            bool normals = mesh.Normals is { } n && n.Length == vertices * 3;
            bool uvs = mesh.Uvs is { } uv && uv.Length == vertices * 2;
            if (mesh.Positions.Length != vertices * 3 || mesh.Indices.Length % 3 != 0)
                throw new InvalidDataException($"Mesh {id} has malformed arrays.");
            w.Write(id);
            w.Write((uint)vertices);
            w.Write((uint)mesh.TriangleCount);
            w.Write(normals ? 1u : 0u);
            w.Write(uvs ? 1u : 0u);
            w.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes(mesh.Positions.AsSpan()));
            if (normals) w.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes(mesh.Normals!.AsSpan()));
            if (uvs) w.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes(mesh.Uvs!.AsSpan()));
            w.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes(mesh.Indices.AsSpan()));
        }

        // Instances
        w.Write((uint)scene.Instances.Count);
        foreach (var (id, instance) in scene.Instances)
        {
            var i = CoreSceneSink.ToNative(instance);
            w.Write(id);
            w.Write(i.mesh_id);
            Doubles(w, i.transform, 16);
            w.Write(i.material_id);
            w.Write(i.layer_id);
            w.Write(i.object_index);
            w.Write((uint)i.visible);
            w.Write((uint)i.cast_shadows);
        }
        w.Flush();
    }

    /// <summary>Texture records as written: the single base-colour image first, in slot 0 with amount 1,
    /// then the material's own textures (non-empty paths, at most 64 in all, as the core accepts).</summary>
    public static IReadOnlyList<TextureData> TexturesOf(MaterialData m)
    {
        var list = new List<TextureData>();
        if (!string.IsNullOrEmpty(m.BaseColorTexture)) list.Add(new TextureData(0, m.BaseColorTexture));
        if (m.Textures != null)
            list.AddRange(m.Textures.Where(t => !string.IsNullOrEmpty(t.Path)).Take(64));
        return list.Count > 64 ? list.Take(64).ToList() : list;
    }

    private static unsafe void Doubles(BinaryWriter w, double* p, int n) { for (int i = 0; i < n; i++) w.Write(p[i]); }
    private static unsafe void Floats(BinaryWriter w, float* p, int n) { for (int i = 0; i < n; i++) w.Write(p[i]); }

    private static void Str(BinaryWriter w, string? s)
    {
        var bytes = Encoding.UTF8.GetBytes(s ?? "");
        w.Write((uint)bytes.Length);
        w.Write(bytes);
    }

    // ---- reading ----

    public static SceneSnapshot Read(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
        return Read(stream);
    }

    /// <summary>Rejects another version and a file that ends early with <see cref="InvalidDataException"/>.</summary>
    public static SceneSnapshot Read(Stream stream)
    {
        using var r = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        long length = stream.CanSeek ? stream.Length : long.MaxValue;
        try
        {
            var magic = r.ReadBytes(8);
            if (magic.Length < 8) throw new EndOfStreamException();
            if (!magic.AsSpan().SequenceEqual(Magic)) throw new InvalidDataException("Not a Rhinoscape scene file.");
            uint version = r.ReadUInt32();
            if (version != Version) throw new InvalidDataException($"Unsupported scene file version {version} (expected {Version}).");
            r.ReadUInt32(); // flags

            long Left() => length - stream.Position;
            uint Count(long minBytesEach, string what)
            {
                uint n = r.ReadUInt32();
                if (stream.CanSeek && n * minBytesEach > Left())
                    throw new EndOfStreamException($"{what} count {n} exceeds the file.");
                return n;
            }
            string Text()
            {
                uint n = Count(1, "string");
                var bytes = r.ReadBytes((int)n);
                if (bytes.Length != n) throw new EndOfStreamException();
                return Encoding.UTF8.GetString(bytes);
            }
            Vec3 V() => new(r.ReadDouble(), r.ReadDouble(), r.ReadDouble());
            Rgb C() => new(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
            T[] Array<T>(long count) where T : unmanaged
            {
                long bytes = count * System.Runtime.CompilerServices.Unsafe.SizeOf<T>();
                if (bytes > int.MaxValue || (stream.CanSeek && bytes > Left())) throw new EndOfStreamException();
                var result = new T[count];
                var span = System.Runtime.InteropServices.MemoryMarshal.AsBytes(result.AsSpan());
                r.BaseStream.ReadExactly(span);
                return result;
            }

            CameraData? camera = null;
            double aspect = 0;
            if (r.ReadUInt32() != 0)
            {
                int projection = r.ReadInt32();
                var eye = V(); var target = V(); var up = V();
                double fov = r.ReadDouble(), ortho = r.ReadDouble(), sx = r.ReadDouble(), sy = r.ReadDouble();
                double near = r.ReadDouble(), far = r.ReadDouble();
                aspect = r.ReadDouble();
                camera = new CameraData(eye, target, up, projection == 1 ? Projection.Parallel : Projection.Perspective,
                    fov, ortho, sx, sy, near, far);
            }

            EnvironmentData? environment = null;
            if (r.ReadUInt32() != 0)
            {
                int kind = r.ReadInt32();
                var sky = C();
                float strength = r.ReadSingle();
                var sun = V();
                float sunStrength = r.ReadSingle(), sunAngle = r.ReadSingle();
                string hdri = Text();
                float rotation = r.ReadSingle();
                bool catcher = r.ReadUInt32() != 0;
                uint groundMode = r.ReadUInt32();
                double groundElevation = r.ReadDouble();
                uint lightCount = Count(4 + 12 + 96 + 16, "light");
                var lights = new P.DocumentLight[lightCount];
                for (int i = 0; i < lightCount; i++)
                {
                    uint lk = r.ReadUInt32();
                    var color = C();
                    var location = V(); var direction = V(); var u = V(); var v = V();
                    float power = r.ReadSingle(), angle = r.ReadSingle(), smooth = r.ReadSingle();
                    bool shadows = r.ReadUInt32() != 0;
                    lights[i] = new P.DocumentLight((P.LampKind)lk, new P.Color3(color.R, color.G, color.B),
                        PV(location), PV(direction), PV(u), PV(v), power, angle, smooth, shadows);
                }
                environment = new EnvironmentData(kind switch { 1 => EnvironmentKind.SunSky, 2 => EnvironmentKind.Hdri, _ => EnvironmentKind.Uniform },
                    sky, strength, sun, sunStrength, sunAngle, hdri.Length > 0 ? hdri : null, rotation, catcher,
                    groundMode, groundElevation, lightCount > 0 ? lights : null);
            }

            var layers = new List<(uint, LayerData)>();
            uint layerCount = Count(28, "layer");
            for (int i = 0; i < layerCount; i++)
            {
                uint id = r.ReadUInt32();
                var color = C();
                bool visible = r.ReadUInt32() != 0;
                uint flags = r.ReadUInt32();
                string path = Text();
                layers.Add((id, new LayerData(color, visible, path.Length > 0 ? path : null, Ghost: (flags & 2) != 0, Flags: flags)));
            }

            var materials = new List<(uint, MaterialData)>();
            uint materialCount = Count(4 + 4 + 30 * 4, "material");
            for (int i = 0; i < materialCount; i++)
            {
                uint id = r.ReadUInt32();
                string name = Text();
                var baseColor = C();
                float metallic = r.ReadSingle(), roughness = r.ReadSingle(), specular = r.ReadSingle(), transmission = r.ReadSingle();
                float ior = r.ReadSingle(), alpha = r.ReadSingle();
                var emission = C();
                float emissionStrength = r.ReadSingle();
                bool thin = r.ReadUInt32() != 0;
                float specularTint = r.ReadSingle(), anisotropic = r.ReadSingle(), anisotropicRotation = r.ReadSingle();
                float sheen = r.ReadSingle(), sheenTint = r.ReadSingle(), clearcoat = r.ReadSingle(), clearcoatRoughness = r.ReadSingle();
                float subsurface = r.ReadSingle();
                var subsurfaceColor = C();
                float subsurfaceRadius = r.ReadSingle();
                float displacementScale = r.ReadSingle(), displacementMidlevel = r.ReadSingle();
                uint displacementMethod = r.ReadUInt32();
                uint textureCount = Count(4 + 4 + 4 + 4 + 4 + 48 + 4, "texture");
                var textures = new TextureData[textureCount];
                for (int t = 0; t < textureCount; t++)
                {
                    uint slot = r.ReadUInt32();
                    string path = Text();
                    float amount = r.ReadSingle();
                    uint flags = r.ReadUInt32(), projection = r.ReadUInt32();
                    var transform = new float[12];
                    for (int k = 0; k < 12; k++) transform[k] = r.ReadSingle();
                    float boxBlend = r.ReadSingle();
                    textures[t] = new TextureData(slot, path, amount, flags, projection,
                        transform.All(x => x == 0) ? null : transform, boxBlend);
                }
                materials.Add((id, new MaterialData(baseColor, metallic, roughness, specular, transmission, ior, alpha,
                    emission, emissionStrength, thin, null, name.Length > 0 ? name : null,
                    specularTint, anisotropic, anisotropicRotation, sheen, sheenTint, clearcoat, clearcoatRoughness,
                    subsurface, subsurfaceColor, subsurfaceRadius, displacementScale, displacementMidlevel, displacementMethod,
                    textureCount > 0 ? textures : null)));
            }

            var meshes = new List<(ulong, MeshData)>();
            uint meshCount = Count(24, "mesh");
            for (int i = 0; i < meshCount; i++)
            {
                ulong id = r.ReadUInt64();
                uint vertices = r.ReadUInt32(), triangles = r.ReadUInt32();
                bool hasNormals = r.ReadUInt32() != 0, hasUvs = r.ReadUInt32() != 0;
                var positions = Array<float>(3L * vertices);
                var normals = hasNormals ? Array<float>(3L * vertices) : null;
                var uvs = hasUvs ? Array<float>(2L * vertices) : null;
                var indices = Array<uint>(3L * triangles);
                meshes.Add((id, new MeshData(positions, indices, normals, uvs)));
            }

            var instances = new List<(ulong, InstanceData)>();
            uint instanceCount = Count(16 + 128 + 20, "instance");
            for (int i = 0; i < instanceCount; i++)
            {
                ulong id = r.ReadUInt64(), mesh = r.ReadUInt64();
                var transform = new double[16];
                for (int k = 0; k < 16; k++) transform[k] = r.ReadDouble();
                uint material = r.ReadUInt32(), layer = r.ReadUInt32(), objectIndex = r.ReadUInt32();
                bool visible = r.ReadUInt32() != 0, shadows = r.ReadUInt32() != 0;
                instances.Add((id, new InstanceData(mesh, transform, material, layer, objectIndex, visible, shadows)));
            }

            return new SceneSnapshot(camera, aspect, environment, layers, materials, meshes, instances);
        }
        catch (EndOfStreamException ex)
        {
            throw new InvalidDataException("The scene file ends early (truncated).", ex);
        }
    }

    private static P.Vector3d PV(Vec3 v) => new(v.X, v.Y, v.Z);

    // ---- replay ----

    /// <summary>Stages the scene into <paramref name="sink"/> (does not clear or commit).
    /// The environment is left to the caller, see <see cref="WithDocumentLighting"/>.</summary>
    public static void Replay(SceneSnapshot scene, ISceneSink sink, bool camera = true)
    {
        foreach (var (id, layer) in scene.Layers) sink.UpsertLayer(id, layer);
        foreach (var (id, material) in scene.Materials) sink.UpsertMaterial(id, material);
        foreach (var (id, mesh) in scene.Meshes) sink.UpsertMesh(id, mesh);
        foreach (var (id, instance) in scene.Instances) sink.UpsertInstance(id, instance);
        if (camera && scene.Camera is { } c) sink.SetCamera(c);
    }

    /// <summary>The saved camera, or with none <paramref name="fallback"/> fitted to the whole model.</summary>
    public static CameraData StartCamera(SceneSnapshot scene, CameraData fallback, double aspect) =>
        scene.Camera ?? (scene.Bounds() is { } bounds ? ViewCamera.Fit(fallback, bounds, aspect) : fallback);

    /// <summary>
    /// The sky the app chose plus the document's lamps and ground from the scene file,
    /// as the live app combines preset lighting with Rhino's lamps (ProtocolSceneSink).
    /// </summary>
    public static EnvironmentData WithDocumentLighting(EnvironmentData sky, EnvironmentData? document)
    {
        if (document is null || ((document.Lights?.Length ?? 0) == 0 && document.GroundMode == 0)) return sky;
        return sky with
        {
            Lights = document.Lights, GroundMode = document.GroundMode,
            GroundElevation = document.GroundElevation, GroundShadowCatcher = document.GroundShadowCatcher,
        };
    }
}
