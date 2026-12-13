using Rhino.Geometry;
using Rhinoscape.Plugin.Core;

namespace Rhinoscape.Plugin;

internal static class SectionMeshing
{
    public static int[] Triangulate(Vec3[][] loops)
    {
        var points = new List<Point3d>();
        var lookup = new Dictionary<(float, float), int>();
        var boundaries = new int[loops.Length][];
        for (int i = 0; i < loops.Length; i++)
        {
            var loop = loops[i];
            int start = points.Count;
            boundaries[i] = Enumerable.Range(start, loop.Length).Concat(new[] { start }).ToArray();
            foreach (var p in loop)
            {
                var key = ((float)p.X, (float)p.Y);
                if (lookup.ContainsKey(key)) return Array.Empty<int>();
                lookup.Add(key, points.Count);
                points.Add(new Point3d(p.X, p.Y, 0));
            }
        }

        // Keep exactly the cut vertices. Rhino can reorder vertices, so map
        // its faces back to the original local positions, preserving seams.
        var edges = boundaries.Select(ids => ids.Select(k => points[k]).ToArray());
        using var mesh = Mesh.CreateFromTessellation(points, edges, Plane.WorldXY, false);
        if (mesh == null) return Array.Empty<int>();
        var map = new int[mesh.Vertices.Count];
        for (int i = 0; i < map.Length; i++)
        {
            var p = mesh.Vertices[i];
            if (!lookup.TryGetValue((p.X, p.Y), out map[i])) return Array.Empty<int>();
        }
        var result = new List<int>(mesh.Faces.Count * 3);
        foreach (var f in mesh.Faces)
        {
            result.Add(map[f.A]); result.Add(map[f.B]); result.Add(map[f.C]);
            if (f.IsQuad) { result.Add(map[f.A]); result.Add(map[f.C]); result.Add(map[f.D]); }
        }
        return result.ToArray();
    }
}
