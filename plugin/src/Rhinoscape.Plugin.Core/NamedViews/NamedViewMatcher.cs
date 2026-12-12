namespace Rhinoscape.Plugin.Core.NamedViews;

/// <summary>Where a camera is and where it looks, in model units.</summary>
public readonly record struct CameraPose(Vec3 Location, Vec3 Direction, Vec3 Up, bool IsParallel);

/// <summary>One entry of the document's named view table.</summary>
/// <param name="Name">Display name in the Rhino document.</param>
/// <param name="Id">ViewInfo.NamedViewId, which may be empty in older files.</param>
/// <param name="Pose">Camera stored with this view.</param>
public sealed record NamedViewInfo(string Name, Guid Id, CameraPose Pose);

/// <summary>
/// Decides which named view the active viewport shows. Rhino has no "named view restored"
/// event, so a viewport counts as showing a named view while its camera (location, direction,
/// up, projection) equals the stored one. Restoring a named view sets exactly that camera; any
/// orbit, pan or dolly moves away from it. Lens and frustum are not compared, because Rhino
/// refits them to the target viewport's aspect on restore.
/// </summary>
public static class NamedViewMatcher
{
    /// <summary>Relative tolerance, bounded to 1e-6 through 0.01 model units even in georeferenced scenes.</summary>
    public const double RelativeLocationTolerance = 1e-9;
    /// <summary>1 - cos(angle): about 0.03° for direction, 0.08° for up.</summary>
    public const double DirectionTolerance = 1e-7;
    public const double UpTolerance = 1e-6;

    public static bool Matches(CameraPose a, CameraPose b)
    {
        if (a.IsParallel != b.IsParallel) return false;
        double scale = Math.Max(a.Location.Length, b.Location.Length);
        double tolerance = Math.Min(0.01, Math.Max(1e-6, RelativeLocationTolerance * scale));
        if ((a.Location - b.Location).Length > tolerance) return false;
        var da = a.Direction.Normalized(default);
        var db = b.Direction.Normalized(default);
        if (da == default || db == default || 1 - da.Dot(db) > DirectionTolerance) return false;
        // Up only matters perpendicular to the view direction (roll).
        var ua = (a.Up - da * a.Up.Dot(da)).Normalized(default);
        var ub = (b.Up - db * b.Up.Dot(db)).Normalized(default);
        if (ua == default || ub == default) return true;
        return 1 - ua.Dot(ub) <= UpTolerance;
    }

    /// <summary>Ambiguous poses require manual recall. Framing alone can distinguish two saved views.</summary>
    public static NamedViewInfo? Match(CameraPose camera, IReadOnlyList<NamedViewInfo> views)
    {
        NamedViewInfo? match = null;
        foreach (var view in views)
        {
            if (!Matches(camera, view.Pose)) continue;
            if (match != null) return null;
            match = view;
        }
        return match;
    }
}
