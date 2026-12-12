using Rhinoscape.App.Scene;

namespace Rhinoscape.App.Library;

/// <summary>
/// Turns a point on the viewport into a ray in scene space (metres), using the camera the core
/// renders with and the same viewplane the Cycles backend sets up (vertical field of view, lens
/// shift in frame heights). The frame is shown with Stretch=Uniform, so letterbox bars are
/// excluded: a point on a bar gives no ray.
/// </summary>
public static class ViewportRay
{
    /// <summary>Parallel rays start this far behind the eye, so geometry behind a Rhino parallel camera is still hit.</summary>
    public const double ParallelBackOff = 1e4;

    public static bool TryCompute(CameraData camera, double frameWidth, double frameHeight,
        double viewWidth, double viewHeight, double x, double y, out Vec3 origin, out Vec3 direction)
    {
        origin = default;
        direction = default;
        if (camera is null || frameWidth <= 0 || frameHeight <= 0 || viewWidth <= 0 || viewHeight <= 0) return false;

        double scale = Math.Min(viewWidth / frameWidth, viewHeight / frameHeight);
        double w = frameWidth * scale, h = frameHeight * scale;
        double left = (viewWidth - w) / 2, top = (viewHeight - h) / 2;
        double u = (x - left) / w, v = (y - top) / h;
        if (u < 0 || u > 1 || v < 0 || v > 1) return false;
        double nx = u * 2 - 1, ny = 1 - v * 2; // [-1, 1], +y up
        double aspect = frameWidth / frameHeight;

        var forward = (camera.Target - camera.Eye).Normalized();
        var right = Vec3.Cross(forward, camera.Up).Normalized();
        var up = Vec3.Cross(right, forward);
        if (forward.Length < 0.5 || right.Length < 0.5) return false;

        if (camera.Projection == Projection.Parallel)
        {
            double oh = camera.OrthoHeight > 0 ? camera.OrthoHeight : 1.0;
            var offset = right * ((0.5 * nx * aspect + camera.LensShiftX) * oh) + up * ((0.5 * ny + camera.LensShiftY) * oh);
            origin = camera.Eye + offset - forward * ParallelBackOff;
            direction = forward;
        }
        else
        {
            double fov = Math.Clamp(camera.FovYDeg, 0.01, 179.0) * Math.PI / 180.0;
            double t = Math.Tan(fov / 2);
            origin = camera.Eye;
            direction = (forward + right * ((nx * aspect + 2 * camera.LensShiftX) * t) + up * ((ny + 2 * camera.LensShiftY) * t)).Normalized();
        }
        return double.IsFinite(origin.X) && double.IsFinite(origin.Y) && double.IsFinite(origin.Z) &&
               double.IsFinite(direction.X) && double.IsFinite(direction.Y) && double.IsFinite(direction.Z) && direction.Length > 0.5;
    }
}
