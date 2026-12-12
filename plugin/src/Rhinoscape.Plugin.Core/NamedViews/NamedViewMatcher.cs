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
    /// <summary>Location tolerance relative to the camera's distance from the origin (and at least this many model units).</summary>
    public const double RelativeLocationTolerance = 1e-6;
    /// <summary>1 - cos(angle): about 0.03° for direction, 0.08° for up.</summary>
    public const double DirectionTolerance = 1e-7;
    public const double UpTolerance = 1e-6;

    public static bool Matches(CameraPose a, CameraPose b)
    {
        if (a.IsParallel != b.IsParallel) return false;
        double scale = Math.Max(1.0, Math.Max(a.Location.Length, b.Location.Length));
        if ((a.Location - b.Location).Length > RelativeLocationTolerance * scale) return false;
        var da = a.Direction.Normalized(default);
        var db = b.Direction.Normalized(default);
        if (da == default || db == default || 1 - da.Dot(db) > DirectionTolerance) return false;
        // Up only matters perpendicular to the view direction (roll).
        var ua = (a.Up - da * a.Up.Dot(da)).Normalized(default);
        var ub = (b.Up - db * b.Up.Dot(db)).Normalized(default);
        if (ua == default || ub == default) return true;
        return 1 - ua.Dot(ub) <= UpTolerance;
    }

    /// <summary>
    /// The named view the camera shows, or null. If several match (duplicated views), the first
    /// one for which <paramref name="preferred"/> is true wins, else the first in table order.
    /// </summary>
    public static NamedViewInfo? Match(CameraPose camera, IReadOnlyList<NamedViewInfo> views, Func<NamedViewInfo, bool>? preferred = null)
    {
        NamedViewInfo? first = null;
        foreach (var v in views)
        {
            if (!Matches(camera, v.Pose)) continue;
            if (preferred == null || preferred(v)) return v;
            first ??= v;
        }
        return first;
    }
}
