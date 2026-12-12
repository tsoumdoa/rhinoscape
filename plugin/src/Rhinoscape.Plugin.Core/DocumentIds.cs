using System.Text;

namespace Rhinoscape.Plugin.Core;

/// <summary>
/// DocumentId policy: an id stored in the .3dm wins; otherwise a saved file gets an id derived
/// from its full path (so reopening a file whose tag was never saved gives the same id), and an
/// unsaved document gets a random one for the session. Opening a session writes no tag.
/// </summary>
public static class DocumentIds
{
    public static Guid Resolve(string? storedId, string? filePath)
    {
        if (Guid.TryParse(storedId, out var id) && id != Guid.Empty) return id;
        return string.IsNullOrWhiteSpace(filePath) ? Guid.NewGuid() : FromPath(filePath!);
    }

    /// <summary>Deterministic GUID (RFC 4122 variant, version 8) from a normalised, case-insensitive path.</summary>
    public static Guid FromPath(string filePath)
    {
        var norm = filePath.Trim().Replace('/', '\\').TrimEnd('\\').ToUpperInvariant();
        var bytes = Encoding.UTF8.GetBytes("rhinoscape-document:" + norm);
        var b = new byte[16];
        Buffer.BlockCopy(BitConverter.GetBytes(Rhinoscape.Protocol.Xxh64.Hash(bytes, 0)), 0, b, 0, 8);
        Buffer.BlockCopy(BitConverter.GetBytes(Rhinoscape.Protocol.Xxh64.Hash(bytes, 0x9E3779B97F4A7C15UL)), 0, b, 8, 8);
        b[7] = (byte)((b[7] & 0x0F) | 0x80); // version 8 (custom), in Guid's little-endian field layout
        b[8] = (byte)((b[8] & 0x3F) | 0x80); // RFC 4122 variant
        return new Guid(b);
    }
}
