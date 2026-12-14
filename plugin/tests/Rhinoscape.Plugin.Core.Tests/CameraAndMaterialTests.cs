using Rhinoscape.Plugin.Core;

namespace Rhinoscape.Plugin.Core.Tests;

public class CameraMathTests
{
    private static CameraSource LookAlongY(double halfHeight, double near, bool parallel = false) => new()
    {
        IsParallel = parallel,
        Location = new Vec3(0, -10, 2),
        Direction = new Vec3(0, 1, 0),
        Up = new Vec3(0, 0, 1),
        Target = new Vec3(0, 0, 2),
        Left = -halfHeight * 1.5, Right = halfHeight * 1.5, Bottom = -halfHeight, Top = halfHeight,
        Near = near, Far = 100,
        ViewportName = "Perspective",
    };

    [Fact]
    public void Perspective_fov_comes_from_frustum_height_over_near()
    {
        var c = CameraMath.ToCamera(LookAlongY(Math.Tan(30 * Math.PI / 180) * 0.5, 0.5), 1.0);
        Assert.Equal(CameraProjection.Perspective, c.Projection);
        Assert.Equal(60.0, c.FovYDeg, 9);
        Assert.Equal(1.5, c.FrustumAspect, 12);
        Assert.Equal(0.0, c.LensShiftX, 12);
        Assert.Equal(0.0, c.LensShiftY, 12);
        Assert.Equal("Perspective", c.ViewportName);
    }

    [Fact]
    public void Fov_does_not_depend_on_units_but_positions_do()
    {
        var mm = CameraMath.ToCamera(LookAlongY(0.25, 1.0) with { Location = new Vec3(0, -10000, 2000), Target = new Vec3(0, 0, 2000), Near = 1000, Far = 100000, Bottom = -250, Top = 250, Left = -375, Right = 375 }, 0.001);
        var m = CameraMath.ToCamera(LookAlongY(0.25, 1.0) with { Far = 100 }, 1.0);
        Assert.Equal(m.FovYDeg, mm.FovYDeg, 9);
        Assert.Equal(new Vec3(0, -10, 2), mm.Eye);
        Assert.Equal(1.0, mm.NearClip, 12);
        Assert.Equal(100.0, mm.FarClip, 12);
    }

    [Fact]
    public void Stale_clip_planes_cannot_hide_a_new_camera_target()
    {
        // Rhino 8 sent a 143–149 mm display range for a camera 13 m from the target.
        var s = LookAlongY(34.32, 143) with { Far = 149, Location = new Vec3(0, -13000, 2) };
        var c = CameraMath.ToCamera(s, 0.001);
        Assert.Equal(0, c.NearClip);
        Assert.Equal(0, c.FarClip);
        Assert.Equal(2 * Math.Atan(0.24) * 180 / Math.PI, c.FovYDeg, 9);
        var closer = CameraMath.ToCamera(s with { Location = new Vec3(0, -50, 2), IsParallel = true }, 0.001);
        Assert.Equal(0, closer.NearClip);
        Assert.Equal(0.06864, closer.OrthoHeight, 9);
    }

    [Fact]
    public void Parallel_uses_frustum_height_in_metres()
    {
        var c = CameraMath.ToCamera(LookAlongY(2500, 1, parallel: true), 0.001); // 5000 mm tall view
        Assert.Equal(CameraProjection.Parallel, c.Projection);
        Assert.Equal(5.0, c.OrthoHeight, 12);
        Assert.Equal(0.0, c.FovYDeg);
    }

    [Fact]
    public void Off_centre_frustum_becomes_lens_shift_in_frame_heights()
    {
        // Two-point style: frustum shifted up by a quarter of its height, right by a tenth.
        var s = LookAlongY(0.5, 1.0) with { Bottom = -0.25, Top = 0.75, Left = -0.65, Right = 0.85 };
        var c = CameraMath.ToCamera(s with { IsTwoPoint = true }, 1.0);
        Assert.Equal(CameraProjection.TwoPoint, c.Projection);
        Assert.Equal(Rhinoscape.Protocol.Projection.TwoPoint, ProtocolMapping.ToMessage(c).Projection);
        Assert.Equal(0.25, c.LensShiftY, 12);
        Assert.Equal(0.1, c.LensShiftX, 12);
        Assert.Equal(2 * Math.Atan(0.5) * 180 / Math.PI, c.FovYDeg, 9);
    }

    [Fact]
    public void Up_is_orthogonalised_and_target_lies_on_the_view_axis()
    {
        var s = LookAlongY(0.5, 1.0) with { Up = new Vec3(0, 0.5, 1), Target = new Vec3(3, 5, 7) };
        var c = CameraMath.ToCamera(s, 1.0);
        Assert.Equal(0.0, c.Up.Dot(new Vec3(0, 1, 0)), 12);
        Assert.Equal(1.0, c.Up.Length, 12);
        Assert.Equal(new Vec3(0, 5, 2), c.Target); // 15 units along +Y from the eye
    }

    [Fact]
    public void Target_behind_camera_falls_back_to_near_distance()
    {
        var c = CameraMath.ToCamera(LookAlongY(0.5, 2.0) with { Target = new Vec3(0, -20, 2) }, 1.0);
        Assert.Equal(new Vec3(0, -8, 2), c.Target);
    }

    [Fact]
    public void Sun_direction_points_towards_the_sun()
    {
        var d = SunMath.TowardsSun(new Vec3(0, 0, -2)); // light travelling straight down
        Assert.Equal(new Vec3(0, 0, 1), d);
        var env = SunMath.FromSun(true, new Vec3(1, 1, -1), 1.0);
        Assert.Equal(EnvironmentKind.SunSky, env.Kind);
        Assert.Equal(1.0, env.SunDirection.Length, 12);
        Assert.True(env.SunDirection.Z > 0 && env.SunDirection.X < 0);
        Assert.Equal(EnvironmentKind.Uniform, SunMath.FromSun(false, new Vec3(1, 1, -1), 1.0).Kind);
    }
}

public class MaterialTranslatorTests
{
    [Fact]
    public void Pbr_fields_map_directly_with_linearised_colour()
    {
        var m = MaterialTranslator.Translate(7, new MaterialSource
        {
            Name = "brass",
            Kind = MaterialKind.PhysicallyBased,
            IsPhysicallyBased = true,
            PbrBaseColor = new Rgb(1, 0.5f, 0),
            PbrMetallic = 1,
            PbrRoughness = 0.3,
            PbrOpacity = 0.25,
            PbrOpacityIor = 1.33,
            PbrAlpha = 0.9,
        });
        Assert.Equal(7u, m.MaterialId);
        Assert.Equal("brass", m.Name);
        Assert.Equal(ColorSpace.SrgbToLinear(new Rgb(1, 0.5f, 0)), m.BaseColor);
        Assert.Equal(1f, m.Metallic);
        Assert.Equal(0.3f, m.Roughness, 6);
        Assert.Equal(0.75f, m.Transmission, 6);
        Assert.Equal(1.33f, m.Ior, 6);
        Assert.Equal(0.9f, m.Alpha, 6);
        Assert.Equal(0f, m.EmissionStrength);
    }

    [Fact]
    public void Legacy_metal_is_metallic_with_reflection_tint()
    {
        var m = MaterialTranslator.Translate(1, new MaterialSource
        {
            Kind = MaterialKind.Metal,
            Diffuse = new Rgb(0.2f, 0.2f, 0.2f),
            Reflection = new Rgb(0.9f, 0.6f, 0.3f),
            Shine = 255 * 0.8,
        });
        Assert.Equal(1f, m.Metallic);
        Assert.Equal(ColorSpace.SrgbToLinear(new Rgb(0.9f, 0.6f, 0.3f)), m.BaseColor);
        Assert.Equal(0.2f, m.Roughness, 4);
    }

    [Fact]
    public void Legacy_glass_transmits_with_its_ior()
    {
        var m = MaterialTranslator.Translate(1, new MaterialSource { Kind = MaterialKind.Glass, TransparentColor = new Rgb(1, 1, 1), Ior = 1.52, Transparency = 1 });
        Assert.Equal(1f, m.Transmission);
        Assert.Equal(1.52f, m.Ior, 5);
        Assert.Equal(0f, m.Roughness);
        Assert.Equal(0f, m.Metallic);
    }

    [Fact]
    public void Plaster_is_rough_and_default_material_is_white_plaster()
    {
        var p = MaterialTranslator.Translate(3, new MaterialSource { Kind = MaterialKind.Plaster, Diffuse = new Rgb(0.5f, 0.5f, 0.5f), Shine = 200 });
        Assert.True(p.Roughness >= 0.9f);
        Assert.Equal(0f, p.Transmission);
        var d = MaterialTranslator.Translate(4, new MaterialSource { Kind = MaterialKind.Default });
        Assert.Equal(4u, d.MaterialId);
        Assert.True(d.BaseColor.R > 0.7f && d.Roughness >= 0.9f);
    }

    [Fact]
    public void Custom_material_uses_transparency_and_emission()
    {
        var m = MaterialTranslator.Translate(1, new MaterialSource
        {
            Kind = MaterialKind.Custom,
            Diffuse = new Rgb(1, 0, 0),
            Transparency = 0.5,
            TransparentColor = new Rgb(0, 0, 1),
            Emission = new Rgb(0, 1, 0),
            Ior = 0, // unset -> default
        });
        Assert.Equal(0.5f, m.Transmission, 6);
        Assert.Equal(MaterialTranslator.DefaultIor, m.Ior);
        Assert.Equal(1f, m.EmissionStrength);
        Assert.Equal(new Rgb(0, 1, 0), m.EmissionColor);
        Assert.Equal(0.5f, m.BaseColor.R, 6); // lerp of red and blue by transparency
        Assert.Equal(0.5f, m.BaseColor.B, 6);
    }
}
