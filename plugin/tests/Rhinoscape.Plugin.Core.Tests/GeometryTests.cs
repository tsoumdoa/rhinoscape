using Rhinoscape.Plugin.Core;

namespace Rhinoscape.Plugin.Core.Tests;

public class UnitTests
{
    [Theory]
    [InlineData(2, 0.001)]   // Millimeters
    [InlineData(3, 0.01)]    // Centimeters
    [InlineData(4, 1.0)]     // Meters
    [InlineData(8, 0.0254)]  // Inches
    [InlineData(9, 0.3048)]  // Feet
    public void Known_unit_systems_convert_to_metres(int rhinoUnitSystem, double expected)
    {
        Assert.Equal(expected, Units.MetresPerUnit(rhinoUnitSystem)!.Value, 12);
    }

    [Theory]
    [InlineData(0)]   // None
    [InlineData(11)]  // CustomUnits
    [InlineData(255)] // Unset
    public void Custom_and_unset_units_defer_to_rhino(int code) => Assert.Null(Units.MetresPerUnit(code));

    [Fact]
    public void PreScale_folds_unit_scale_into_rotation_and_translation()
    {
        // 90 degrees about Z, then translate by (1000, 0, 500) model units (mm).
        double[] m = { 0, -1, 0, 1000, 1, 0, 0, 0, 0, 0, 1, 500, 0, 0, 0, 1 };
        var s = Matrix.PreScale(m, 0.001);
        var p = Matrix.TransformPoint(s, new Vec3(2000, 0, 0)); // 2 m along X before rotation
        Assert.Equal(1.0, p.X, 12);
        Assert.Equal(2.0, p.Y, 12);
        Assert.Equal(0.5, p.Z, 12);
        Assert.Equal(new double[] { 0, 0, 0, 1 }, s.Skip(12).ToArray()); // projective row untouched
        Assert.Equal(1000, m[3]); // input not modified
    }

    [Fact]
    public void PreScale_equals_scale_matrix_times_transform()
    {
        double[] m = { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 0, 0, 0, 1 };
        double[] scale = { 0.3048, 0, 0, 0, 0, 0.3048, 0, 0, 0, 0, 0.3048, 0, 0, 0, 0, 1 };
        Assert.Equal(Matrix.Multiply(scale, m), Matrix.PreScale(m, 0.3048));
    }

    [Fact]
    public void Srgb_to_linear_matches_reference_points()
    {
        Assert.Equal(0f, ColorSpace.SrgbToLinear(0f));
        Assert.Equal(1f, ColorSpace.SrgbToLinear(1f), 5);
        Assert.Equal(0.21404f, ColorSpace.SrgbToLinear(0.5f), 4);
        Assert.Equal(0.04045f / 12.92f, ColorSpace.SrgbToLinear(0.04045f), 6);
    }
}

public class MeshBuilderTests
{
    // Unit square, CCW, z = 0.
    private static readonly float[] Square = { 0, 0, 0, 1, 0, 0, 1, 1, 0, 0, 1, 0 };

    [Fact]
    public void Quad_becomes_two_triangles_with_same_winding()
    {
        var m = MeshBuilder.FromRhinoFaces(Square, null, null, new[] { 0, 1, 2, 3 })!;
        Assert.Equal(2u, m.TriangleCount);
        Assert.Equal(new uint[] { 0, 1, 2, 0, 2, 3 }, m.Indices);
        foreach (var n in TriangleNormals(m)) Assert.True(n.Z > 0); // both keep the quad's orientation
    }

    [Fact]
    public void Triangle_face_has_repeated_last_index()
    {
        var m = MeshBuilder.FromRhinoFaces(Square, null, null, new[] { 0, 1, 2, 2 })!;
        Assert.Equal(new uint[] { 0, 1, 2 }, m.Indices);
    }

    [Fact]
    public void Quad_splits_along_shorter_diagonal()
    {
        // Kite: B-D diagonal (length 1) is much shorter than A-C (length 4).
        float[] kite = { 0, 0, 0, 2, -0.5f, 0, 4, 0, 0, 2, 0.5f, 0 };
        var m = MeshBuilder.FromRhinoFaces(kite, null, null, new[] { 0, 1, 2, 3 })!;
        Assert.Equal(new uint[] { 0, 1, 3, 1, 2, 3 }, m.Indices);
        foreach (var n in TriangleNormals(m)) Assert.True(n.Z > 0);
    }

    [Fact]
    public void Concave_quad_uses_the_interior_diagonal_even_if_longer()
    {
        // Arrow-head: reflex vertex C. The short diagonal B-D lies outside the quad and would give
        // a reversed, overlapping triangle; A-C (length 9) is the only valid split.
        float[] arrow = { 0, 10, 0, -1, 0, 0, 0, 1, 0, 1, 0, 0 };
        var m = MeshBuilder.FromRhinoFaces(arrow, null, null, new[] { 0, 1, 2, 3 })!;
        Assert.Equal(new uint[] { 0, 1, 2, 0, 2, 3 }, m.Indices);
        foreach (var n in TriangleNormals(m)) Assert.True(n.Z > 0);
        // Same for the rebased path and for the reflex vertex at the other diagonal.
        float[] rotated = { -1, 0, 0, 0, 1, 0, 1, 0, 0, 0, 10, 0 }; // reflex vertex is B now
        var r = MeshBuilder.FromRhinoFaces(rotated, null, null, new[] { 0, 1, 2, 3 })!;
        foreach (var n in TriangleNormals(r)) Assert.True(n.Z > 0);
        var reb = MeshBuilder.FromRhinoFacesRebased(arrow.Select(f => (double)f).ToArray(), null, null, new[] { 0, 1, 2, 3 })!;
        Assert.Equal(new uint[] { 0, 1, 2, 0, 2, 3 }, reb.Mesh.Indices);
    }

    [Fact]
    public void Rebasing_keeps_precision_far_from_the_origin()
    {
        // 1 mm details 10 km away (in mm): raw float32 would round them to ~1 mm steps.
        double x0 = 10_000_000.0;
        var pos = new[] { x0, 0, 0, x0 + 0.25, 0, 0, x0, 0.25, 0 };
        var r = MeshBuilder.FromRhinoFacesRebased(pos, null, null, new[] { 0, 1, 2, 2 })!;
        Assert.Equal(0.25, r.Mesh.Positions[3] - r.Mesh.Positions[0], 6);
        Assert.Equal(x0 + 0.125, r.Origin.X, 9);
        Assert.NotEqual(0.25f, (float)(x0 + 0.25) - (float)x0); // what we avoid
    }

    [Fact]
    public void Invalid_and_degenerate_faces_are_skipped()
    {
        var m = MeshBuilder.FromRhinoFaces(Square, null, null, new[] { 0, 1, 2, 3, 0, 1, 9, 9, 0, 0, 1, 1 })!;
        Assert.Equal(2u, m.TriangleCount);
        Assert.Null(MeshBuilder.FromRhinoFaces(Square, null, null, new[] { 5, 6, 7, 7 }));
        Assert.Null(MeshBuilder.FromRhinoFaces(Square, null, null, Array.Empty<int>()));
    }

    [Fact]
    public void Attribute_arrays_with_wrong_length_are_dropped()
    {
        var m = MeshBuilder.FromRhinoFaces(Square, new float[] { 0, 0, 1 }, new float[] { 0, 0, 1, 0, 1, 1, 0, 1 }, new[] { 0, 1, 2, 3 })!;
        Assert.False(m.HasNormals);
        Assert.True(m.HasUvs);
        Assert.Equal(4u, m.VertexCount);
        Assert.Equal(4L * (12 + 8 + 6), m.ByteLength);
    }

    [Fact]
    public void Same_geometry_gives_same_mesh_id()
    {
        var a = MeshBuilder.FromRhinoFaces(Square, null, null, new[] { 0, 1, 2, 3 })!;
        var b = MeshBuilder.FromRhinoFaces((float[])Square.Clone(), null, null, new[] { 0, 1, 2, 3 })!;
        Assert.Equal(a.MeshId, b.MeshId);
    }

    private static IEnumerable<Vec3> TriangleNormals(MeshRecord m)
    {
        Vec3 P(uint i) => new(m.Positions[i * 3], m.Positions[i * 3 + 1], m.Positions[i * 3 + 2]);
        for (int t = 0; t < m.Indices.Length; t += 3)
        {
            var a = P(m.Indices[t]); var b = P(m.Indices[t + 1]); var c = P(m.Indices[t + 2]);
            yield return (b - a).Cross(c - a);
        }
    }
}

public class DocumentIdTests
{
    [Fact]
    public void Stored_id_wins_then_path_then_random()
    {
        var stored = Guid.NewGuid();
        Assert.Equal(stored, DocumentIds.Resolve(stored.ToString(), @"C:\a\b.3dm"));
        var a = DocumentIds.Resolve(null, @"C:\Projects\House.3dm");
        Assert.Equal(a, DocumentIds.Resolve("", @"c:/projects/house.3dm"));     // case and slashes normalised
        Assert.NotEqual(a, DocumentIds.Resolve(null, @"C:\Projects\House2.3dm"));
        Assert.NotEqual(DocumentIds.Resolve(null, null), DocumentIds.Resolve(null, ""));  // unsaved: random
        Assert.Equal(8, (a.ToByteArray()[7] >> 4));                                 // version nibble
    }
}

public class LayerResolverTests
{
    private static readonly Guid Root = Guid.NewGuid(), Child = Guid.NewGuid(), Grandchild = Guid.NewGuid(), Other = Guid.NewGuid();

    private static Dictionary<Guid, ResolvedLayer> Resolve(params LayerSource[] layers) =>
        LayerResolver.Resolve(layers).ToDictionary(l => l.Id);

    [Fact]
    public void Hidden_parent_hides_all_descendants()
    {
        var r = Resolve(
            new LayerSource { Id = Root, Visible = false, FullPath = "A" },
            new LayerSource { Id = Child, ParentId = Root, Visible = true, FullPath = "A::B" },
            new LayerSource { Id = Grandchild, ParentId = Child, Visible = true, FullPath = "A::B::C" },
            new LayerSource { Id = Other, Visible = true, FullPath = "D" });
        Assert.False(r[Root].EffectiveVisible);
        Assert.False(r[Child].EffectiveVisible);
        Assert.False(r[Grandchild].EffectiveVisible);
        Assert.True(r[Other].EffectiveVisible);
    }

    [Fact]
    public void Visible_chain_is_visible_and_own_flag_still_counts()
    {
        var r = Resolve(
            new LayerSource { Id = Root, Visible = true },
            new LayerSource { Id = Child, ParentId = Root, Visible = false },
            new LayerSource { Id = Grandchild, ParentId = Root, Visible = true });
        Assert.True(r[Root].EffectiveVisible);
        Assert.False(r[Child].EffectiveVisible);
        Assert.True(r[Grandchild].EffectiveVisible);
    }

    [Fact]
    public void Deleted_ancestor_hides_and_missing_parent_is_a_root()
    {
        var r = Resolve(
            new LayerSource { Id = Root, Visible = true, IsDeleted = true },
            new LayerSource { Id = Child, ParentId = Root, Visible = true },
            new LayerSource { Id = Other, ParentId = Guid.NewGuid(), Visible = true });
        Assert.False(r[Child].EffectiveVisible);
        Assert.True(r[Other].EffectiveVisible);
    }

    [Fact]
    public void Parent_cycles_resolve_to_hidden_instead_of_hanging()
    {
        var r = Resolve(
            new LayerSource { Id = Root, ParentId = Child, Visible = true },
            new LayerSource { Id = Child, ParentId = Root, Visible = true });
        Assert.False(r[Root].EffectiveVisible);
        Assert.False(r[Child].EffectiveVisible);
    }

    [Fact]
    public void Colour_is_linearised_per_layer()
    {
        var r = Resolve(new LayerSource { Id = Root, R = 255, G = 128, B = 0 });
        Assert.Equal(1f, r[Root].LinearColor.R, 5);
        Assert.Equal(ColorSpace.SrgbToLinear(128 / 255f), r[Root].LinearColor.G, 6);
        Assert.Equal(0f, r[Root].LinearColor.B);
    }
}
