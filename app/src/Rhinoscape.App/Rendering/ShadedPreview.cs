using Rhinoscape.App.Scene;

namespace Rhinoscape.App.Rendering;

/// <summary>Untextured, two-sided, depth-tested mesh preview. One background
/// worker owns the scratch buffers, and never calls into the render session.</summary>
internal sealed class ShadedPreview
{
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<MeshData, MeshData> _proxies = new();
    private int[] _pixels = [];
    private float[] _depth = [];
    private Vec3[] _vertices = [];
    private int _width, _height;
    private double _cx, _cy, _scale, _near, _far;
    private bool _parallel;

    public int[] Draw(NavigationScene scene, CameraData c, int width, int height)
    {
        _width = width;
        _height = height;
        _parallel = c.Projection == Projection.Parallel;
        _near = Math.Max(.00001, c.NearClip);
        _far = c.FarClip > _near ? c.FarClip : double.PositiveInfinity;
        _cx = width * .5 - height * c.LensShiftX;
        _cy = height * (.5 + c.LensShiftY);
        _scale = height / ViewCamera.Span(c) * (_parallel ? 1 : (c.Target - c.Eye).Length);
        if (_pixels.Length != width * height)
        {
            _pixels = new int[width * height];
            _depth = new float[_pixels.Length];
        }
        Array.Fill(_depth, float.NegativeInfinity);
        for (int y = 0; y < height; ++y)
        {
            int v = 206 + 36 * y / height;
            Array.Fill(_pixels, Pack(v, v + 6, v + 10), y * width, width);
        }
        var right = ViewCamera.Right(c);
        var up = ViewCamera.Up(c);
        var forward = ViewCamera.Forward(c);
        Vec3 ToView(Vec3 p) => new(p.Dot(right), p.Dot(up), p.Dot(forward));
        foreach (var item in scene.Items)
        {
            if (item.Mesh.TriangleCount > 8 && Outside(item.Bounds)) continue;
            var t = item.Instance.Transform;
            var origin = ToView(new Vec3(t[3], t[7], t[11]) - c.Eye);
            var a = ToView(new(t[0], t[4], t[8]));
            var b = ToView(new(t[1], t[5], t[9]));
            var d = ToView(new(t[2], t[6], t[10]));
            var mesh = item.Mesh;
            if (scene.TriangleCount > 500_000 && mesh.TriangleCount > 2000)
            {
                // Small, highly tessellated objects (especially repeated block
                // definitions) can dominate a frame. Keep nearby details intact.
                double diameter = (item.Bounds.Max - item.Bounds.Min).Length;
                double distance = _parallel ? 1 : (item.Bounds.Centre - c.Eye).Dot(forward) - diameter * .5;
                if (distance > 0 && diameter * _scale < 200 * distance)
                {
                    if (!_proxies.TryGetValue(mesh, out var proxy))
                    {
                        proxy = Cluster(mesh, item.LocalBounds);
                        _proxies.Add(mesh, proxy);
                    }
                    mesh = proxy;
                }
            }
            if (_vertices.Length < mesh.VertexCount) _vertices = new Vec3[mesh.VertexCount];
            var p = mesh.Positions;
            for (int i = 0, j = 0; i < mesh.VertexCount; ++i, j += 3)
                _vertices[i] = origin + a * p[j] + b * p[j+1] + d * p[j+2];
            var rgb = item.Colour;
            var colour = new Vec3(Srgb(rgb.R), Srgb(rgb.G), Srgb(rgb.B));
            var indices = mesh.Indices;
            for (int i = 0; i < indices.Length; i += 3)
                Triangle(_vertices[indices[i]], _vertices[indices[i+1]], _vertices[indices[i+2]], colour);
        }
        return _pixels;

        // Reject a box only if all eight corners are beyond the same plane.
        // Compare before perspective division so boxes crossing the eye survive.
        bool Outside(Bounds3 bounds)
        {
            int common = 63;
            for (int i = 0; i < 8 && common != 0; i++)
            {
                var v = ToView(bounds.Corner(i) - c.Eye);
                double w = _parallel ? 1 : v.Z;
                double x = _cx * w + _scale * v.X, y = _cy * w - _scale * v.Y;
                common &= (x < 0 ? 1 : 0) | (x > width * w ? 2 : 0) |
                          (y < 0 ? 4 : 0) | (y > height * w ? 8 : 0) |
                          (v.Z < _near ? 16 : 0) | (v.Z > _far ? 32 : 0);
            }
            return common != 0;
        }
    }

    // Vertex clustering for motion only. Keep one averaged position per
    // cell and discard collapsed triangles. Picking always uses the source.
    private static MeshData Cluster(MeshData mesh, Bounds3 bounds)
    {
        const int cells = 9;
        static int Cell(double value, double min, double max) =>
            max <= min ? 0 : Math.Clamp((int)((value - min) * cells / (max - min)), 0, cells - 1);
        var min = bounds.Min;
        var max = bounds.Max;
        var sums = new Vec3[cells * cells * cells];
        var counts = new int[sums.Length];
        var remap = new uint[mesh.VertexCount];
        var p = mesh.Positions;
        for (int i = 0; i < remap.Length; i++)
        {
            var v = new Vec3(p[3*i], p[3*i+1], p[3*i+2]);
            int id = Cell(v.X, min.X, max.X) + cells * (Cell(v.Y, min.Y, max.Y) + cells * Cell(v.Z, min.Z, max.Z));
            remap[i] = (uint)id;
            sums[id] += v;
            counts[id]++;
        }
        var vertices = new float[sums.Length * 3];
        for (int i = 0; i < sums.Length; ++i)
        {
            if (counts[i] == 0) continue;
            var v = sums[i] * (1.0 / counts[i]);
            vertices[3*i] = (float)v.X;
            vertices[3*i+1] = (float)v.Y;
            vertices[3*i+2] = (float)v.Z;
        }
        var indices = new List<uint>();
        var src = mesh.Indices;
        for (int i = 0; i < src.Length; i += 3)
        {
            uint a = remap[src[i]], b = remap[src[i+1]], c = remap[src[i+2]];
            if (a == b || a == c || b == c) continue;
            indices.Add(a);
            indices.Add(b);
            indices.Add(c);
        }
        return indices.Count == 0 || indices.Count >= src.Length ? mesh : new(vertices, indices.ToArray());
    }

    private static double Srgb(float channel) => 28 + 224 * Math.Sqrt(Math.Clamp(channel, 0, 1));
    private static int Pack(int r, int g, int b) => (255 << 24) | (b << 16) | (g << 8) | r;

    private void Triangle(Vec3 a, Vec3 b, Vec3 c, Vec3 colour)
    {
        if ((a.Z < _near && b.Z < _near && c.Z < _near) ||
            (a.Z > _far && b.Z > _far && c.Z > _far)) return;
        var n = Vec3.Cross(b - a, c - a).Normalized();
        if ((_parallel ? n.Z : n.Dot(a)) > 0) n *= -1;
        double light = .59 + .41 * Math.Max(0, -.42 * n.X + .72 * n.Y - .55 * n.Z);
        int fill = Pack((int)(colour.X * light), (int)(colour.Y * light), (int)(colour.Z * light));
        if (a.Z >= _near && b.Z >= _near && c.Z >= _near && a.Z <= _far && b.Z <= _far && c.Z <= _far)
            Raster(Project(a), Project(b), Project(c), fill);
        else Clip(a, b, c, fill);
    }

    private void Clip(Vec3 a, Vec3 b, Vec3 c, int fill)
    {
        Span<Vec3> input = stackalloc Vec3[] { a, b, c };
        Span<Vec3> front = stackalloc Vec3[4];
        Span<Vec3> both = stackalloc Vec3[5];
        int count = ClipPlane(input, front, _near, true);
        if (count < 3) return;
        count = ClipPlane(front[..count], both, _far, false);
        for (int i = 2; i < count; i++)
            Raster(Project(both[0]), Project(both[i - 1]), Project(both[i]), fill);
    }

    private static int ClipPlane(ReadOnlySpan<Vec3> input, Span<Vec3> output, double plane, bool near)
    {
        int count = 0;
        var a = input[^1];
        bool inside = near ? a.Z >= plane : a.Z <= plane;
        foreach (var b in input)
        {
            bool next = near ? b.Z >= plane : b.Z <= plane;
            if (inside != next) output[count++] = a + (b - a) * ((plane - a.Z) / (b.Z - a.Z));
            if (next) output[count++] = b;
            a = b;
            inside = next;
        }
        return count;
    }

    // Reciprocal depth interpolates linearly in perspective screen space.
    private Vec3 Project(Vec3 v)
    {
        double factor = _parallel ? _scale : _scale / v.Z;
        return new(_cx + v.X * factor, _cy - v.Y * factor, _parallel ? -v.Z : 1 / v.Z);
    }

    private static int Limit(double edge, int size) => (int)Math.Clamp(Math.Ceiling(edge - .5 - 1e-8), 0, size);

    private void Raster(Vec3 a, Vec3 b, Vec3 c, int fill)
    {
        if ((a.X < 0 && b.X < 0 && c.X < 0) ||
            (a.X > _width && b.X > _width && c.X > _width)) return;
        if (a.Y > b.Y) (a, b) = (b, a);
        if (b.Y > c.Y) (b, c) = (c, b);
        if (a.Y > b.Y) (a, b) = (b, a);
        int first = Limit(a.Y, _height), end = Limit(c.Y, _height);
        if (first >= end) return;
        var longStep = (c - a) * (1 / (c.Y - a.Y));
        for (int y = first; y < end; ++y)
        {
            double row = y + .5;
            var left = a + longStep * (row - a.Y);
            var right = row < b.Y ? a + (b - a) * ((row - a.Y) / (b.Y - a.Y))
                                  : b + (c - b) * ((row - b.Y) / (c.Y - b.Y));
            if (left.X > right.X) (left, right) = (right, left);
            int x = Limit(left.X, _width), stop = Limit(right.X, _width);
            if (x >= stop) continue;
            double dz = (right.Z - left.Z) / (right.X - left.X);
            double z = left.Z + (x + .5 - left.X) * dz;
            for (int i = y * _width + x, last = y * _width + stop; i < last; ++i, z += dz)
            {
                if (z <= _depth[i]) continue;
                _depth[i] = (float)z;
                _pixels[i] = fill;
            }
        }
    }
}
