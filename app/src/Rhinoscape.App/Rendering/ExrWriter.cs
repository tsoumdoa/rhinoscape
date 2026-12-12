using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;

namespace Rhinoscape.App.Rendering;

/// <summary>
/// One EXR channel taken from interleaved 32-bit float data: pixel (x, y) of the
/// channel is <c>Pixels[y * StrideFloats + x * Components + Offset]</c>.
/// </summary>
/// <param name="Name">Channel name as stored in the file, e.g. "R", "A", "Z", "N.X" or "diffuse.R".</param>
/// <param name="Pixels">Interleaved source buffer. Several channels may share the same array.</param>
/// <param name="Components">Floats per pixel in <paramref name="Pixels"/> (4 for RGBA, 1 for a plain plane).</param>
/// <param name="Offset">Index of this channel's float within a pixel, 0 &lt;= Offset &lt; Components.</param>
/// <param name="StrideFloats">Floats per row, at least width * Components.</param>
public sealed record ExrChannel(string Name, float[] Pixels, int Components, int Offset, int StrideFloats);

/// <summary>
/// Minimal dependency-free OpenEXR 2 encoder: single-part, scanline, uncompressed,
/// 32-bit FLOAT channels, first row at the top (INCREASING_Y). Float bit patterns
/// (including ±infinity, NaN and -0) are written unchanged.
/// </summary>
public static class ExrWriter
{
    private const int PixelTypeFloat = 2;
    private const int MaxShortName = 31;   // longer names need the "long names" version flag
    private const int MaxLongName = 255;
    private const int LongNamesFlag = 0x400;

    public static void Write(string path, int width, int height, IReadOnlyList<ExrChannel> channels,
                             CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var sorted = Validate(width, height, channels);
        cancellationToken.ThrowIfCancellationRequested();

        string destination = Path.GetFullPath(path);
        string dir = Path.GetDirectoryName(destination)!;
        Directory.CreateDirectory(dir);
        // Only replace an existing image after the entire new EXR is closed.
        string temp = Path.Combine(dir, $".rhinoscape-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var fs = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                                           bufferSize: 1 << 16))
            {
                WriteCore(fs, width, height, sorted, cancellationToken);
                fs.Flush(flushToDisk: true);
            }
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temp, destination, overwrite: true);
        }
        finally { File.Delete(temp); }
    }

    private readonly record struct Prepared(ExrChannel Channel, byte[] NameUtf8);

    private static Prepared[] Validate(int width, int height, IReadOnlyList<ExrChannel> channels)
    {
        if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width), width, "width must be positive");
        if (height <= 0) throw new ArgumentOutOfRangeException(nameof(height), height, "height must be positive");
        ArgumentNullException.ThrowIfNull(channels);
        if (channels.Count == 0) throw new ArgumentException("at least one channel is required", nameof(channels));

        var prepared = new Prepared[channels.Count];
        for (int i = 0; i < channels.Count; i++)
        {
            var c = channels[i] ?? throw new ArgumentException($"channel {i} is null", nameof(channels));
            if (string.IsNullOrEmpty(c.Name))
                throw new ArgumentException($"channel {i} has an empty name", nameof(channels));
            if (c.Name.Contains('\0'))
                throw new ArgumentException($"channel name '{c.Name}' contains a NUL character", nameof(channels));
            byte[] name;
            try { name = new UTF8Encoding(false, throwOnInvalidBytes: true).GetBytes(c.Name); }
            catch (EncoderFallbackException)
            {
                throw new ArgumentException($"channel name '{c.Name}' is not valid Unicode", nameof(channels));
            }
            if (name.Length > MaxLongName)
                throw new ArgumentException($"channel name '{c.Name}' is longer than {MaxLongName} bytes", nameof(channels));
            if (c.Pixels is null)
                throw new ArgumentException($"channel '{c.Name}' has no pixel buffer", nameof(channels));
            if (c.Components < 1)
                throw new ArgumentException($"channel '{c.Name}': Components must be at least 1", nameof(channels));
            if (c.Offset < 0 || c.Offset >= c.Components)
                throw new ArgumentException($"channel '{c.Name}': Offset must be in [0, Components)", nameof(channels));
            long rowFloats = (long)width * c.Components;
            if (c.StrideFloats < rowFloats)
                throw new ArgumentException($"channel '{c.Name}': StrideFloats is smaller than width * Components", nameof(channels));
            long lastIndex = (long)(height - 1) * c.StrideFloats + (long)(width - 1) * c.Components + c.Offset;
            if (lastIndex >= c.Pixels.Length)
                throw new ArgumentException(
                    $"channel '{c.Name}': pixel buffer of {c.Pixels.Length} floats is too small for {width}x{height}", nameof(channels));
            prepared[i] = new Prepared(c, name);
        }

        // EXR requires the channel list (and per-line data) in strcmp order of the names.
        Array.Sort(prepared, (a, b) => a.NameUtf8.AsSpan().SequenceCompareTo(b.NameUtf8));
        for (int i = 1; i < prepared.Length; i++)
            if (prepared[i].NameUtf8.AsSpan().SequenceEqual(prepared[i - 1].NameUtf8))
                throw new ArgumentException($"duplicate channel name '{prepared[i].Channel.Name}'", nameof(channels));

        // Each uncompressed scanline chunk stores its byte count as int32.
        long lineBytes = (long)width * prepared.Length * sizeof(float);
        if (lineBytes > int.MaxValue - 8)
            throw new ArgumentException("image is too wide for an EXR scanline", nameof(width));
        return prepared;
    }

    private static void WriteCore(Stream output, int width, int height, Prepared[] channels, CancellationToken ct)
    {
        byte[] header = BuildHeader(width, height, channels);
        output.Write(header);

        int lineBytes = width * channels.Length * sizeof(float);
        long chunkSize = 8L + lineBytes;              // int32 y + int32 size + data
        long firstChunk = header.Length + 8L * height; // after the offset table

        // Offset table: one uint64 file offset per scanline (uncompressed = 1 line per chunk).
        var table = new byte[8 * Math.Min(height, 8192)];
        for (int y0 = 0; y0 < height; y0 += 8192)
        {
            int n = Math.Min(8192, height - y0);
            for (int i = 0; i < n; i++)
                BinaryPrimitives.WriteUInt64LittleEndian(table.AsSpan(i * 8), (ulong)(firstChunk + (y0 + i) * chunkSize));
            output.Write(table, 0, n * 8);
        }

        var line = new byte[8 + lineBytes];
        BinaryPrimitives.WriteInt32LittleEndian(line.AsSpan(4), lineBytes);
        for (int y = 0; y < height; y++)
        {
            if ((y & 15) == 0) ct.ThrowIfCancellationRequested();
            BinaryPrimitives.WriteInt32LittleEndian(line, y);
            var dst = line.AsSpan(8);
            foreach (var p in channels)
            {
                var c = p.Channel;
                var plane = dst[..(width * sizeof(float))];
                dst = dst[(width * sizeof(float))..];
                int start = y * c.StrideFloats + c.Offset;
                if (c.Components == 1 && BitConverter.IsLittleEndian)
                {
                    MemoryMarshal.AsBytes(c.Pixels.AsSpan(start, width)).CopyTo(plane);
                }
                else
                {
                    // Copy raw bits so NaN payloads survive exactly.
                    var bits = MemoryMarshal.Cast<float, int>(c.Pixels.AsSpan());
                    int step = c.Components;
                    if (BitConverter.IsLittleEndian)
                    {
                        var outBits = MemoryMarshal.Cast<byte, int>(plane);
                        for (int x = 0, s = start; x < outBits.Length; x++, s += step) outBits[x] = bits[s];
                    }
                    else
                    {
                        for (int x = 0, s = start; x < width; x++, s += step)
                            BinaryPrimitives.WriteInt32LittleEndian(plane[(x * 4)..], bits[s]);
                    }
                }
            }
            output.Write(line);
        }
    }

    private static byte[] BuildHeader(int width, int height, Prepared[] channels)
    {
        using var ms = new MemoryStream();
        bool longNames = channels.Any(c => c.NameUtf8.Length > MaxShortName);
        WriteI32(ms, 20000630);                        // magic 76 2f 31 01
        WriteI32(ms, 2 | (longNames ? LongNamesFlag : 0)); // version 2, single-part scanline

        // channels (chlist): name\0, pixelType, pLinear, 3 reserved, xSampling, ySampling; list ends with \0.
        int chlistSize = 1 + channels.Sum(c => c.NameUtf8.Length + 1 + 16);
        BeginAttribute(ms, "channels", "chlist", chlistSize);
        foreach (var c in channels)
        {
            ms.Write(c.NameUtf8);
            ms.WriteByte(0);
            WriteI32(ms, PixelTypeFloat);
            ms.Write([0, 0, 0, 0]);  // pLinear + reserved
            WriteI32(ms, 1);
            WriteI32(ms, 1);
        }
        ms.WriteByte(0);

        BeginAttribute(ms, "compression", "compression", 1);
        ms.WriteByte(0);                                 // NO_COMPRESSION

        BeginAttribute(ms, "dataWindow", "box2i", 16);
        WriteBox(ms, width, height);
        BeginAttribute(ms, "displayWindow", "box2i", 16);
        WriteBox(ms, width, height);

        BeginAttribute(ms, "lineOrder", "lineOrder", 1);
        ms.WriteByte(0);                                 // INCREASING_Y

        BeginAttribute(ms, "pixelAspectRatio", "float", 4);
        WriteF32(ms, 1f);
        BeginAttribute(ms, "screenWindowCenter", "v2f", 8);
        WriteF32(ms, 0f);
        WriteF32(ms, 0f);
        BeginAttribute(ms, "screenWindowWidth", "float", 4);
        WriteF32(ms, 1f);

        ms.WriteByte(0);                                 // end of header
        return ms.ToArray();
    }

    private static void BeginAttribute(Stream s, string name, string type, int size)
    {
        s.Write(Encoding.ASCII.GetBytes(name));
        s.WriteByte(0);
        s.Write(Encoding.ASCII.GetBytes(type));
        s.WriteByte(0);
        WriteI32(s, size);
    }

    private static void WriteBox(Stream s, int width, int height)
    {
        WriteI32(s, 0);
        WriteI32(s, 0);
        WriteI32(s, width - 1);
        WriteI32(s, height - 1);
    }

    private static void WriteI32(Stream s, int v)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(b, v);
        s.Write(b);
    }

    private static void WriteF32(Stream s, float v)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteSingleLittleEndian(b, v);
        s.Write(b);
    }
}
