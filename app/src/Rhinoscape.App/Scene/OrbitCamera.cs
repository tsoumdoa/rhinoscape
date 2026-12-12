namespace Rhinoscape.App.Scene;

/// <summary>Turntable camera around a target, Z up. Angles in radians.</summary>
public sealed class OrbitCamera
{
    public Vec3 Target { get; set; } = new(1.5, 1, 2.2);
    public double Distance { get; set; } = 30;
    public double Yaw { get; set; } = -2.2;   // around Z, 0 = looking along +X
    public double Pitch { get; set; } = 0.42; // above the horizon
    public double FovYDeg { get; set; } = 40;

    public Vec3 Eye
    {
        get
        {
            double cp = Math.Cos(Pitch);
            var dir = new Vec3(Math.Cos(Yaw) * cp, Math.Sin(Yaw) * cp, Math.Sin(Pitch));
            return Target + dir * Distance;
        }
    }

    /// <summary>Drag in pixels; a full window-width drag is about one turn.</summary>
    public void Orbit(double dxPixels, double dyPixels, double viewHeightPixels)
    {
        double k = Math.PI / Math.Max(200, viewHeightPixels);
        Yaw -= dxPixels * k;
        Pitch = Math.Clamp(Pitch + dyPixels * k, -0.05, 1.5);
    }

    /// <summary>Moves the target in the view plane so the scene follows the cursor.</summary>
    public void Pan(double dxPixels, double dyPixels, double viewHeightPixels)
    {
        var eye = Eye;
        var forward = (Target - eye).Normalized();
        var right = Vec3.Cross(forward, Vec3.UnitZ).Normalized();
        var up = Vec3.Cross(right, forward).Normalized();
        double worldPerPixel = 2 * Distance * Math.Tan(FovYDeg * Math.PI / 360) / Math.Max(1, viewHeightPixels);
        Target = Target - right * (dxPixels * worldPerPixel) + up * (dyPixels * worldPerPixel);
    }

    /// <summary>Wheel notches; positive zooms in.</summary>
    public void Zoom(double notches) => Distance = Math.Clamp(Distance * Math.Pow(0.88, notches), 0.5, 500);

    public CameraData ToCameraData() => new(Eye, Target, Vec3.UnitZ, Projection.Perspective, FovYDeg);
}
