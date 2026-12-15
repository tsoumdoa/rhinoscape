using Rhinoscape.App.Interop;

namespace Rhinoscape.App.Scene;

/// <summary>Thin adapter: scene records → staged core calls. Optionally publishes geometry for navigation after a successful commit.</summary>
public sealed class CoreSceneSink(CoreSession session) : ISceneSink
{
    internal NavigationCache? Navigation { get; init; }
    public CoreSession Session { get; } = session;

    /// <summary>Raised after a successful commit, with its revision.</summary>
    public event Action<ulong>? Committed;

    public void Clear()
    {
        Session.ClearScene();
        Navigation?.Clear();
        _camera = null;
    }

    public void UpsertMesh(ulong meshId, MeshData mesh)
    {
        Session.SetMesh(meshId, mesh.Positions, mesh.Normals, mesh.Uvs, mesh.Indices);
        Navigation?.Mesh(meshId, mesh);
    }

    public void RemoveMesh(ulong meshId)
    {
        Session.RemoveMesh(meshId);
        Navigation?.RemoveMesh(meshId);
    }

    public void UpsertInstance(ulong instanceId, InstanceData instance)
    {
        Session.SetInstance(instanceId, ToNative(instance));
        Navigation?.Instance(instanceId, instance);
    }

    public void RemoveInstance(ulong instanceId)
    {
        Session.RemoveInstance(instanceId);
        Navigation?.RemoveInstance(instanceId);
    }

    public void UpsertMaterial(uint materialId, MaterialData material)
    {
        var (textures, paths) = ToNativeTextures(material);
        Session.SetMaterial(materialId, ToNative(material), material.BaseColorTexture, textures, paths);
        Navigation?.Material(materialId, material);
    }

    public void UpsertLayer(uint layerId, LayerData layer)
    {
        Session.SetLayer(layerId, ToNative(layer));
        Navigation?.Layer(layerId, layer);
    }

    private CameraData? _camera;

    /// <summary>Frame-height scale applied to every camera sent to the core, so a
    /// pane narrower than the camera's frame still shows all of it.</summary>
    public double Overscan { get; private set; } = 1;

    public void SetCamera(CameraData camera)
    {
        _camera = camera;
        Session.SetCamera(ToNative(ViewCamera.Widen(camera, Overscan)));
    }

    /// <summary>True when the core camera changed and needs a commit.</summary>
    internal bool SetOverscan(double scale)
    {
        if (scale == Overscan) return false;
        Overscan = scale;
        if (_camera is not { } camera) return false;
        Session.SetCamera(ToNative(ViewCamera.Widen(camera, scale)));
        return true;
    }

    public void SetEnvironment(EnvironmentData environment) =>
        Session.SetEnvironment(ToNative(environment), environment.HdriPath, environment.Lights);

    public void Commit(ulong revision)
    {
        Session.Commit(revision);
        Navigation?.Commit();
        Committed?.Invoke(revision);
    }

    // ---- record → struct mapping (pure, unit tested) ----

    public static unsafe rs_instance_desc ToNative(InstanceData i)
    {
        if (i.Transform.Length != 16) throw new ArgumentException("transform must have 16 elements");
        var d = rs_instance_desc.Create();
        d.mesh_id = i.MeshId;
        for (int k = 0; k < 16; k++) d.transform[k] = i.Transform[k];
        d.material_id = i.MaterialId;
        d.layer_id = i.LayerId;
        d.object_index = i.ObjectIndex;
        d.visible = i.Visible ? 1 : 0;
        d.cast_shadows = i.CastShadows ? 1 : 0;
        return d;
    }

    public static unsafe rs_material_desc ToNative(MaterialData m)
    {
        var d = rs_material_desc.Create();
        d.base_color[0] = m.BaseColor.R; d.base_color[1] = m.BaseColor.G; d.base_color[2] = m.BaseColor.B;
        d.metallic = m.Metallic;
        d.roughness = m.Roughness;
        d.specular = m.Specular;
        d.transmission = m.Transmission;
        d.ior = m.Ior;
        d.alpha = m.Alpha;
        d.emission_color[0] = m.EmissionColor.R; d.emission_color[1] = m.EmissionColor.G; d.emission_color[2] = m.EmissionColor.B;
        d.emission_strength = m.EmissionStrength;
        d.thin_walled = m.ThinWalled ? 1 : 0;
        d.specular_tint = m.SpecularTint;
        d.anisotropic = m.Anisotropic;
        d.anisotropic_rotation = m.AnisotropicRotation;
        d.sheen = m.Sheen;
        d.sheen_tint = m.SheenTint;
        d.clearcoat = m.Clearcoat;
        d.clearcoat_roughness = m.ClearcoatRoughness;
        d.subsurface = m.Subsurface;
        d.subsurface_color[0] = m.SubsurfaceColor.R; d.subsurface_color[1] = m.SubsurfaceColor.G; d.subsurface_color[2] = m.SubsurfaceColor.B;
        d.subsurface_radius = m.SubsurfaceRadius;
        d.displacement_scale = m.DisplacementScale;
        d.displacement_midlevel = m.DisplacementMidlevel;
        d.displacement_method = m.DisplacementMethod;
        return d; // base_color_texture and textures are marshalled by CoreSession.SetMaterial
    }

    /// <summary>Texture records (paths separate: CoreSession marshals them), at most 64 as the core allows.</summary>
    public static unsafe (rs_texture_desc[]? Textures, string?[]? Paths) ToNativeTextures(MaterialData m)
    {
        var list = m.Textures?.Where(t => !string.IsNullOrEmpty(t.Path)).Take(64).ToArray();
        if (list is not { Length: > 0 }) return (null, null);
        var native = new rs_texture_desc[list.Length];
        var paths = new string?[list.Length];
        for (int i = 0; i < list.Length; i++)
        {
            var t = list[i];
            var d = rs_texture_desc.Create();
            d.slot = t.Slot;
            d.amount = t.Amount;
            d.flags = t.Flags;
            d.projection = t.Projection;
            if (t.Transform is { Length: 12 } tf)
                for (int k = 0; k < 12; k++) d.transform[k] = tf[k];
            d.box_blend = t.BoxBlend;
            native[i] = d;
            paths[i] = t.Path;
        }
        return (native, paths);
    }

    public static unsafe rs_layer_desc ToNative(LayerData l)
    {
        var d = rs_layer_desc.Create();
        d.color[0] = l.Color.R; d.color[1] = l.Color.G; d.color[2] = l.Color.B;
        d.visible = l.Visible ? 1 : 0;
        if (l.Flags is { } flags)
        {
            d.flags = flags;
            return d;
        }
        if (l.FullPath?.Contains("glass", StringComparison.OrdinalIgnoreCase) == true ||
            l.FullPath?.Contains("glazing", StringComparison.OrdinalIgnoreCase) == true) d.flags |= 1;
        if (l.Ghost) d.flags |= 2;
        return d;
    }

    public static unsafe rs_camera_desc ToNative(CameraData c)
    {
        var d = rs_camera_desc.Create();
        d.projection = c.Projection == Projection.Parallel ? RsProjection.Parallel : RsProjection.Perspective;
        d.eye[0] = c.Eye.X; d.eye[1] = c.Eye.Y; d.eye[2] = c.Eye.Z;
        d.target[0] = c.Target.X; d.target[1] = c.Target.Y; d.target[2] = c.Target.Z;
        d.up[0] = c.Up.X; d.up[1] = c.Up.Y; d.up[2] = c.Up.Z;
        d.fov_y_deg = c.FovYDeg;
        d.ortho_height = c.OrthoHeight;
        d.lens_shift[0] = c.LensShiftX; d.lens_shift[1] = c.LensShiftY;
        d.near_clip = c.NearClip;
        d.far_clip = c.FarClip;
        return d;
    }

    public static unsafe rs_environment_desc ToNative(EnvironmentData e)
    {
        var d = rs_environment_desc.Create();
        d.kind = e.Kind switch
        {
            EnvironmentKind.SunSky => RsEnvKind.SunSky,
            EnvironmentKind.Hdri => RsEnvKind.Hdri,
            _ => RsEnvKind.Uniform,
        };
        d.sky_color[0] = e.SkyColor.R; d.sky_color[1] = e.SkyColor.G; d.sky_color[2] = e.SkyColor.B;
        d.strength = e.Strength;
        var sun = e.SunDirection.Normalized();
        d.sun_direction[0] = sun.X; d.sun_direction[1] = sun.Y; d.sun_direction[2] = sun.Z;
        d.sun_strength = e.SunStrength;
        d.sun_angle_deg = e.SunAngleDeg;
        d.hdri_rotation_deg = e.HdriRotationDeg;
        d.ground_shadow_catcher = e.GroundShadowCatcher ? 1 : 0;
        d.ground_mode = e.GroundMode;
        d.ground_elevation = e.GroundElevation;
        return d; // hdri_path is marshalled by CoreSession.SetEnvironment
    }
}
