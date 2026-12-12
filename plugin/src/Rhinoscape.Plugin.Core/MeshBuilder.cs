namespace Rhinoscape.Plugin.Core;

/// <summary>A mesh whose vertices are relative to <see cref="Origin"/> (model units, double precision).</summary>
public sealed record RebasedMesh(MeshRecord Mesh, Vec3 Origin);

/// <summary>Builds triangle <see cref="MeshRecord"/>s from Rhino-style mesh arrays.</summary>
public static class MeshBuilder
{
    /// <summary>
    /// Builds a triangle mesh from Rhino mesh data, positions as given (no rebasing).
    /// </summary>
    /// <param name="positions">xyz per vertex.</param>
    /// <param name="normals">xyz per vertex or null. Dropped if the length does not match positions.</param>
    /// <param name="uvs">uv per vertex or null. Dropped if the length does not match.</param>
    /// <param name="faces">4 indices per face (Rhino MeshFaceList.ToIntArray(false)); a face is a triangle when the 3rd and 4th index are equal.</param>
    /// <returns>The mesh, or null if it has no valid triangle.</returns>
    public static MeshRecord? FromRhinoFaces(float[] positions, float[]? normals, float[]? uvs, int[] faces)
    {
        if (positions is null) throw new ArgumentNullException(nameof(positions));
        var idx = Triangulate(positions.Length / 3, faces, i => new Vec3(positions[i * 3], positions[i * 3 + 1], positions[i * 3 + 2]));
        return idx == null ? null : Build(positions, normals, uvs, idx);
    }

    /// <summary>
    /// Builds a triangle mesh from double-precision positions, rebased to the centre of their
    /// bounding box so float32 keeps sub-millimetre precision far from the world origin. The
    /// returned <see cref="RebasedMesh.Origin"/> must be folded into the instance transform
    /// (SceneStore.SetMesh does that). Identical geometry at different places hashes to the same
    /// MeshId and is shared.
    /// </summary>
    public static RebasedMesh? FromRhinoFacesRebased(double[] positions, float[]? normals, float[]? uvs, int[] faces)
    {
        if (positions is null) throw new ArgumentNullException(nameof(positions));
        int vc = positions.Length / 3;
        if (vc == 0) return null;
        double minX = double.MaxValue, minY = double.MaxValue, minZ = double.MaxValue;
        double maxX = double.MinValue, maxY = double.MinValue, maxZ = double.MinValue;
        for (int i = 0; i < vc; i++)
        {
            double x = positions[i * 3], y = positions[i * 3 + 1], z = positions[i * 3 + 2];
            if (x < minX) minX = x; if (x > maxX) maxX = x;
            if (y < minY) minY = y; if (y > maxY) maxY = y;
            if (z < minZ) minZ = z; if (z > maxZ) maxZ = z;
        }
        var origin = new Vec3((minX + maxX) * 0.5, (minY + maxY) * 0.5, (minZ + maxZ) * 0.5);
        var local = new float[vc * 3];
        for (int i = 0; i < vc; i++)
        {
            local[i * 3] = (float)(positions[i * 3] - origin.X);
            local[i * 3 + 1] = (float)(positions[i * 3 + 1] - origin.Y);
            local[i * 3 + 2] = (float)(positions[i * 3 + 2] - origin.Z);
        }
        var idx = Triangulate(vc, faces, i => new Vec3(positions[i * 3], positions[i * 3 + 1], positions[i * 3 + 2]));
        return idx == null ? null : new RebasedMesh(Build(local, normals, uvs, idx), origin);
    }

    internal static MeshRecord Build(float[] positions, float[]? normals, float[]? uvs, uint[] indices)
    {
        int vc = positions.Length / 3;
        if (normals != null && normals.Length != vc * 3) normals = null;
        if (uvs != null && uvs.Length != vc * 2) uvs = null;
        var data = new Rhinoscape.Protocol.MeshData(positions, indices, normals, uvs);
        return new MeshRecord(Rhinoscape.Protocol.MeshHasher.Compute(data), data);
    }

    /// <summary>
    /// Triangulates Rhino faces. Quads are split along a diagonal whose two triangles both face
    /// the same way as the quad (Newell normal), which is the interior diagonal of a concave quad;
    /// when both diagonals qualify the shorter one is used (A-C on ties), avoiding slivers on
    /// non-planar quads. Faces with out-of-range indices and triangles with repeated vertices are skipped.
    /// </summary>
    private static uint[]? Triangulate(int vc, int[] faces, Func<int, Vec3> p)
    {
        if (faces is null) throw new ArgumentNullException(nameof(faces));
        var idx = new List<uint>(faces.Length / 4 * 6);
        for (int f = 0; f + 3 < faces.Length; f += 4)
        {
            int a = faces[f], b = faces[f + 1], c = faces[f + 2], d = faces[f + 3];
            if (!InRange(a, vc) || !InRange(b, vc) || !InRange(c, vc) || !InRange(d, vc)) continue;
            if (c == d) { AddTri(idx, a, b, c); continue; }

            Vec3 A = p(a), B = p(b), C = p(c), D = p(d);
            var n = Newell(A, B, C, D);
            bool acOk = Faces(A, B, C, n) && Faces(A, C, D, n);
            bool bdOk = Faces(A, B, D, n) && Faces(B, C, D, n);
            bool useAc = acOk == bdOk
                ? (C - A).Dot(C - A) <= (D - B).Dot(D - B) // both fine (convex) or neither (degenerate): shorter
                : acOk;
            if (useAc) { AddTri(idx, a, b, c); AddTri(idx, a, c, d); }
            else { AddTri(idx, a, b, d); AddTri(idx, b, c, d); }
        }
        return idx.Count == 0 ? null : idx.ToArray();
    }

    private static Vec3 Newell(Vec3 a, Vec3 b, Vec3 c, Vec3 d)
    {
        var v = new[] { a, b, c, d };
        double x = 0, y = 0, z = 0;
        for (int i = 0; i < 4; i++)
        {
            var cur = v[i]; var next = v[(i + 1) % 4];
            x += (cur.Y - next.Y) * (cur.Z + next.Z);
            y += (cur.Z - next.Z) * (cur.X + next.X);
            z += (cur.X - next.X) * (cur.Y + next.Y);
        }
        return new Vec3(x, y, z);
    }

    private static bool Faces(Vec3 a, Vec3 b, Vec3 c, Vec3 n) => (b - a).Cross(c - a).Dot(n) > 0;

    private static bool InRange(int i, int count) => i >= 0 && i < count;

    private static void AddTri(List<uint> idx, int a, int b, int c)
    {
        if (a == b || b == c || a == c) return;
        idx.Add((uint)a); idx.Add((uint)b); idx.Add((uint)c);
    }
}
