namespace Rhinoscape.Plugin.Core;

/// <summary>Triangulate projected loops (outer first, then holes). Indices refer
/// to the concatenated input points. Return no triangles on invalid geometry.</summary>
public delegate int[] SectionMesher(Vec3[][] loops);

internal static class SectionCaps
{
    // Work from the remaining triangles. Shared edges cancel, including edges
    // already covered by an existing face exactly coincident with the cut.
    public static void Append(List<float> positions, List<float>? normals, List<float>? uvs,
        List<uint> indices, double[] plane, double eps, SectionMesher mesher)
    {
        Vec3 normal = new(-plane[0], -plane[1], -plane[2]);
        Vec3 Point(int i) => new(positions[3*i], positions[3*i+1], positions[3*i+2]);
        var weld = new Dictionary<Vec3, int>();
        var ids = new int[positions.Count / 3];
        for (int i = 0; i < ids.Length; i++)
        {
            var p = Point(i);
            if (Math.Abs(normal.Dot(p) - plane[3]) > eps) { ids[i] = -1; continue; }
            if (!weld.TryGetValue(p, out ids[i])) weld[p] = ids[i] = i;
        }
        var edges = new HashSet<(int, int)>();
        var coplanar = new HashSet<(int, int)>();
        for (int i = 0; i < indices.Count; i++)
        {
            int a = ids[indices[i]], b = ids[indices[i % 3 == 2 ? i - 2 : i + 1]];
            if (a < 0 || b < 0 || a == b) continue;
            var edge = a < b ? (a, b) : (b, a);
            int third = ids[indices[i % 3 == 0 ? i + 2 : i - 1]];
            if (third >= 0) coplanar.Add(edge);
            if (!edges.Add(edge)) edges.Remove(edge);
        }
        edges.ExceptWith(coplanar);
        var graph = new Dictionary<int, List<int>>();
        void Link(int a, int b)
        {
            if (!graph.TryGetValue(a, out var adjacent)) graph[a] = adjacent = new List<int>(2);
            adjacent.Add(b);
        }
        foreach (var (a, b) in edges.OrderBy(edge => edge.Item1).ThenBy(edge => edge.Item2)) { Link(a,b); Link(b,a); }

        Vec3 axis = Math.Abs(normal.X) < .8 ? new(1,0,0) : new(0,1,0);
        var u = normal.Cross(axis).Normalized(default);
        var v = normal.Cross(u);
        var loops = new List<Ring>();
        var seen = new HashSet<int>();
        foreach (int start in graph.Keys.OrderBy(x => x))
        {
            if (seen.Contains(start)) continue;
            var ring = new List<int>();
            int previous = -1, current = start;
            while (graph[current].Count == 2 && seen.Add(current))
            {
                ring.Add(current);
                var next = graph[current];
                int incoming = current;
                current = next[0] == previous ? next[1] : next[0];
                previous = incoming;
            }
            // Never invent a bridge across an open or branching section.
            if (current != start || ring.Count < 3) continue;
            var points = ring.Select(Point).ToArray();
            var flat = points.Select(p => new Vec3(p.Dot(u), p.Dot(v), 0)).ToArray();
            var loop = new Ring(points, flat);
            if (Math.Abs(loop.Area) > eps * eps) loops.Add(loop);
        }

        // Even nesting depths are solid. Triangulate each solid together with
        // its immediate holes, leaving deeper islands for the next pass.
        loops.Sort((a,b) => Math.Abs(b.Area).CompareTo(Math.Abs(a.Area)));
        for (int i = 0; i < loops.Count; i++)
        {
            var loop = loops[i];
            for (int j = i - 1; j >= 0; j--)
            {
                if (!loops[j].Contains(loop.Flat[0])) continue;
                loop.Depth = loops[j].Depth + 1;
                loops[j].Children.Add(loop);
                break;
            }
        }

        foreach (var outer in loops)
        {
            if ((outer.Depth & 1) != 0) continue;
            var group = new[] { outer }.Concat(outer.Children).ToArray();
            var xyz = group.SelectMany(r => r.Points).ToArray();
            var flat = group.SelectMany(r => r.Flat).ToArray();
            var triangles = mesher(group.Select(r => r.Flat).ToArray());
            if (triangles == null || triangles.Length == 0 || triangles.Length % 3 != 0 ||
                triangles.Any(k => k < 0 || k >= flat.Length)) continue;
            double expected = Math.Abs(outer.Area) - outer.Children.Sum(h => Math.Abs(h.Area));
            double covered = 0;
            var fill = new List<int>(triangles.Length);
            for (int i = 0; i < triangles.Length; i += 3)
            {
                int a = triangles[i], b = triangles[i+1], c = triangles[i+2];
                double area = (flat[b] - flat[a]).Cross(flat[c] - flat[a]).Z / 2;
                if (area == 0) continue;
                // Rhino constrains the edges but can also return the convex
                // hull outside a concavity and triangles inside a hole.
                var center = (flat[a] + flat[b] + flat[c]) * (1.0 / 3);
                if (!outer.Contains(center) || outer.Children.Any(h => h.Contains(center))) continue;
                fill.Add(a);
                fill.Add(area > 0 ? b : c);
                fill.Add(area > 0 ? c : b);
                covered += Math.Abs(area);
            }
            if (expected <= 0 || Math.Abs(covered - expected) > expected * 1e-5) continue;
            uint offset = (uint)(positions.Count / 3);
            for (int i = 0; i < xyz.Length; i++)
            {
                Add(positions, xyz[i]);
                if (normals != null) Add(normals, normal);
                if (uvs != null) { uvs.Add((float)flat[i].X); uvs.Add((float)flat[i].Y); }
            }
            foreach (int k in fill) indices.Add(offset + (uint)k);
        }
    }

    private static void Add(List<float> output, Vec3 p)
    {
        output.Add((float)p.X); output.Add((float)p.Y); output.Add((float)p.Z);
    }

    private sealed class Ring
    {
        public readonly Vec3[] Points, Flat;
        public readonly double Area;
        public int Depth;
        public readonly List<Ring> Children = new();
        public Ring(Vec3[] points, Vec3[] flat)
        {
            Points = points;
            Flat = flat;
            for (int i = 1; i + 1 < flat.Length; i++)
                Area += (flat[i] - flat[0]).Cross(flat[i+1] - flat[0]).Z / 2;
        }

        public bool Contains(Vec3 p)
        {
            bool inside = false;
            for (int i = 0, j = Flat.Length - 1; i < Flat.Length; j = i++)
            {
                var a = Flat[i]; var b = Flat[j];
                if ((a.Y > p.Y) != (b.Y > p.Y) && p.X < (b.X - a.X) * (p.Y - a.Y) / (b.Y - a.Y) + a.X)
                    inside = !inside;
            }
            return inside;
        }
    }
}
