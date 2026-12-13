namespace Rhinoscape.Protocol;

/// <summary>A raw frame: type plus undecoded payload.</summary>
public readonly struct RawFrame
{
    public RawFrame(MessageType type, byte[] payload) { Type = type; Payload = payload; }
    public MessageType Type { get; }
    public byte[] Payload { get; }
}

/// <summary>
/// Reads frames (u32 length, u16 type, payload) from a stream. Robust to partial
/// reads. A length outside [2, 16 MiB] desynchronises the stream and is fatal
/// (throws <see cref="ProtocolDecodeException"/>;
/// the caller must drop the connection). Payload decode errors are not this class's concern.
/// </summary>
public sealed class FrameReader
{
    private const int ReadBufferSize = 64 * 1024;
    private readonly Stream _stream;
    private readonly byte[] _header = new byte[MessageCodec.HeaderSize];
    private readonly byte[] _buf = new byte[ReadBufferSize];
    private int _pos;
    private int _len;

    public FrameReader(Stream stream) { _stream = stream ?? throw new ArgumentNullException(nameof(stream)); }

    /// <summary>Reads the next frame, or returns null on a clean end of stream at a frame boundary.</summary>
    public async Task<RawFrame?> ReadFrameAsync(CancellationToken ct = default)
    {
        int got = await ReadAtLeastAsync(_header, 0, _header.Length, ct).ConfigureAwait(false);
        if (got == 0) return null;
        if (got < _header.Length) throw new EndOfStreamException("Stream ended inside a frame header.");
        uint length = LittleEndian.ReadU32(_header, 0);
        if (length < 2 || length > ProtocolConstants.MaxFrameLength)
            throw new ProtocolDecodeException($"Invalid frame length {length}.");
        var type = (MessageType)LittleEndian.ReadU16(_header, 4);
        var payload = new byte[length - 2];
        got = await ReadAtLeastAsync(payload, 0, payload.Length, ct).ConfigureAwait(false);
        if (got < payload.Length) throw new EndOfStreamException("Stream ended inside a frame payload.");
        return new RawFrame(type, payload);
    }

    /// <summary>Reads until <paramref name="count"/> bytes or end of stream; returns bytes read.</summary>
    private async Task<int> ReadAtLeastAsync(byte[] dst, int offset, int count, CancellationToken ct)
    {
        int total = 0;
        while (total < count)
        {
            int avail = _len - _pos;
            if (avail > 0)
            {
                int take = Math.Min(avail, count - total);
                Buffer.BlockCopy(_buf, _pos, dst, offset + total, take);
                _pos += take;
                total += take;
                continue;
            }
            int remaining = count - total;
            if (remaining >= _buf.Length)
            {
                int n = await _stream.ReadAsync(dst, offset + total, remaining, ct).ConfigureAwait(false);
                if (n == 0) break;
                total += n;
            }
            else
            {
                // Empty the buffer first: if the read is cancelled or throws, nothing
                // already consumed may be replayed by a later read.
                _pos = 0;
                _len = 0;
                _len = await _stream.ReadAsync(_buf, 0, _buf.Length, ct).ConfigureAwait(false);
                if (_len == 0) break;
            }
        }
        return total;
    }
}

/// <summary>Writes frames to a stream. Not thread-safe; <see cref="PipeConnection"/> serialises writes.</summary>
public sealed class FrameWriter
{
    private readonly Stream _stream;
    public FrameWriter(Stream stream) { _stream = stream ?? throw new ArgumentNullException(nameof(stream)); }

    public Task WriteAsync(Message message, CancellationToken ct = default) => WriteFrameAsync(MessageCodec.EncodeFrame(message), ct);

    public async Task WriteFrameAsync(byte[] frame, CancellationToken ct = default)
    {
        await _stream.WriteAsync(frame, 0, frame.Length, ct).ConfigureAwait(false);
        await _stream.FlushAsync(ct).ConfigureAwait(false);
    }
}
