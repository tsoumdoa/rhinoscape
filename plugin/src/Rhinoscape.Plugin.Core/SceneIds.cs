
namespace Rhinoscape.Plugin.Core;

/// <summary>
/// Stable 64-bit instance ids: XxHash64 with seed 0 over little-endian bytes.
/// MeshIds are not computed here: they come from Rhinoscape.Protocol.MeshHasher, the single
/// implementation shared with the app. Changing anything here changes every InstanceId.
/// </summary>
public static class SceneIds
{
    /// <summary>
    /// InstanceId from (object GUID, block instance path, sub-mesh index).
    /// <paramref name="instancePath"/> lists the block instance object ids from the
    /// top-level instance down to the innermost one; empty for top-level geometry.
    /// Layout: "RSI1", path length u32, path GUIDs (Guid.ToByteArray, 16 bytes each),
    /// object GUID (16 bytes), sub-mesh index i32.
    /// </summary>
    public static ulong InstanceId(Guid objectId, IReadOnlyList<Guid> instancePath, int subMeshIndex)
    {
        RequireLittleEndian();
        var buf = new byte[4 + 4 + 16 * instancePath.Count + 16 + 4];
        buf[0] = (byte)'R'; buf[1] = (byte)'S'; buf[2] = (byte)'I'; buf[3] = (byte)'1';
        WriteU32(buf, 4, (uint)instancePath.Count);
        int o = 8;
        for (int i = 0; i < instancePath.Count; i++, o += 16)
            Buffer.BlockCopy(instancePath[i].ToByteArray(), 0, buf, o, 16);
        Buffer.BlockCopy(objectId.ToByteArray(), 0, buf, o, 16);
        o += 16;
        WriteU32(buf, o, unchecked((uint)subMeshIndex));
        return Rhinoscape.Protocol.Xxh64.Hash(buf);
    }

    private static void WriteU32(byte[] b, int o, uint v)
    {
        b[o] = (byte)v; b[o + 1] = (byte)(v >> 8); b[o + 2] = (byte)(v >> 16); b[o + 3] = (byte)(v >> 24);
    }

    private static void RequireLittleEndian()
    {
        if (!BitConverter.IsLittleEndian) throw new PlatformNotSupportedException("rhinoscape ids assume a little-endian platform.");
    }
}

/// <summary>Per-session dense u32 ids (MaterialId, LayerId, ObjectIndex). 0 is never handed out.</summary>
public sealed class IdAllocator<TKey> where TKey : notnull
{
    private readonly Dictionary<TKey, uint> _ids = new();
    private uint _next = 1;

    public uint GetOrAdd(TKey key)
    {
        if (!_ids.TryGetValue(key, out var id))
        {
            id = _next++;
            _ids.Add(key, id);
        }
        return id;
    }

    public bool TryGet(TKey key, out uint id) => _ids.TryGetValue(key, out id);
    public int Count => _ids.Count;
}
