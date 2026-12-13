using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace Rhinoscape.App.Rendering;

/// <summary>
/// Minimal dependency-free PNG encoder for RGBA8 frames (works headless, no
/// Avalonia needed). Input is premultiplied (as rs_frame_read_display returns);
/// PNG stores straight alpha, so colour is un-premultiplied on the way out.
/// </summary>
public static class PngWriter
{
    public static void Write(string path, ReadOnlySpan<byte> rgbaPremultiplied, int width, int height, int stride,
                             CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string destination = Path.GetFullPath(path);
        string dir = Path.GetDirectoryName(destination)!;
        Directory.CreateDirectory(dir);
        // Only replace an existing image after the entire new PNG is closed.
        string temp = Path.Combine(dir, $".rhinoscape-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var fs = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                Write(fs, rgbaPremultiplied, width, height, stride);
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temp, destination, overwrite: true);
        }
        finally { File.Delete(temp); }
    }

    public static void Write(Stream output, ReadOnlySpan<byte> rgbaPremultiplied, int width, int height, int stride)
    {
        if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width), "empty image");
        if (stride < width * 4 || rgbaPremultiplied.Length < stride * (height - 1) + width * 4)
            throw new ArgumentException("pixel buffer too small for the given size and stride");

        output.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);

        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr, width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr[4..], height);
        ihdr[8] = 8;  // bit depth
        ihdr[9] = 6;  // colour type RGBA
        ihdr[10] = 0; ihdr[11] = 0; ihdr[12] = 0;
        WriteChunk(output, "IHDR", ihdr);

        // sRGB chunk: the display buffer is sRGB-encoded.
        WriteChunk(output, "sRGB", [0]);

        using var idat = new MemoryStream();
        using (var z = new ZLibStream(idat, CompressionLevel.Fastest, leaveOpen: true))
        {
            var row = new byte[1 + width * 4];
            var rowPixels = row.AsSpan(1);
            int rowBytes = width * 4;
            for (int y = 0; y < height; y++)
            {
                row[0] = 0; // filter: none
                var src = rgbaPremultiplied.Slice(y * stride, rowBytes);
                src.CopyTo(rowPixels);
                for (int x = 0; x < rowBytes; x += 4)
                {
                    byte a = rowPixels[x + 3];
                    if (a == 255 || a == 0) continue;
                    rowPixels[x] = (byte)Math.Min(255, (rowPixels[x] * 255 + a / 2) / a);
                    rowPixels[x + 1] = (byte)Math.Min(255, (rowPixels[x + 1] * 255 + a / 2) / a);
                    rowPixels[x + 2] = (byte)Math.Min(255, (rowPixels[x + 2] * 255 + a / 2) / a);
                }
                z.Write(row);
            }
        }
        WriteChunk(output, "IDAT", idat.GetBuffer().AsSpan(0, (int)idat.Length));
        WriteChunk(output, "IEND", []);
    }

    private static void WriteChunk(Stream s, string type, ReadOnlySpan<byte> data)
    {
        Span<byte> header = stackalloc byte[8];
        BinaryPrimitives.WriteInt32BigEndian(header, data.Length);
        Encoding.ASCII.GetBytes(type, header[4..]);
        s.Write(header);
        s.Write(data);
        uint crc = Crc32.Update(0xFFFFFFFFu, header[4..]);
        crc = Crc32.Update(crc, data) ^ 0xFFFFFFFFu;
        Span<byte> c = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(c, crc);
        s.Write(c);
    }

    private static class Crc32
    {
        private static readonly uint[] T0 = new uint[256];
        private static readonly uint[] T1 = new uint[256];
        private static readonly uint[] T2 = new uint[256];
        private static readonly uint[] T3 = new uint[256];

        static Crc32()
        {
            for (uint n = 0; n < 256; n++)
            {
                uint c = n;
                for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
                T0[n] = c;
            }
            for (uint n = 0; n < 256; n++)
            {
                uint c = T0[n];
                c = T0[c & 0xFF] ^ (c >> 8);
                T1[n] = c;
                c = T0[c & 0xFF] ^ (c >> 8);
                T2[n] = c;
                c = T0[c & 0xFF] ^ (c >> 8);
                T3[n] = c;
            }
        }

        public static uint Update(uint crc, ReadOnlySpan<byte> data)
        {
            int i = 0;
            int len = data.Length;
            while (i + 4 <= len)
            {
                crc ^= BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(i, 4));
                crc = T3[crc & 0xFF] ^ T2[(crc >> 8) & 0xFF] ^ T1[(crc >> 16) & 0xFF] ^ T0[crc >> 24];
                i += 4;
            }
            while (i < len) crc = T0[(crc ^ data[i++]) & 0xFF] ^ (crc >> 8);
            return crc;
        }
    }
}
