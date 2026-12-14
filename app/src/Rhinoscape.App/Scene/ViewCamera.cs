namespace Rhinoscape.App.Scene;

/// <summary>Local camera motion in the model's Z-up, metre coordinate system.</summary>
public static class ViewCamera
{
    public static Vec3 Forward(CameraData c) => (c.Target - c.Eye).Normalized();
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
        if (c.Projection == Projection.TwoPoint)
        {
            // Shift the frustum vertically instead of tilting the horizon.
            c = c with { LensShiftY = Math.Clamp(c.LensShiftY + pitch / 180, -4, 4) };
            pitch = 0;
        }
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

    public static Vec3 Right(CameraData c) => Vec3.Cross(Forward(c), c.Up).Normalized();
    public static Vec3 Up(CameraData c) => Vec3.Cross(Right(c), Forward(c));

    // Like the core, x and y are measured from frame centre in frame heights, +y up.
    public static double Span(CameraData c) => c.Projection == Projection.Parallel ? c.OrthoHeight :
        (c.Target - c.Eye).Length * Aperture(c);

    private static double Aperture(CameraData c) => 2 * Math.Tan(c.FovYDeg * Math.PI / 360);

    public static Vec3 ScreenOffset(CameraData c, double x, double y) =>
        Right(c) * (x + c.LensShiftX) + Up(c) * (y + c.LensShiftY);

    public static CameraData Pan(CameraData c, double dx, double dy, double height) =>
        Translate(c, (Up(c) * dy - Right(c) * dx) * (Span(c) / Math.Max(1, height)));

    public static CameraData Zoom(CameraData c, double notches, double x = 0, double y = 0)
    {
        double factor = Math.Pow(0.88, notches);
        var zoomed = c.Projection == Projection.Parallel
            ? c with { OrthoHeight = Math.Clamp(c.OrthoHeight * factor, .0001, 1e9) }
            : c with { Eye = c.Target - Forward(c) * Math.Clamp((c.Target - c.Eye).Length * factor, .0001, 1e9) };
        return Translate(zoomed, ScreenOffset(c, x, y) * (Span(c) - Span(zoomed)));
    }

    public static CameraData ChangeProjection(CameraData c, Projection projection)
    {
        if (c.Projection == projection) return c;
        double span = Span(c);
        if (projection == Projection.Parallel)
            return c with { Projection = projection, OrthoHeight = span };

        // Rhino sends zero FOV in Parallel. Retain a local lens when available.
        var result = c with { Projection = projection, FovYDeg = c.FovYDeg is > 0 and < 179 ? c.FovYDeg : 40 };
        var direction = projection == Projection.TwoPoint ? Horizontal(c) : Forward(c);
        result = result with { Eye = c.Target - direction * (span / Aperture(result)),
            Up = projection == Projection.TwoPoint ? Vec3.UnitZ : c.Up };
        return Translate(result, (ScreenOffset(c, 0, 0) - ScreenOffset(result, 0, 0)) * span);
    }

    public static CameraData Orient(CameraData c, Vec3 outward)
    {
        var axis = outward.Normalized();
        var up = Math.Abs(axis.Z) > .99999 ? new Vec3(0, Math.Sign(axis.Z), 0) : Vec3.UnitZ;
        var centre = c.Target + ScreenOffset(c, 0, 0) * Span(c);
        return ChangeProjection(c, Projection.Parallel) with
        {
            Target = centre, Eye = centre + axis * Math.Max(Span(c), (c.Eye - c.Target).Length),
            Up = up, LensShiftX = 0, LensShiftY = 0,
        };
    }

    /// <summary>How much taller than the frame a pane must look so the frame
    /// fits its width. 1 when the pane is at least as wide as the frame.</summary>
    public static double Overscan(double? frameAspect, double paneAspect) =>
        frameAspect is > 0 and var a && paneAspect > 0 && a > paneAspect ? a / paneAspect : 1;

    /// <summary>Scale the frame height about its own centre, keeping the pose.
    /// The core rejects a field of view of 179 degrees or more, so an extreme
    /// lens stops just short of it instead of failing the commit.</summary>
    public static CameraData Widen(CameraData c, double scale) => scale == 1 ? c : c with
    {
        FovYDeg = Math.Min(Math.Max(c.FovYDeg, 178.5), Math.Atan(scale * Math.Tan(c.FovYDeg * Math.PI / 360)) * 360 / Math.PI),
        OrthoHeight = c.OrthoHeight * scale,
        LensShiftX = c.LensShiftX / scale, LensShiftY = c.LensShiftY / scale,
    };

    public static CameraData Fit(CameraData c, Bounds3 bounds, double aspect)
    {
        var centre = bounds.Centre;
        var forward = Forward(c);
        var up = Up(c);
        var right = Right(c);
        double depth = 0, span = .0001, distance = .0001;
        // Fit every corner, including the near side of deep objects in perspective.
        for (int i = 0; i < 8; ++i)
        {
            var d = bounds.Corner(i) - centre;
            double size = 2.2 * Math.Max(Math.Abs(d.Dot(right)) / aspect, Math.Abs(d.Dot(up)));
            double z = d.Dot(forward);
            depth = Math.Max(depth, -z);
            span = Math.Max(span, size);
            if (c.Projection != Projection.Parallel)
                distance = Math.Max(distance, size / Aperture(c) - z);
        }
        distance = c.Projection == Projection.Parallel ? depth + span : Math.Max(distance, depth + .0001);
        return c with { Eye = centre - forward * distance, Target = centre, OrthoHeight = span,
            LensShiftX = 0, LensShiftY = 0, NearClip = 0, FarClip = 0 };
    }
}
