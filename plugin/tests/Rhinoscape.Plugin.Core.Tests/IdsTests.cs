using Rhinoscape.Plugin.Core;

namespace Rhinoscape.Plugin.Core.Tests;

public class IdsTests
{
    private static readonly float[] Positions = { 0, 0, 0, 1, 0, 0, 1, 1, 0 };
    private static readonly float[] Normals = { 0, 0, 1, 0, 0, 1, 0, 0, 1 };
    private static readonly float[] Uvs = { 0, 0, 1, 0, 1, 1 };
    private static readonly uint[] Indices = { 0, 1, 2 };

    private const ulong InstanceGolden = 18358396879146266285UL;

    private static readonly Guid ObjA = new("0b6c1a52-2f53-4c9e-9a59-3a6f0c3b2d11");
    private static readonly Guid BlockOuter = new("6f9b0e7e-1d1c-4e64-8b44-0f3b8a7e5c01");
    private static readonly Guid BlockInner = new("a1d4c2b3-7e5f-4a69-9c8d-2b1e0f3a4c22");

    private static Rhinoscape.Protocol.MeshData Data(float[] p, float[]? n, float[]? uv, uint[] i) => new(p, i, n, uv);
    private static ulong Hash(float[] p, float[]? n, float[]? uv, uint[] i) => Rhinoscape.Protocol.MeshHasher.Compute(Data(p, n, uv, i));

    [Fact]
    public void MeshId_is_the_protocol_MeshHasher_value()
    {
        // One hash implementation: the plugin's MeshIds must be exactly what the app verifies.
        var m = MeshBuilder.FromRhinoFaces(Positions, Normals, Uvs, new[] { 0, 1, 2, 2 })!;
        Assert.Equal(Hash(Positions, Normals, Uvs, Indices), m.MeshId);
        Assert.Same(m.Positions, m.Data.Positions);
    }

    [Fact]
    public void MeshId_changes_with_any_buffer()
    {
        var baseHash = Hash(Positions, Normals, Uvs, Indices);
        var moved = (float[])Positions.Clone(); moved[8] = 0.001f;
        Assert.NotEqual(baseHash, Hash(moved, Normals, Uvs, Indices));
        Assert.NotEqual(baseHash, Hash(Positions, null, Uvs, Indices));
        Assert.NotEqual(baseHash, Hash(Positions, Normals, null, Indices));
        Assert.NotEqual(baseHash, Hash(Positions, Normals, Uvs, new uint[] { 0, 2, 1 }));
        Assert.Equal(baseHash, Hash((float[])Positions.Clone(), (float[])Normals.Clone(), (float[])Uvs.Clone(), (uint[])Indices.Clone()));
    }

    [Fact]
    public void InstanceId_is_stable_for_same_inputs()
    {
        var a = SceneIds.InstanceId(ObjA, new[] { BlockOuter, BlockInner }, 0);
        var b = SceneIds.InstanceId(new Guid(ObjA.ToString()), new List<Guid> { BlockOuter, BlockInner }, 0);
        Assert.Equal(a, b);
        // Golden value: if this changes, every InstanceId changes. Only update on purpose.
        Assert.Equal(InstanceGolden, a);
    }

    [Fact]
    public void InstanceId_distinguishes_path_order_and_submesh()
    {
        var ids = new[]
        {
            SceneIds.InstanceId(ObjA, Array.Empty<Guid>(), 0),
            SceneIds.InstanceId(ObjA, Array.Empty<Guid>(), 1),
            SceneIds.InstanceId(ObjA, new[] { BlockOuter }, 0),
            SceneIds.InstanceId(ObjA, new[] { BlockInner }, 0),
            SceneIds.InstanceId(ObjA, new[] { BlockOuter, BlockInner }, 0),
            SceneIds.InstanceId(ObjA, new[] { BlockInner, BlockOuter }, 0),
            SceneIds.InstanceId(BlockOuter, new[] { ObjA }, 0),
        };
        Assert.Equal(ids.Length, ids.Distinct().Count());
    }

    [Fact]
    public void IdAllocator_is_dense_and_never_zero()
    {
        var a = new IdAllocator<string>();
        Assert.Equal(1u, a.GetOrAdd("x"));
        Assert.Equal(2u, a.GetOrAdd("y"));
        Assert.Equal(1u, a.GetOrAdd("x"));
        Assert.True(a.TryGet("y", out var y) && y == 2);
        Assert.False(a.TryGet("z", out _));
    }
}
