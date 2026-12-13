namespace Rhinoscape.App.Scene;

/// <summary>Local camera motion in the model's Z-up, metre coordinate system.</summary>
public static class ViewCamera
{
    private static Vec3 Forward(CameraData c) => (c.Target - c.Eye).Normalized();
    private static Vec3 Horizontal(CameraData c)
    {
        var f = Forward(c);
        var level = new Vec3(f.X, f.Y, 0);
        if (level.Length > 1e-8) return level.Normalized();
        // A plan or reflected ceiling view has no horizontal viewing direction.
        return new Vec3(c.Up.X, c.Up.Y, 0).Normalized() * (f.Z > 0 ? -1 : 1);
    }

    public static double Pitch(CameraData c) => Math.Asin(Math.Clamp(Forward(c).Z, -1, 1)) * 180 / Math.PI;

    public static CameraData Turn(CameraData c, double yawDelta, double pitch, bool orbit = false)
    {
        var level = Horizontal(c);
        double yaw = Math.Atan2(level.Y, level.X) - yawDelta;
        double angle = Math.Clamp(pitch, -89.9, 89.9) * Math.PI / 180;
        var forward = new Vec3(Math.Cos(yaw) * Math.Cos(angle), Math.Sin(yaw) * Math.Cos(angle), Math.Sin(angle));
        var offset = forward * (c.Target - c.Eye).Length;
        return orbit ? c with { Eye = c.Target - offset, Up = Vec3.UnitZ }
                     : c with { Target = c.Eye + offset, Up = Vec3.UnitZ };
    }

    public static CameraData Move(CameraData c, double forward, double right, double vertical, bool walk)
    {
        var level = Horizontal(c);
        var offset = (walk ? level : Forward(c)) * forward +
            Vec3.Cross(level, Vec3.UnitZ) * right + Vec3.UnitZ * vertical;
        return Translate(c, offset);
    }

    private static CameraData Translate(CameraData c, Vec3 offset) =>
        c with { Eye = c.Eye + offset, Target = c.Target + offset };

    public static CameraData Pan(CameraData c, double dx, double dy, double height)
    {
        var f = Forward(c);
        var right = Vec3.Cross(f, c.Up).Normalized();
        var up = Vec3.Cross(right, f);
        double span = c.Projection == Projection.Parallel ? c.OrthoHeight :
            2 * (c.Target - c.Eye).Length * Math.Tan(c.FovYDeg * Math.PI / 360);
        return Translate(c, (up * dy - right * dx) * (span / Math.Max(1, height)));
    }

    public static CameraData Zoom(CameraData c, double notches)
    {
        double factor = Math.Pow(0.88, notches);
        if (c.Projection == Projection.Parallel)
            return c with { OrthoHeight = Math.Clamp(c.OrthoHeight * factor, .001, 1e6) };
        double distance = Math.Clamp((c.Target - c.Eye).Length * factor, .01, 1e6);
        return c with { Eye = c.Target - Forward(c) * distance };
    }
}
