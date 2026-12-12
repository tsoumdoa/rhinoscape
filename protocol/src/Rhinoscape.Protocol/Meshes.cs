using System.IO.MemoryMappedFiles;

namespace Rhinoscape.Protocol;

/// <summary>
/// Triangle mesh buffers, mirroring rs_mesh_desc: positions xyz, optional normals xyz,
/// optional uvs uv (all per vertex) and u32 triangle indices.
/// </summary>
public sealed class MeshData
{
    public MeshData(float[] positions, uint[] indices, float[]? normals = null, float[]? uvs = null)
    {
        Positions = positions ?? throw new ArgumentNullException(nameof(positions));
        Indices = indices ?? throw new ArgumentNullException(nameof(indices));
        Normals = normals;
        Uvs = uvs;
        Validate();
    }

    public float[] Positions { get; }
    public float[]? Normals { get; }
    public float[]? Uvs { get; }
    public uint[] Indices { get; }

    public int VertexCount => Positions.Length / 3;
    public int TriangleCount => Indices.Length / 3;
    public bool HasNormals => Normals is not null;
    public bool HasUvs => Uvs is not null;

    /// <summary>Total byte size of the packed buffer layout used in mesh maps.</summary>
    public long ByteLength => PackedLength(VertexCount, TriangleCount, HasNormals, HasUvs);

    public static long PackedLength(long vertexCount, long triangleCount, bool hasNormals, bool hasUvs) => checked(
        vertexCount * 12 + (hasNormals ? vertexCount * 12 : 0) + (hasUvs ? vertexCount * 8 : 0) + triangleCount * 12);

    private void Validate()
    {
        if (Positions.Length % 3 != 0) throw new ArgumentException("Positions length must be a multiple of 3.");
        if (Indices.Length % 3 != 0) throw new ArgumentException("Indices length must be a multiple of 3.");
        int v = VertexCount;
        if (Normals is not null && Normals.Length != v * 3) throw new ArgumentException("Normals length must equal positions length.");
        if (Uvs is not null && Uvs.Length != v * 2) throw new ArgumentException("Uvs length must be 2 x vertex count.");
        foreach (var i in Indices)
            if (i >= (uint)v) throw new ArgumentException($"Index {i} out of range for {v} vertices.");
    }

    /// <summary>Exact buffer equality.</summary>
    public bool ContentEquals(MeshData? other)
    {
        if (other is null) return false;
        if (ReferenceEquals(this, other)) return true;
        return SeqEq(Positions, other.Positions) && SeqEq(Normals, other.Normals) && SeqEq(Uvs, other.Uvs)
            && Indices.Length == other.Indices.Length && Indices.SequenceEqual(other.Indices);
    }

    private static bool SeqEq(float[]? a, float[]? b)
    {
        if (a is null || b is null) return a is null && b is null;
        if (a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++)
            if (!a[i].Equals(b[i])) return false;
        return true;
    }
}

/// <summary>Content hash used as MeshId: XxHash64 over a small header and the buffers.</summary>
public static class MeshHasher
{
    /// <summary>
    /// XxHash64 (seed 0) of: u32 vertexCount, u32 triangleCount, u8 hasNormals, u8 hasUvs,
    /// then positions, normals, uvs, indices as little-endian bytes. The header removes
    /// ambiguity between buffers of different kinds with the same bytes.
    /// </summary>
    public static ulong Compute(MeshData mesh)
    {
        if (mesh is null) throw new ArgumentNullException(nameof(mesh));
        var h = new Xxh64();
        var header = new byte[10];
        LittleEndian.WriteU32(header, 0, (uint)mesh.VertexCount);
        LittleEndian.WriteU32(header, 4, (uint)mesh.TriangleCount);
        header[8] = mesh.HasNormals ? (byte)1 : (byte)0;
        header[9] = mesh.HasUvs ? (byte)1 : (byte)0;
        h.Append(header);
        h.Append(mesh.Positions);
        if (mesh.Normals is not null) h.Append(mesh.Normals);
        if (mesh.Uvs is not null) h.Append(mesh.Uvs);
        h.Append(mesh.Indices);
        return h.GetCurrentHash();
    }
}

/// <summary>
/// Plugin side. Packs meshes into named memory-mapped files
/// <c>Local\rhinoscape-&lt;sessionId&gt;-&lt;n&gt;</c> (one map per <see cref="WriteMeshes"/> call)
/// and keeps each map alive until <see cref="Release"/> (on MeshesReceived) or disposal.
/// Thread-safe.
/// </summary>
public sealed class MeshMapWriter : IDisposable
{
    private const int Alignment = 16;
    private readonly Guid _sessionId;
    private readonly Dictionary<string, MemoryMappedFile> _maps = new(StringComparer.Ordinal);
    private readonly object _lock = new();
    private int _next;
    private bool _disposed;

    public MeshMapWriter(Guid sessionId) { _sessionId = sessionId; }

    /// <summary>Number of maps still alive (waiting for MeshesReceived).</summary>
    public int LiveMapCount { get { lock (_lock) return _maps.Count; } }

    public IReadOnlyCollection<string> LiveMapNames { get { lock (_lock) return _maps.Keys.ToArray(); } }

    public string NextMapName() => $@"Local\rhinoscape-{_sessionId:N}-{Interlocked.Increment(ref _next)}";

    /// <summary>
    /// Writes the meshes back to back (16-byte aligned) into one new map and returns a
    /// MeshDefine per mesh, in input order. Returns an empty list for no meshes.
    /// </summary>
    public unsafe IReadOnlyList<MeshDefine> WriteMeshes(IReadOnlyList<KeyValuePair<ulong, MeshData>> meshes)
    {
        if (meshes.Count == 0) return Array.Empty<MeshDefine>();
        var offsets = new long[meshes.Count];
        long total = 0;
        for (int i = 0; i < meshes.Count; i++)
        {
            total = (total + Alignment - 1) / Alignment * Alignment;
            offsets[i] = total;
            total += meshes[i].Value.ByteLength;
        }
        string name = NextMapName();
        var map = MemoryMappedFile.CreateNew(name, Math.Max(total, 1), MemoryMappedFileAccess.ReadWrite);
        var defines = new MeshDefine[meshes.Count];
        try
        {
            using var view = map.CreateViewAccessor(0, Math.Max(total, 1), MemoryMappedFileAccess.ReadWrite);
            byte* basePtr = null;
            view.SafeMemoryMappedViewHandle.AcquirePointer(ref basePtr);
            try
            {
                basePtr += view.PointerOffset;
                for (int i = 0; i < meshes.Count; i++)
                {
                    var m = meshes[i].Value;
                    byte* p = basePtr + offsets[i];
                    p = CopyIn(p, m.Positions);
                    if (m.Normals is not null) p = CopyIn(p, m.Normals);
                    if (m.Uvs is not null) p = CopyIn(p, m.Uvs);
                    fixed (uint* src = m.Indices) Buffer.MemoryCopy(src, p, (long)m.Indices.Length * 4, (long)m.Indices.Length * 4);
                    defines[i] = new MeshDefine
                    {
                        MeshId = meshes[i].Key,
                        VertexCount = (uint)m.VertexCount,
                        TriangleCount = (uint)m.TriangleCount,
                        HasNormals = m.HasNormals,
                        HasUvs = m.HasUvs,
                        MapName = name,
                        Offset = (ulong)offsets[i],
                        Length = (ulong)m.ByteLength,
                    };
                }
            }
            finally
            {
                view.SafeMemoryMappedViewHandle.ReleasePointer();
            }
            view.Flush();
        }
        catch
        {
            map.Dispose();
            throw;
        }
        lock (_lock)
        {
            if (_disposed) { map.Dispose(); throw new ObjectDisposedException(nameof(MeshMapWriter)); }
            _maps.Add(name, map);
        }
        return defines;
    }

    private static unsafe byte* CopyIn(byte* dst, float[] src)
    {
        long n = (long)src.Length * 4;
        fixed (float* s = src) Buffer.MemoryCopy(s, dst, n, n);
        return dst + n;
    }

    /// <summary>Disposes a map once the app has copied it. Unknown names are ignored.</summary>
    public bool Release(string mapName)
    {
        MemoryMappedFile? map;
        lock (_lock)
        {
            if (!_maps.TryGetValue(mapName, out map)) return false;
            _maps.Remove(mapName);
        }
        map.Dispose();
        return true;
    }

    public void Dispose()
    {
        List<MemoryMappedFile> maps;
        lock (_lock)
        {
            _disposed = true;
            maps = _maps.Values.ToList();
            _maps.Clear();
        }
        foreach (var m in maps) m.Dispose();
    }
}

/// <summary>Thrown when a MeshDefine cannot be resolved (map missing, out of bounds, hash mismatch).</summary>
public sealed class MeshMapException : Exception
{
    public MeshMapException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>
/// App side. Opens named mesh maps and copies meshes out into managed arrays.
/// Maps are cached by name until <see cref="Close"/>. Not thread-safe (used from the receive loop).
/// </summary>
public sealed class MeshMapReader : IDisposable
{
    private readonly Dictionary<string, (MemoryMappedFile Map, MemoryMappedViewAccessor View)> _open = new(StringComparer.Ordinal);

    /// <summary>Recompute the content hash and require it to equal MeshId (default true).</summary>
    public bool VerifyHashes { get; set; } = true;

    public unsafe MeshData Read(MeshDefine def)
    {
        if (def is null) throw new ArgumentNullException(nameof(def));
        // Counts first, so every size below fits comfortably in a long and every array length in an int.
        if (def.VertexCount > int.MaxValue / 3 || def.TriangleCount > int.MaxValue / 3)
            throw new MeshMapException($"Mesh {def.MeshId:x16}: counts too large.");
        long expected;
        try { expected = checked(MeshData.PackedLength(def.VertexCount, def.TriangleCount, def.HasNormals, def.HasUvs)); }
        catch (OverflowException e) { throw new MeshMapException($"Mesh {def.MeshId:x16}: size overflows.", e); }
        if ((ulong)expected != def.Length)
            throw new MeshMapException($"Mesh {def.MeshId:x16}: length {def.Length} does not match counts (expected {expected}).");

        var view = Open(def.MapName);
        ulong capacity = (ulong)view.Capacity;
        // No addition that could wrap: offset within the map, then length within what remains.
        if (def.Offset > capacity || def.Length > capacity - def.Offset)
            throw new MeshMapException($"Mesh {def.MeshId:x16}: range {def.Offset}+{def.Length} exceeds map {def.MapName} ({capacity} bytes).");

        int v = (int)def.VertexCount, t = (int)def.TriangleCount;
        var positions = new float[v * 3];
        var normals = def.HasNormals ? new float[v * 3] : null;
        var uvs = def.HasUvs ? new float[v * 2] : null;
        var indices = new uint[t * 3];

        byte* basePtr = null;
        view.SafeMemoryMappedViewHandle.AcquirePointer(ref basePtr);
        try
        {
            byte* p = basePtr + view.PointerOffset + (long)def.Offset;
            p = CopyOut(p, positions);
            if (normals is not null) p = CopyOut(p, normals);
            if (uvs is not null) p = CopyOut(p, uvs);
            long ni = (long)indices.Length * 4;
            fixed (uint* d = indices) Buffer.MemoryCopy(p, d, ni, ni);
        }
        finally
        {
            view.SafeMemoryMappedViewHandle.ReleasePointer();
        }

        MeshData mesh;
        try { mesh = new MeshData(positions, indices, normals, uvs); }
        catch (ArgumentException e) { throw new MeshMapException($"Mesh {def.MeshId:x16}: invalid buffers: {e.Message}", e); }
        if (VerifyHashes)
        {
            ulong h = MeshHasher.Compute(mesh);
            if (h != def.MeshId) throw new MeshMapException($"Mesh {def.MeshId:x16}: content hash is {h:x16}.");
        }
        return mesh;
    }

    private static unsafe byte* CopyOut(byte* src, float[] dst)
    {
        long n = (long)dst.Length * 4;
        fixed (float* d = dst) Buffer.MemoryCopy(src, d, n, n);
        return src + n;
    }

    private MemoryMappedViewAccessor Open(string name)
    {
        if (_open.TryGetValue(name, out var e)) return e.View;
        MemoryMappedFile map;
        try { map = MemoryMappedFile.OpenExisting(name, MemoryMappedFileRights.Read); }
        catch (Exception ex) when (ex is FileNotFoundException or IOException or UnauthorizedAccessException or ArgumentException or PlatformNotSupportedException)
        {
            throw new MeshMapException($"Cannot open mesh map '{name}': {ex.Message}", ex);
        }
        MemoryMappedViewAccessor view;
        try { view = map.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read); }
        catch { map.Dispose(); throw; }
        _open[name] = (map, view);
        return view;
    }

    /// <summary>Closes a cached map (after MeshesReceived has been sent for it).</summary>
    public void Close(string name)
    {
        if (_open.TryGetValue(name, out var e))
        {
            _open.Remove(name);
            e.View.Dispose();
            e.Map.Dispose();
        }
    }

    public void Dispose()
    {
        foreach (var e in _open.Values) { e.View.Dispose(); e.Map.Dispose(); }
        _open.Clear();
    }
}
