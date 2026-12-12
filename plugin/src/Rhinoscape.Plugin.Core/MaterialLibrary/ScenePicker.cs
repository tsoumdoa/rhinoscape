namespace Rhinoscape.Plugin.Core.MaterialLibrary;

/// <summary>The nearest instance a ray hits, and where.</summary>
public readonly record struct PickHit(ulong InstanceId, double Distance);

/// <summary>
/// Ray picking against the committed scene, i.e. exactly what the app renders (including section
/// cuts). Rays are in the app's scene space: metres, the space of instance transforms and camera.
/// Triangles are two-sided. Used for material drops on the app's viewport.
/// </summary>
public static class ScenePicker
{
    public static PickHit? Pick(SceneStore store, Vec3 origin, Vec3 direction)
    {
        if (store is null) throw new ArgumentNullException(nameof(store));
        PickHit? best = null;
        store.VisitCommittedInstances((instance, mesh) =>
        {
            if (!instance.Visible) return; // not rendered, so not droppable
            var t = Intersect(instance.Transform, mesh, origin, direction, best?.Distance ?? double.PositiveInfinity);
            if (t is { } d) best = new PickHit(instance.InstanceId, d);
        });
        return best;
    }

    /// <summary>True if every component is finite and the direction is non-zero.</summary>
    public static bool IsValidRay(Vec3 origin, Vec3 direction) =>
        Finite(origin) && Finite(direction) && direction.Length > 1e-12;

    /// <summary>
    /// Distance along the ray (in units of |direction|, world space) to the nearest hit on the
    /// instance closer than <paramref name="maxT"/>, or null.
    /// </summary>
    public static double? Intersect(double[] transform, MeshRecord mesh, Vec3 origin, Vec3 direction, double maxT)
    {
        if (!TryInvertAffine(transform, out var inv)) return null;
        // An affine map preserves the ray parameter: world o + t d  <->  local o' + t d'.
        var o = Matrix.TransformPoint(inv, origin);
        var d = new Vec3(
            inv[0] * direction.X + inv[1] * direction.Y + inv[2] * direction.Z,
            inv[4] * direction.X + inv[5] * direction.Y + inv[6] * direction.Z,
            inv[8] * direction.X + inv[9] * direction.Y + inv[10] * direction.Z);
        var p = mesh.Positions;
        if (!BoxHit(p, o, d, maxT)) return null;
        var idx = mesh.Indices;
        double best = maxT;
        bool hit = false;
        for (int k = 0; k + 2 < idx.Length; k += 3)
        {
            long a = idx[k] * 3L, b = idx[k + 1] * 3L, c = idx[k + 2] * 3L;
            if (a + 2 >= p.Length || b + 2 >= p.Length || c + 2 >= p.Length) continue;
            var t = Triangle(o, d, p[a], p[a + 1], p[a + 2], p[b], p[b + 1], p[b + 2], p[c], p[c + 1], p[c + 2]);
            if (t is { } v && v < best) { best = v; hit = true; }
        }
        return hit ? best : null;
    }

    // Möller–Trumbore, two-sided. Returns t > epsilon.
    private static double? Triangle(Vec3 o, Vec3 d,
        double ax, double ay, double az, double bx, double by, double bz, double cx, double cy, double cz)
    {
        double e1x = bx - ax, e1y = by - ay, e1z = bz - az;
        double e2x = cx - ax, e2y = cy - ay, e2z = cz - az;
        double px = d.Y * e2z - d.Z * e2y, py = d.Z * e2x - d.X * e2z, pz = d.X * e2y - d.Y * e2x;
        double det = e1x * px + e1y * py + e1z * pz;
        double scale = Math.Max(1e-300, Math.Sqrt((e1x * e1x + e1y * e1y + e1z * e1z) * (e2x * e2x + e2y * e2y + e2z * e2z)) * d.Length);
        if (Math.Abs(det) <= 1e-12 * scale) return null;
        double inv = 1.0 / det;
        double tx = o.X - ax, ty = o.Y - ay, tz = o.Z - az;
        double u = (tx * px + ty * py + tz * pz) * inv;
        if (u < 0 || u > 1) return null;
        double qx = ty * e1z - tz * e1y, qy = tz * e1x - tx * e1z, qz = tx * e1y - ty * e1x;
        double v = (d.X * qx + d.Y * qy + d.Z * qz) * inv;
        if (v < 0 || u + v > 1) return null;
        double t = (e2x * qx + e2y * qy + e2z * qz) * inv;
        return t > 1e-9 ? t : null;
    }

    /// <summary>Slab test against the mesh's local bounding box.</summary>
    private static bool BoxHit(float[] p, Vec3 o, Vec3 d, double maxT)
    {
        if (p.Length < 3) return false;
        double minX = double.MaxValue, minY = double.MaxValue, minZ = double.MaxValue;
        double maxX = double.MinValue, maxY = double.MinValue, maxZ = double.MinValue;
        for (int i = 0; i + 2 < p.Length; i += 3)
        {
            double x = p[i], y = p[i + 1], z = p[i + 2];
            if (x < minX) minX = x; if (x > maxX) maxX = x;
            if (y < minY) minY = y; if (y > maxY) maxY = y;
            if (z < minZ) minZ = z; if (z > maxZ) maxZ = z;
        }
        double t0 = 0, t1 = maxT;
        return Slab(o.X, d.X, minX, maxX, ref t0, ref t1) && Slab(o.Y, d.Y, minY, maxY, ref t0, ref t1) && Slab(o.Z, d.Z, minZ, maxZ, ref t0, ref t1);
    }

    private static bool Slab(double o, double d, double lo, double hi, ref double t0, ref double t1)
    {
        // Pad by a relative epsilon so flat meshes (zero-thickness boxes) still count as hit.
        double pad = 1e-9 * Math.Max(1, Math.Max(Math.Abs(lo), Math.Abs(hi)));
        lo -= pad; hi += pad;
        if (Math.Abs(d) < 1e-300) return o >= lo && o <= hi;
        double a = (lo - o) / d, b = (hi - o) / d;
        if (a > b) (a, b) = (b, a);
        if (a > t0) t0 = a;
        if (b < t1) t1 = b;
        return t0 <= t1;
    }

    /// <summary>Inverse of a row-major affine 4x4 (last row 0 0 0 1).</summary>
    internal static bool TryInvertAffine(double[] m, out double[] inv)
    {
        inv = Matrix.Identity();
        if (m is null || m.Length != 16) return false;
        double a = m[0], b = m[1], c = m[2], d = m[4], e = m[5], f = m[6], g = m[8], h = m[9], i = m[10];
        double A = e * i - f * h, B = -(d * i - f * g), C = d * h - e * g;
        double det = a * A + b * B + c * C;
        if (double.IsNaN(det) || Math.Abs(det) < 1e-300) return false;
        double r = 1.0 / det;
        double[] n =
        {
            A * r, -(b * i - c * h) * r, (b * f - c * e) * r,
            B * r, (a * i - c * g) * r, -(a * f - c * d) * r,
            C * r, -(a * h - b * g) * r, (a * e - b * d) * r,
        };
        double tx = m[3], ty = m[7], tz = m[11];
        inv = new[]
        {
            n[0], n[1], n[2], -(n[0] * tx + n[1] * ty + n[2] * tz),
            n[3], n[4], n[5], -(n[3] * tx + n[4] * ty + n[5] * tz),
            n[6], n[7], n[8], -(n[6] * tx + n[7] * ty + n[8] * tz),
            0, 0, 0, 1,
        };
        return true;
    }

    private static bool Finite(Vec3 v) => !(double.IsNaN(v.X) || double.IsInfinity(v.X) || double.IsNaN(v.Y) || double.IsInfinity(v.Y) || double.IsNaN(v.Z) || double.IsInfinity(v.Z));
}
