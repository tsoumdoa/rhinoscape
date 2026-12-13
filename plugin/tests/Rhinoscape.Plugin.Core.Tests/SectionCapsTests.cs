using Rhinoscape.Plugin.Core;

namespace Rhinoscape.Plugin.Core.Tests;

public class SectionCapsTests
{
    // Each side has its own vertices, including the seam at each corner.
    private static MeshRecord Shell(params float[] radii)
    {
        var p = new List<float>();
        var faces = new List<int>();
        foreach (float r in radii)
        {
            var corners = new[] { (-r,-r), (r,-r), (r,r), (-r,r), (-r,-r) };
            for (int j = 0; j < 4; j++)
            {
                int first = p.Count / 3;
                var (x,y) = corners[j];
                var (a,b) = corners[j+1];
                p.AddRange(new float[] { x,y,-1, a,b,-1, a,b,1, x,y,1 });
                faces.AddRange(new[] { first, first+1, first+2, first+3 });
            }
        }
        return MeshBuilder.FromRhinoFaces(p.ToArray(), new float[p.Count], new float[p.Count / 3 * 2],
            faces.ToArray())!;
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    public void Cap_welds_seams_and_faces_the_removed_half_space(int sign)
    {
        var plane = new SectionPlane(default, new(0, 0, sign));
        var input = Shell(1);
        var raw = SectionClipper.Clip(input, Matrix.Identity(), plane).Mesh!;
        var capped = SectionClipper.Clip(input, Matrix.Identity(), plane, mesher: loops =>
        {
            var loop = Assert.Single(loops);
            Assert.Equal(8, loop.Length);
            // A fan starting at a corner includes two degenerate triangles.
            int k = Array.FindIndex(loop, p => Math.Abs(p.X) == 1 && Math.Abs(p.Y) == 1);
            return Enumerable.Range(1, 6).SelectMany(i => new[] { k, (k+i+1)%8, (k+i)%8 }).ToArray();
        }).Mesh!;
        Assert.Equal(raw.VertexCount + 8, capped.VertexCount);
        Assert.Equal(raw.Indices.Length + 12, capped.Indices.Length);
        Assert.Equal(3 * (int)capped.VertexCount, capped.Normals!.Length);
        Assert.Equal(2 * (int)capped.VertexCount, capped.Uvs!.Length);
        Vec3 At(uint k) => new(capped.Positions[3*k], capped.Positions[3*k+1], capped.Positions[3*k+2]);
        double area = 0;
        for (int i = raw.Indices.Length; i < capped.Indices.Length; i += 3)
        {
            uint id = capped.Indices[i];
            Assert.Equal(-sign, capped.Normals[3*id+2]);
            var p = At(id);
            var n = (At(capped.Indices[i+1]) - p).Cross(At(capped.Indices[i+2]) - p);
            Assert.True(n.Z * sign < 0);
            area += n.Length / 2;
        }
        Assert.Equal(4, area, 5);
    }

    [Fact]
    public void Holes_travel_with_their_parent_and_nested_islands_are_separate()
    {
        var groups = new List<int>();
        var plane = new SectionPlane(default, new(0, 0, -1));
        var shell = Shell(3, 2, 1);
        var raw = SectionClipper.Clip(shell, Matrix.Identity(), plane).Mesh!;
        var result = SectionClipper.Clip(shell, Matrix.Identity(), plane, mesher: loops =>
        {
            groups.Add(loops.Length);
            return new[] { 0, 1, 2 }; // incomplete tessellation must be discarded
        }).Mesh!;
        Assert.Equal(new[] { 2, 1 }, groups);
        Assert.Equal(raw.MeshId, result.MeshId);
    }

    [Fact]
    public void Interior_hole_is_empty_even_if_the_mesher_includes_the_hole_faces()
    {
        var plane = new SectionPlane(default, new(0, 0, -1));
        var shell = Shell(3, 1);
        var raw = SectionClipper.Clip(shell, Matrix.Identity(), plane).Mesh!;
        var result = SectionClipper.Clip(shell, Matrix.Identity(), plane, mesher: loops =>
        {
            var flat = loops.SelectMany(l => l).ToArray();
            int[] Corners(int radius) => Enumerable.Range(0, flat.Length)
                .Where(i => Math.Abs(flat[i].X) == radius && Math.Abs(flat[i].Y) == radius)
                .OrderBy(i => Math.Atan2(flat[i].Y, flat[i].X)).ToArray();
            int[] a = Corners(3), b = Corners(1);
            var faces = new List<int> { b[0], b[1], b[2], b[0], b[2], b[3] };
            for (int i = 0; i < 4; i++)
            {
                int j = (i + 1) % 4;
                faces.AddRange(new[] { a[i], a[j], b[j], a[i], b[j], b[i] });
            }
            return faces.ToArray();
        }).Mesh!;
        Assert.Equal(raw.Indices.Length + 24, result.Indices.Length);
    }

    [Fact]
    public void Open_wall_is_left_open()
    {
        var plane = new SectionPlane(default, new(0, 0, -1));
        SectionClipper.Clip(SectionClipperTests.Wall(), Matrix.Identity(), plane,
            mesher: _ => throw new Exception("Open edge was incorrectly capped."));
    }
}
