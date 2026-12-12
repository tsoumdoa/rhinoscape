namespace Rhinoscape.Plugin.Core;

/// <summary>
/// One infinite section (clipping) plane in model space, model units, exactly as Rhino stores a
/// ClippingPlaneSurface: <see cref="Normal"/> is the plane's Z axis, the direction of the arrow
/// Rhino draws on the clipping plane.
/// <para>
/// Side convention (openNURBS ON_ClippingPlaneInfo: "a point P is visible if
/// m_plane_equation.ValueAt(P) &lt;= 0", the plane equation being built from the plane's Z axis):
/// geometry on the side the normal points to is removed, geometry behind the plane (opposite the
/// normal) and on the plane is kept. <see cref="KeepsNormalSide"/> is the single switch if a live
/// Rhino comparison ever shows the opposite.
/// </para>
/// </summary>
public readonly record struct SectionPlane(Vec3 Origin, Vec3 Normal)
{
    /// <summary>False: Rhino keeps the half-space behind the arrow (see the type summary).</summary>
    public const bool KeepsNormalSide = false;

    /// <summary>A usable plane: finite origin and a non-zero normal.</summary>
    public bool IsValid =>
        IsFinite(Origin) && IsFinite(Normal) && Normal.Length > 1e-12;

    /// <summary>
    /// The kept half-space as a plane equation (a, b, c, d) in model space with a unit normal:
    /// a point P is kept when a*Px + b*Py + c*Pz + d &gt;= 0.
    /// </summary>
    public double[] KeptEquation()
    {
        var n = Normal.Normalized(new Vec3(0, 0, 1));
        if (!KeepsNormalSide) n = -n;
        return new[] { n.X, n.Y, n.Z, -n.Dot(Origin) };
    }

    private static bool IsFinite(Vec3 v) => !double.IsNaN(v.X + v.Y + v.Z) && !double.IsInfinity(v.X + v.Y + v.Z);
}

public enum SectionClipKind
{
    /// <summary>The whole mesh is on the kept side: use (and share) the original mesh.</summary>
    Keep,
    /// <summary>The whole mesh is on the removed side: the instance disappears.</summary>
    Drop,
    /// <summary>The plane cuts the mesh: use <see cref="SectionClipResult.Mesh"/>.</summary>
    Clipped,
}

public readonly record struct SectionClipResult(SectionClipKind Kind, MeshRecord? Mesh)
{
    public static readonly SectionClipResult Keep = new(SectionClipKind.Keep, null);
    public static readonly SectionClipResult Drop = new(SectionClipKind.Drop, null);
}

/// <summary>Axis-aligned bounds of a mesh's local positions.</summary>
public readonly record struct MeshBounds(Vec3 Min, Vec3 Max)
{
    public static MeshBounds Of(MeshRecord mesh)
    {
        var p = mesh.Positions;
        if (p.Length < 3) return new MeshBounds(default, default);
        double minX = p[0], minY = p[1], minZ = p[2], maxX = minX, maxY = minY, maxZ = minZ;
        for (int i = 3; i + 2 < p.Length; i += 3)
        {
            double x = p[i], y = p[i + 1], z = p[i + 2];
            if (x < minX) minX = x; else if (x > maxX) maxX = x;
            if (y < minY) minY = y; else if (y > maxY) maxY = y;
            if (z < minZ) minZ = z; else if (z > maxZ) maxZ = z;
        }
        return new MeshBounds(new Vec3(minX, minY, minZ), new Vec3(maxX, maxY, maxZ));
    }

    public double Diagonal => (Max - Min).Length;
}

/// <summary>
/// Cuts triangle meshes with one <see cref="SectionPlane"/>, per instance, in the mesh's local
/// frame so instanced (block) meshes keep their transform and float precision. Cut triangles are
/// re-triangulated; vertices created on cut edges interpolate position, normal (renormalised) and
/// UV, and are shared between the two triangles of an edge so the cut stays watertight. No caps
/// are generated: a cut solid renders as an open shell, like Rhino's shaded clipping.
/// </summary>
public static class SectionClipper
{
    /// <summary>Vertices closer than this fraction of the mesh's bounding diagonal count as on the plane (and are kept).</summary>
    public const double RelativeTolerance = 1e-6;

    /// <summary>
    /// The kept half-space in the mesh's local frame, normalised to a unit normal, or null if the
    /// transform collapses it (degenerate transform: nothing sensible to clip against).
    /// <paramref name="meshToModel"/> maps mesh-local positions to model space (row-major, column
    /// vectors, model units: instance transform times the rebase translation).
    /// </summary>
    public static double[]? LocalEquation(double[] meshToModel, SectionPlane plane)
    {
        if (meshToModel is null || meshToModel.Length != 16) throw new ArgumentException("Transform must have 16 elements.", nameof(meshToModel));
        var e = plane.KeptEquation();
        // world: e . (M * [x 1]) = (e^T M) . [x 1]  -> local equation is the row vector e times M.
        var l = new double[4];
        for (int j = 0; j < 4; j++)
            l[j] = e[0] * meshToModel[j] + e[1] * meshToModel[4 + j] + e[2] * meshToModel[8 + j] + e[3] * meshToModel[12 + j];
        double len = Math.Sqrt(l[0] * l[0] + l[1] * l[1] + l[2] * l[2]);
        if (!(len > 1e-300) || double.IsInfinity(len)) return null;
        for (int j = 0; j < 4; j++) l[j] /= len;
        return l;
    }

    /// <summary>Clips one instance's mesh. <paramref name="bounds"/> (optional, cached by the caller) gives a fast keep/drop answer.</summary>
    public static SectionClipResult Clip(MeshRecord mesh, double[] meshToModel, SectionPlane plane, MeshBounds? bounds = null)
    {
        var eq = LocalEquation(meshToModel, plane);
        return eq == null ? SectionClipResult.Keep : ClipLocal(mesh, eq, bounds ?? MeshBounds.Of(mesh));
    }

    /// <summary>Clips with a local, unit-normal equation (kept where a*x + b*y + c*z + d &gt;= 0).</summary>
    public static SectionClipResult ClipLocal(MeshRecord mesh, double[] eq, MeshBounds bounds)
    {
        double eps = RelativeTolerance * Math.Max(bounds.Diagonal, 1e-9);

        // Fast path: all eight bounding-box corners on one side.
        double sMin = double.MaxValue, sMax = double.MinValue;
        for (int c = 0; c < 8; c++)
        {
            double x = (c & 1) == 0 ? bounds.Min.X : bounds.Max.X;
            double y = (c & 2) == 0 ? bounds.Min.Y : bounds.Max.Y;
            double z = (c & 4) == 0 ? bounds.Min.Z : bounds.Max.Z;
            double s = eq[0] * x + eq[1] * y + eq[2] * z + eq[3];
            if (s < sMin) sMin = s;
            if (s > sMax) sMax = s;
        }
        if (sMin >= -eps) return SectionClipResult.Keep;
        if (sMax < -eps) return SectionClipResult.Drop;

        var p = mesh.Positions;
        var n = mesh.Normals;
        var uv = mesh.Uvs;
        int vc = p.Length / 3;
        var s0 = new double[vc];
        bool anyOut = false, anyIn = false;
        for (int i = 0; i < vc; i++)
        {
            double s = eq[0] * p[i * 3] + eq[1] * p[i * 3 + 1] + eq[2] * p[i * 3 + 2] + eq[3];
            if (Math.Abs(s) <= eps) s = 0; // on the plane: kept, never split against
            s0[i] = s;
            if (s < 0) anyOut = true; else anyIn = true;
        }
        if (!anyOut) return SectionClipResult.Keep;
        if (!anyIn) return SectionClipResult.Drop;

        var b = new Builder(p, n, uv, s0);
        var idx = mesh.Indices;
        bool changed = false;
        var poly = new int[4];
        for (int t = 0; t + 2 < idx.Length; t += 3)
        {
            int a = (int)idx[t], bb = (int)idx[t + 1], c = (int)idx[t + 2];
            bool ia = s0[a] >= 0, ib = s0[bb] >= 0, ic = s0[c] >= 0;
            if (ia && ib && ic) { b.Triangle(b.Original(a), b.Original(bb), b.Original(c)); continue; }
            changed = true;
            if (!ia && !ib && !ic) continue;

            // Sutherland-Hodgman against one plane: a triangle becomes a triangle or a quad.
            int count = 0;
            int[] tri = { a, bb, c };
            for (int k = 0; k < 3; k++)
            {
                int u = tri[k], v = tri[(k + 1) % 3];
                double su = s0[u], sv = s0[v];
                if (su >= 0) poly[count++] = b.Original(u);
                if ((su > 0 && sv < 0) || (su < 0 && sv > 0)) poly[count++] = b.OnEdge(u, v);
            }
            for (int k = 1; k + 1 < count; k++) b.Triangle(poly[0], poly[k], poly[k + 1]);
        }
        if (!changed) return SectionClipResult.Keep; // vertices outside but unused by any triangle
        return b.TriangleCount == 0 ? SectionClipResult.Drop : new SectionClipResult(SectionClipKind.Clipped, b.Build());
    }

    private sealed class Builder
    {
        private readonly float[] _p;
        private readonly float[]? _n, _uv;
        private readonly double[] _s;
        private readonly int[] _remap;
        private readonly Dictionary<long, int> _edges = new();
        private readonly List<float> _outP = new(), _outN = new(), _outUv = new();
        private readonly List<uint> _outIdx = new();

        public Builder(float[] p, float[]? n, float[]? uv, double[] s)
        {
            _p = p; _s = s;
            int vc = p.Length / 3;
            _n = n != null && n.Length == vc * 3 ? n : null;
            _uv = uv != null && uv.Length == vc * 2 ? uv : null;
            _remap = new int[vc];
            for (int i = 0; i < vc; i++) _remap[i] = -1;
        }

        public int TriangleCount => _outIdx.Count / 3;

        public int Original(int i)
        {
            if (_remap[i] >= 0) return _remap[i];
            int o = _outP.Count / 3;
            _outP.Add(_p[i * 3]); _outP.Add(_p[i * 3 + 1]); _outP.Add(_p[i * 3 + 2]);
            if (_n != null) { _outN.Add(_n[i * 3]); _outN.Add(_n[i * 3 + 1]); _outN.Add(_n[i * 3 + 2]); }
            if (_uv != null) { _outUv.Add(_uv[i * 2]); _outUv.Add(_uv[i * 2 + 1]); }
            return _remap[i] = o;
        }

        /// <summary>The cut vertex on edge u-v, computed from the lower index so both neighbouring triangles get the same bits.</summary>
        public int OnEdge(int u, int v)
        {
            int lo = Math.Min(u, v), hi = Math.Max(u, v);
            long key = ((long)lo << 32) | (uint)hi;
            if (_edges.TryGetValue(key, out var existing)) return existing;
            double t = _s[lo] / (_s[lo] - _s[hi]);
            int o = _outP.Count / 3;
            for (int k = 0; k < 3; k++) _outP.Add(Lerp(_p[lo * 3 + k], _p[hi * 3 + k], t));
            if (_n != null)
            {
                double x = Lerp(_n[lo * 3], _n[hi * 3], t), y = Lerp(_n[lo * 3 + 1], _n[hi * 3 + 1], t), z = Lerp(_n[lo * 3 + 2], _n[hi * 3 + 2], t);
                double len = Math.Sqrt(x * x + y * y + z * z);
                if (len > 1e-12) { x /= len; y /= len; z /= len; }
                else { x = _n[lo * 3]; y = _n[lo * 3 + 1]; z = _n[lo * 3 + 2]; } // opposite normals: keep one
                _outN.Add((float)x); _outN.Add((float)y); _outN.Add((float)z);
            }
            if (_uv != null) { _outUv.Add(Lerp(_uv[lo * 2], _uv[hi * 2], t)); _outUv.Add(Lerp(_uv[lo * 2 + 1], _uv[hi * 2 + 1], t)); }
            _edges[key] = o;
            return o;
        }

        public void Triangle(int a, int b, int c)
        {
            if (a == b || b == c || a == c) return;
            _outIdx.Add((uint)a); _outIdx.Add((uint)b); _outIdx.Add((uint)c);
        }

        public MeshRecord Build() =>
            MeshBuilder.Build(_outP.ToArray(), _n != null ? _outN.ToArray() : null, _uv != null ? _outUv.ToArray() : null, _outIdx.ToArray());

        private static float Lerp(float a, float b, double t) => (float)(a + (b - (double)a) * t);
    }
}
