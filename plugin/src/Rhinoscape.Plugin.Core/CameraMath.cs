namespace Rhinoscape.Plugin.Core;

/// <summary>Viewport data copied out of Rhino's ViewportInfo, in model units.</summary>
public sealed record CameraSource
{
    public bool IsTwoPoint { get; init; }
    public bool IsParallel { get; init; }
    public Vec3 Location { get; init; }
    public Vec3 Direction { get; init; } = new(0, 1, 0);
    public Vec3 Up { get; init; } = new(0, 0, 1);
    public Vec3 Target { get; init; }
    /// <summary>ViewportInfo.GetFrustum: near-plane rectangle in camera coordinates, then near/far distances.</summary>
    public double Left { get; init; } = -1;
    public double Right { get; init; } = 1;
    public double Bottom { get; init; } = -1;
    public double Top { get; init; } = 1;
    public double Near { get; init; } = 1;
    public double Far { get; init; } = 1000;
    public string ViewportName { get; init; } = "";
    public string NamedView { get; init; } = "";
}

public static class CameraMath
{
    /// <summary>
    /// Converts a Rhino frustum to the core's camera description.
    /// Perspective: fov_y = 2 atan(((top - bottom) / 2) / near).
    /// Parallel: ortho_height = top - bottom (Rhino's parallel frustum is in world units).
    /// Lens shift: offset of the frustum centre divided by its height, which is how Rhino
    /// represents off-axis (shifted / two-point) frusta.
    /// Eye, target, near, far and ortho height are scaled to metres.
    /// </summary>
    public static CameraRecord ToCamera(CameraSource s, double metresPerUnit)
    {
        var dir = s.Direction.Normalized(new Vec3(0, 1, 0));
        var up = s.Up - dir * s.Up.Dot(dir); // re-orthogonalise against dir
        up = up.Normalized(Math.Abs(dir.Z) < 0.99 ? new Vec3(0, 0, 1) : new Vec3(0, 1, 0));

        // The target must sit on the view axis; Rhino's target point usually does, but not always.
        double dist = (s.Target - s.Location).Dot(dir);
        // Rhino can publish a new eye/target before its display pipeline has
        // refitted the near/far planes (especially on a scripted view change).
        // Keep the projection, but don't clip the entire shot to a stale range.
        // The core treats far = 0 as unlimited. Section planes are separate.
        bool staleDepth = dist > 1e-9 && (dist < s.Near || (s.Far > 0 && dist > s.Far));
        if (!(dist > 1e-9)) dist = s.Near > 1e-9 ? s.Near : 1.0;
        var target = s.Location + dir * dist;

        double h = s.Top - s.Bottom;
        double w = s.Right - s.Left;
        if (!(h > 0)) h = 1;
        if (!(w > 0)) w = h;

        var cam = new CameraRecord
        {
            Projection = s.IsParallel ? CameraProjection.Parallel :
                s.IsTwoPoint ? CameraProjection.TwoPoint : CameraProjection.Perspective,
            Eye = s.Location * metresPerUnit,
            Target = target * metresPerUnit,
            Up = up,
            LensShiftX = (s.Right + s.Left) * 0.5 / h,
            LensShiftY = (s.Top + s.Bottom) * 0.5 / h,
            NearClip = staleDepth ? 0 : s.Near * metresPerUnit,
            FarClip = staleDepth ? 0 : s.Far * metresPerUnit,
            FrustumAspect = w / h,
            ViewportName = s.ViewportName,
            NamedView = s.NamedView,
        };
        if (s.IsParallel)
            return cam with { OrthoHeight = h * metresPerUnit, FovYDeg = 0 };
        double near = s.Near > 1e-12 ? s.Near : 1e-12;
        return cam with { FovYDeg = 2.0 * Math.Atan(h * 0.5 / near) * 180.0 / Math.PI, OrthoHeight = 0 };
    }
}

public static class SunMath
{
    /// <summary>
    /// Rhino's sun is a directional light whose Direction points from the sun into the scene.
    /// The core wants the unit vector towards the sun, i.e. the negated direction.
    /// </summary>
    public static Vec3 TowardsSun(Vec3 lightDirection) => (-lightDirection).Normalized(new Vec3(0, 0, 1));

    /// <summary>
    /// Environment from the document sun. Disabled sun gives a uniform sky. Strength mapping
    /// (Rhino intensity 1 -> 3 W/m^2 Cycles sun) is a first guess to be tuned against Raytraced.
    /// </summary>
    public static EnvironmentRecord FromSun(bool enabled, Vec3 lightDirection, double intensity)
    {
        if (!enabled) return new EnvironmentRecord { Kind = EnvironmentKind.Uniform, SunStrength = 0 };
        return new EnvironmentRecord
        {
            Kind = EnvironmentKind.SunSky,
            SunDirection = TowardsSun(lightDirection),
            SunStrength = (float)(3.0 * Math.Max(0, intensity)),
        };
    }
}
