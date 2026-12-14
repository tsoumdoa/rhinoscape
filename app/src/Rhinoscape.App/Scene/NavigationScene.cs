namespace Rhinoscape.App.Scene;

public readonly record struct Bounds3(Vec3 Min, Vec3 Max)
{
    public Vec3 Centre => (Min + Max) * .5;
    public Vec3 Corner(int i) => new((i & 1) == 0 ? Min.X : Max.X,
        (i & 2) == 0 ? Min.Y : Max.Y, (i & 4) == 0 ? Min.Z : Max.Z);
    public Bounds3 Include(Vec3 v) => new(
        new(Math.Min(Min.X, v.X), Math.Min(Min.Y, v.Y), Math.Min(Min.Z, v.Z)),
        new(Math.Max(Max.X, v.X), Math.Max(Max.Y, v.Y), Math.Max(Max.Z, v.Z)));
    public Bounds3 Union(Bounds3 b) => Include(b.Min).Include(b.Max);

    public bool Intersects(Vec3 origin, Vec3 direction, double near, double far)
    {
        bool Slab(double o, double d, double lo, double hi)
        {
            if (d == 0) return o >= lo && o <= hi;
            double a = (lo - o) / d, b = (hi - o) / d;
            near = Math.Max(near, Math.Min(a, b));
            far = Math.Min(far, Math.Max(a, b));
            return near <= far;
        }
        return Slab(origin.X, direction.X, Min.X, Max.X) && Slab(origin.Y, direction.Y, Min.Y, Max.Y)
            && Slab(origin.Z, direction.Z, Min.Z, Max.Z);
    }
}

internal sealed record NavigationItem(MeshData Mesh, InstanceData Instance, Bounds3 Bounds, Rgb Colour, Bounds3 LocalBounds)
{
    public Vec3 Vertex(uint index)
    {
        var p = Mesh.Positions;
        var t = Instance.Transform;
        int i = (int)index * 3;
        double x = p[i], y = p[i + 1], z = p[i + 2];
        return new(t[0]*x + t[1]*y + t[2]*z + t[3], t[4]*x + t[5]*y + t[6]*z + t[7],
            t[8]*x + t[9]*y + t[10]*z + t[11]);
    }
}

// Immutable, shared between the UI and the shaded preview worker. Mesh arrays
// are the same ones received from the pipe and shared by all block instances.
internal sealed record NavigationScene(NavigationItem[] Items, Bounds3? Extents)
{
    public long TriangleCount { get; } = Items.Sum(item => (long)item.Mesh.TriangleCount);

    public Bounds3? Pick(CameraData camera, double x, double y)
    {
        var offset = ViewCamera.ScreenOffset(camera, x, y) * ViewCamera.Span(camera);
        bool parallel = camera.Projection == Projection.Parallel;
        var origin = parallel ? camera.Eye + offset : camera.Eye;
        var ray = parallel ? ViewCamera.Forward(camera) :
            (camera.Target - camera.Eye + offset) * (1 / (camera.Target - camera.Eye).Length);
        double near = Math.Max(.00001, camera.NearClip);
        double closest = camera.FarClip > near ? camera.FarClip : double.PositiveInfinity;
        var hit = FirstHit(origin, ray, near, closest)?.ObjectIndex;
        Bounds3? result = null;
        if (hit != null)
            foreach (var item in Items)
                if (item.Instance.ObjectIndex == hit)
                    result = result?.Union(item.Bounds) ?? item.Bounds;
        return result;
    }

    public double? GroundHeight(Vec3 eye) =>
        eye.Z - FirstHit(eye, Vec3.UnitZ * -1, 0, double.PositiveInfinity)?.Distance;

    private (uint ObjectIndex, double Distance)? FirstHit(Vec3 origin, Vec3 ray, double near, double closest)
    {
        uint? hit = null;
        foreach (var item in Items)
        {
            if (!item.Bounds.Intersects(origin, ray, near, closest)) continue;
            var indices = item.Mesh.Indices;
            for (int i = 0; i < indices.Length; i += 3)
            {
                var a = item.Vertex(indices[i]);
                var ab = item.Vertex(indices[i + 1]) - a;
                var ac = item.Vertex(indices[i + 2]) - a;
                var p = Vec3.Cross(ray, ac);
                double det = ab.Dot(p);
                if (Math.Abs(det) < 1e-20) continue;
                var t = origin - a;
                double u = t.Dot(p) / det;
                if (u < 0 || u > 1) continue;
                var q = Vec3.Cross(t, ab);
                double v = ray.Dot(q) / det;
                if (v < 0 || u + v > 1) continue;
                double z = ac.Dot(q) / det;
                if (z >= near && z < closest)
                {
                    closest = z;
                    hit = item.Instance.ObjectIndex;
                }
            }
        }
        return hit is uint id ? (id, closest) : null;
    }
}

// Mutated only by the scene sink under the commit lock.
internal sealed class NavigationCache(ulong? backdropMesh = null)
{
    private readonly Dictionary<ulong, (MeshData Mesh, Bounds3 Bounds)> _meshes = [];
    private readonly Dictionary<ulong, InstanceData> _instances = [];
    private readonly Dictionary<uint, MaterialData> _materials = [];
    private readonly Dictionary<uint, LayerData> _layers = [];
    private bool _dirty;
    public volatile NavigationScene Current = new([], null);

    public void Clear()
    {
        _meshes.Clear();
        _instances.Clear();
        _materials.Clear();
        _layers.Clear();
        _dirty = true;
    }

    public void Mesh(ulong id, MeshData mesh)
    {
        var p = mesh.Positions;
        if (mesh.TriangleCount == 0) { RemoveMesh(id); return; }
        Vec3 Point(uint i) => new(p[i * 3], p[i * 3 + 1], p[i * 3 + 2]);
        var start = Point(mesh.Indices[0]);
        var bounds = new Bounds3(start, start);
        foreach (uint index in mesh.Indices) bounds = bounds.Include(Point(index));
        _meshes[id] = (mesh, bounds);
        _dirty = true;
    }

    public void RemoveMesh(ulong id) => _dirty |= _meshes.Remove(id);
    public void RemoveInstance(ulong id) => _dirty |= _instances.Remove(id);
    public void Instance(ulong id, InstanceData i) { _instances[id] = i; _dirty = true; }
    public void Material(uint id, MaterialData m) { _materials[id] = m; _dirty = true; }
    public void Layer(uint id, LayerData l) { _layers[id] = l; _dirty = true; }

    public void Commit()
    {
        if (!_dirty) return;
        var items = new List<NavigationItem>(_instances.Count);
        Bounds3? extents = null;
        foreach (var instance in _instances.Values)
        {
            var layer = _layers.GetValueOrDefault(instance.LayerId);
            var material = _materials.GetValueOrDefault(instance.MaterialId);
            if (!instance.Visible || layer is { Visible: false } || material is { Alpha: <= 0 } ||
                !_meshes.TryGetValue(instance.MeshId, out var source)) continue;
            var t = instance.Transform;
            Vec3 Corner(int i)
            {
                var v = source.Bounds.Corner(i);
                return new(t[0]*v.X + t[1]*v.Y + t[2]*v.Z + t[3], t[4]*v.X + t[5]*v.Y + t[6]*v.Z + t[7],
                    t[8]*v.X + t[9]*v.Y + t[10]*v.Z + t[11]);
            }
            var first = Corner(0);
            var bounds = new Bounds3(first, first);
            for (int i = 1; i < 8; i++) bounds = bounds.Include(Corner(i));
            // The demo's oversized studio floor is scenery, outside the model.
            if (instance.MeshId != backdropMesh) extents = extents?.Union(bounds) ?? bounds;
            items.Add(new(source.Mesh, instance, bounds, material?.BaseColor ?? layer?.Color ?? Rgb.Gray(.6f), source.Bounds));
        }
        Current = new(items.ToArray(), extents);
        _dirty = false;
    }
}
