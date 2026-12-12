using System.Text;

namespace Rhinoscape.Protocol;

/// <summary>Thrown when a payload or frame cannot be decoded.</summary>
public sealed class ProtocolDecodeException : Exception
{
    public ProtocolDecodeException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>
/// Compact little-endian payload encoding: integers fixed width, bool = 1 byte,
/// string = u32 byte length + UTF-8 (nullable strings use length 0xFFFFFFFF for null),
/// GUID = 16 bytes (Guid.ToByteArray), colours = 3 x f32, vectors = 3 x f64.
/// </summary>
internal sealed class PayloadWriter
{
    private byte[] _buf;
    private int _pos;

    public PayloadWriter(int initialCapacity = 256) { _buf = new byte[Math.Max(16, initialCapacity)]; }

    public int Length => _pos;
    public byte[] Buffer => _buf;

    public void Reset() => _pos = 0;

    /// <summary>Reserves n bytes and returns their offset in <see cref="Buffer"/>.</summary>
    private int Take(int n)
    {
        if (_pos + n > _buf.Length)
        {
            int cap = Math.Max(_buf.Length * 2, _pos + n);
            Array.Resize(ref _buf, cap);
        }
        int o = _pos;
        _pos += n;
        return o;
    }

    // Take() may replace _buf, and C# evaluates `_buf` before a Take() call in the same argument
    // list or indexer, so every writer takes its offset first and only then touches _buf.
    public void U8(byte v) { int o = Take(1); _buf[o] = v; }
    public void Bool(bool v) => U8(v ? (byte)1 : (byte)0);
    public void U16(ushort v) { int o = Take(2); LittleEndian.WriteU16(_buf, o, v); }
    public void U32(uint v) { int o = Take(4); LittleEndian.WriteU32(_buf, o, v); }
    public void I32(int v) { int o = Take(4); LittleEndian.WriteU32(_buf, o, unchecked((uint)v)); }
    public void U64(ulong v) { int o = Take(8); LittleEndian.WriteU64(_buf, o, v); }
    public unsafe void F32(float v) { int o = Take(4); LittleEndian.WriteU32(_buf, o, *(uint*)&v); }
    public void F64(double v) { int o = Take(8); LittleEndian.WriteU64(_buf, o, unchecked((ulong)BitConverter.DoubleToInt64Bits(v))); }
    public void Guid(Guid g) { int o = Take(16); System.Buffer.BlockCopy(g.ToByteArray(), 0, _buf, o, 16); }
    public void Color(Color3 c) { F32(c.R); F32(c.G); F32(c.B); }
    public void Vec(Vector3d v) { F64(v.X); F64(v.Y); F64(v.Z); }

    public void Str(string? s)
    {
        if (s is null) throw new InvalidOperationException("Non-nullable string field is null.");
        NStr(s);
    }

    public void NStr(string? s)
    {
        if (s is null) { U32(uint.MaxValue); return; }
        var bytes = Encoding.UTF8.GetBytes(s);
        U32((uint)bytes.Length);
        int o = Take(bytes.Length);
        System.Buffer.BlockCopy(bytes, 0, _buf, o, bytes.Length);
    }
}

internal sealed class PayloadReader
{
    private readonly byte[] _buf;
    private int _pos;
    private readonly int _end;

    public PayloadReader(byte[] buf, int offset, int count)
    {
        _buf = buf; _pos = offset; _end = offset + count;
    }

    public int Remaining => _end - _pos;

    /// <summary>Consumes n bytes and returns their offset.</summary>
    private int Take(int n)
    {
        if (n < 0 || _end - _pos < n) throw new ProtocolDecodeException($"Payload truncated: needed {n} bytes, {_end - _pos} left.");
        int o = _pos;
        _pos += n;
        return o;
    }

    public byte U8() => _buf[Take(1)];
    public bool Bool()
    {
        byte b = U8();
        if (b > 1) throw new ProtocolDecodeException($"Invalid bool byte {b}.");
        return b == 1;
    }
    public ushort U16() => LittleEndian.ReadU16(_buf, Take(2));
    public uint U32() => LittleEndian.ReadU32(_buf, Take(4));
    public int I32() => unchecked((int)LittleEndian.ReadU32(_buf, Take(4)));
    public ulong U64() => LittleEndian.ReadU64(_buf, Take(8));
    public unsafe float F32() { uint i = LittleEndian.ReadU32(_buf, Take(4)); return *(float*)&i; }
    public double F64() => BitConverter.Int64BitsToDouble(unchecked((long)LittleEndian.ReadU64(_buf, Take(8))));
    public Guid Guid()
    {
        var b = new byte[16];
        System.Buffer.BlockCopy(_buf, Take(16), b, 0, 16);
        return new Guid(b);
    }
    public Color3 Color() => new(F32(), F32(), F32());
    public Vector3d Vec() => new(F64(), F64(), F64());

    /// <summary>Consumes n bytes and returns a reader limited to them (length-prefixed blocks).</summary>
    public PayloadReader Slice(int n)
    {
        int o = Take(n);
        return new PayloadReader(_buf, o, n);
    }

    public string Str() => NStr() ?? throw new ProtocolDecodeException("Null string in non-nullable field.");

    public string? NStr()
    {
        uint n = U32();
        if (n == uint.MaxValue) return null;
        if (n > (uint)Remaining) throw new ProtocolDecodeException($"String length {n} exceeds payload.");
        int start = Take((int)n);
        try
        {
            return StrictUtf8.GetString(_buf, start, (int)n);
        }
        catch (DecoderFallbackException e)
        {
            throw new ProtocolDecodeException("Invalid UTF-8 string.", e);
        }
    }

    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, throwOnInvalidBytes: true);
}

/// <summary>Explicit little-endian integer access (no System.Memory dependency).</summary>
internal static class LittleEndian
{
    public static void WriteU16(byte[] b, int o, ushort v) { b[o] = (byte)v; b[o + 1] = (byte)(v >> 8); }
    public static void WriteU32(byte[] b, int o, uint v)
    {
        b[o] = (byte)v; b[o + 1] = (byte)(v >> 8); b[o + 2] = (byte)(v >> 16); b[o + 3] = (byte)(v >> 24);
    }
    public static void WriteU64(byte[] b, int o, ulong v) { WriteU32(b, o, (uint)v); WriteU32(b, o + 4, (uint)(v >> 32)); }
    public static ushort ReadU16(byte[] b, int o) => (ushort)(b[o] | (b[o + 1] << 8));
    public static uint ReadU32(byte[] b, int o) => (uint)(b[o] | (b[o + 1] << 8) | (b[o + 2] << 16) | (b[o + 3] << 24));
    public static ulong ReadU64(byte[] b, int o) => ReadU32(b, o) | ((ulong)ReadU32(b, o + 4) << 32);
}

/// <summary>Encodes and decodes messages and whole frames.</summary>
public static class MessageCodec
{
    /// <summary>Frame header: u32 length (bytes after this field) + u16 type.</summary>
    public const int HeaderSize = 6;

    /// <summary>Encodes a message as a complete frame (length, type, payload).</summary>
    public static byte[] EncodeFrame(Message message)
    {
        if (message is null) throw new ArgumentNullException(nameof(message));
        var w = new PayloadWriter();
        w.U32(0); // length placeholder
        w.U16((ushort)message.Type);
        message.Write(w);
        int length = w.Length - 4;
        if (length > ProtocolConstants.MaxFrameLength)
            throw new InvalidOperationException($"{message.Type} frame of {length} bytes exceeds the {ProtocolConstants.MaxFrameLength} byte cap.");
        LittleEndian.WriteU32(w.Buffer, 0, (uint)length);
        var frame = new byte[w.Length];
        Array.Copy(w.Buffer, frame, w.Length);
        return frame;
    }

    /// <summary>Encodes only the payload (no header). Useful for comparisons.</summary>
    public static byte[] EncodePayload(Message message)
    {
        var w = new PayloadWriter();
        message.Write(w);
        var payload = new byte[w.Length];
        Array.Copy(w.Buffer, payload, w.Length);
        return payload;
    }

    /// <summary>Decodes a complete frame produced by <see cref="EncodeFrame"/>.</summary>
    public static Message DecodeFrame(byte[] frame)
    {
        if (frame.Length < HeaderSize) throw new ProtocolDecodeException("Frame shorter than header.");
        uint length = LittleEndian.ReadU32(frame, 0);
        if (length != frame.Length - 4) throw new ProtocolDecodeException("Frame length field does not match buffer.");
        var type = (MessageType)LittleEndian.ReadU16(frame, 4);
        return DecodePayload(type, frame, HeaderSize, frame.Length - HeaderSize);
    }

    /// <summary>Decodes a payload of the given type. Throws <see cref="ProtocolDecodeException"/> on any malformed input.</summary>
    public static Message DecodePayload(MessageType type, byte[] buffer, int offset, int count)
    {
        var r = new PayloadReader(buffer, offset, count);
        Message m;
        try
        {
            m = type switch
            {
                MessageType.Hello => Hello.Read(r),
                MessageType.Welcome => Welcome.Read(r),
                MessageType.Error => ErrorMessage.Read(r),
                MessageType.Goodbye => Goodbye.Read(r),
                MessageType.Ping => Ping.Read(r),
                MessageType.Pong => Pong.Read(r),
                MessageType.SnapshotBegin => SnapshotBegin.Read(r),
                MessageType.SnapshotEnd => SnapshotEnd.Read(r),
                MessageType.DeltaBegin => DeltaBegin.Read(r),
                MessageType.DeltaEnd => DeltaEnd.Read(r),
                MessageType.MeshDefine => MeshDefine.Read(r),
                MessageType.MeshRelease => MeshRelease.Read(r),
                MessageType.InstanceUpsert => InstanceUpsert.Read(r),
                MessageType.InstanceRemove => InstanceRemove.Read(r),
                MessageType.MaterialUpsert => MaterialUpsert.Read(r),
                MessageType.LayerUpsert => LayerUpsert.Read(r),
                MessageType.Camera => CameraMessage.Read(r),
                MessageType.Environment => EnvironmentMessage.Read(r),
                MessageType.MaterialRemove => MaterialRemove.Read(r),
                MessageType.LayerRemove => LayerRemove.Read(r),
                MessageType.RequestSnapshot => RequestSnapshot.Read(r),
                MessageType.Applied => Applied.Read(r),
                MessageType.MeshesReceived => MeshesReceived.Read(r),
                _ when ViewSettingsProtocol.IsViewSettings(type) => ViewSettingsProtocol.Read(type, r),
                _ when MaterialLibraryProtocol.IsMaterialLibrary(type) => MaterialLibraryProtocol.Read(type, r),
                _ => throw new ProtocolDecodeException($"Unknown message type {(ushort)type}."),
            };
        }
        catch (ProtocolDecodeException) { throw; }
        catch (Exception e) { throw new ProtocolDecodeException($"Failed to decode {type}: {e.Message}", e); }
        if (r.Remaining != 0) throw new ProtocolDecodeException($"{type} payload has {r.Remaining} trailing bytes.");
        return m;
    }
}
