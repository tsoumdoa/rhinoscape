namespace Rhinoscape.App.Scene;

/// <summary>Procedural meshes for the demo scene and tests.</summary>
public static class MeshFactory
{
    /// <summary>A flat square on z=0 centred on the origin, normal +Z.</summary>
    public static MeshData Ground(float size)
    {
        float h = size / 2;
        return new MeshData(
            Positions: [-h, -h, 0, h, -h, 0, h, h, 0, -h, h, 0],
            Indices: [0, 1, 2, 0, 2, 3],
            Normals: [0, 0, 1, 0, 0, 1, 0, 0, 1, 0, 0, 1],
            Uvs: [0, 0, size, 0, size, size, 0, size]);
    }

    /// <summary>Unit box spanning x,y in [-0.5, 0.5] and z in [0, 1] (sits on the ground), flat normals.</summary>
    public static MeshData Box()
    {
        var pos = new List<float>(72);
        var nrm = new List<float>(72);
        var uv = new List<float>(48);
        var idx = new List<uint>(36);
        void Face(float nx, float ny, float nz, (float, float, float) a, (float, float, float) b, (float, float, float) c, (float, float, float) d)
        {
            uint baseIndex = (uint)(pos.Count / 3);
            foreach (var (x, y, z) in new[] { a, b, c, d })
            {
                pos.Add(x); pos.Add(y); pos.Add(z);
                nrm.Add(nx); nrm.Add(ny); nrm.Add(nz);
            }
            uv.AddRange([0, 0, 1, 0, 1, 1, 0, 1]);
            idx.AddRange([baseIndex, baseIndex + 1, baseIndex + 2, baseIndex, baseIndex + 2, baseIndex + 3]);
        }
        const float l = -0.5f, r = 0.5f, b0 = 0f, t = 1f;
        Face(0, 0, 1, (l, l, t), (r, l, t), (r, r, t), (l, r, t));     // top
        Face(0, 0, -1, (l, r, b0), (r, r, b0), (r, l, b0), (l, l, b0)); // bottom
        Face(0, -1, 0, (l, l, b0), (r, l, b0), (r, l, t), (l, l, t));   // front (-Y)
        Face(0, 1, 0, (r, r, b0), (l, r, b0), (l, r, t), (r, r, t));    // back (+Y)
        Face(1, 0, 0, (r, l, b0), (r, r, b0), (r, r, t), (r, l, t));    // right (+X)
        Face(-1, 0, 0, (l, r, b0), (l, l, b0), (l, l, t), (l, r, t));   // left (-X)
        return new MeshData(pos.ToArray(), idx.ToArray(), nrm.ToArray(), uv.ToArray());
    }

    /// <summary>Icosphere of radius 0.5 centred at (0,0,0.5) so it rests on z=0. Smooth normals.</summary>
    public static MeshData Icosphere(int subdivisions = 2)
    {
        float p = (1f + MathF.Sqrt(5f)) / 2f;
        var verts = new List<(float X, float Y, float Z)>
        {
            (-1, p, 0), (1, p, 0), (-1, -p, 0), (1, -p, 0),
            (0, -1, p), (0, 1, p), (0, -1, -p), (0, 1, -p),
            (p, 0, -1), (p, 0, 1), (-p, 0, -1), (-p, 0, 1),
        };
        for (int i = 0; i < verts.Count; i++) verts[i] = Norm(verts[i]);
        var faces = new List<(uint A, uint B, uint C)>
        {
            (0, 11, 5), (0, 5, 1), (0, 1, 7), (0, 7, 10), (0, 10, 11),
            (1, 5, 9), (5, 11, 4), (11, 10, 2), (10, 7, 6), (7, 1, 8),
            (3, 9, 4), (3, 4, 2), (3, 2, 6), (3, 6, 8), (3, 8, 9),
            (4, 9, 5), (2, 4, 11), (6, 2, 10), (8, 6, 7), (9, 8, 1),
        };
        for (int s = 0; s < subdivisions; s++)
        {
            var cache = new Dictionary<(uint, uint), uint>();
            uint Mid(uint a, uint b)
            {
                var key = a < b ? (a, b) : (b, a);
                if (cache.TryGetValue(key, out var m)) return m;
                var (ax, ay, az) = verts[(int)a];
                var (bx, by, bz) = verts[(int)b];
                verts.Add(Norm(((ax + bx) / 2, (ay + by) / 2, (az + bz) / 2)));
                m = (uint)(verts.Count - 1);
                cache[key] = m;
                return m;
            }
            var next = new List<(uint, uint, uint)>(faces.Count * 4);
            foreach (var (a, b, c) in faces)
            {
                uint ab = Mid(a, b), bc = Mid(b, c), ca = Mid(c, a);
                next.Add((a, ab, ca)); next.Add((b, bc, ab)); next.Add((c, ca, bc)); next.Add((ab, bc, ca));
            }
            faces = next;
        }
        var positions = new float[verts.Count * 3];
        var normals = new float[verts.Count * 3];
        for (int i = 0; i < verts.Count; i++)
        {
            var (x, y, z) = verts[i];
            normals[i * 3] = x; normals[i * 3 + 1] = y; normals[i * 3 + 2] = z;
            positions[i * 3] = x * 0.5f; positions[i * 3 + 1] = y * 0.5f; positions[i * 3 + 2] = z * 0.5f + 0.5f;
        }
        var indices = new uint[faces.Count * 3];
        for (int i = 0; i < faces.Count; i++)
        {
            indices[i * 3] = faces[i].A; indices[i * 3 + 1] = faces[i].B; indices[i * 3 + 2] = faces[i].C;
        }
        return new MeshData(positions, indices, normals);

        static (float, float, float) Norm((float X, float Y, float Z) v)
        {
            float l = MathF.Sqrt(v.X * v.X + v.Y * v.Y + v.Z * v.Z);
            return (v.X / l, v.Y / l, v.Z / l);
        }
    }
}
