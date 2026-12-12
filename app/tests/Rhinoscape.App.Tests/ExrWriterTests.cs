using System.Buffers.Binary;
using System.Text;
using Rhinoscape.App.Rendering;

namespace Rhinoscape.App.Tests;

public sealed class ExrWriterTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "rhinoscape-exr-" + Guid.NewGuid().ToString("N"));

    public ExrWriterTests() => Directory.CreateDirectory(_dir);

    private static void WriteExr(string path, int width, int height, ExrChannel[] channels) =>
        ExrWriter.Write(path, width, height, channels, TestContext.Current.CancellationToken);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private static float[] Rgba(int w, int h, int stride)
    {
        var p = new float[stride * h];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int i = y * stride + x * 4;
                p[i] = x + 0.25f; p[i + 1] = y + 0.5f; p[i + 2] = -(x * 100 + y); p[i + 3] = 0.75f;
            }
        return p;
    }

    [Fact]
    public void RgbaAndDepth_RoundTripThroughIndependentParser()
    {
        const int w = 5, h = 3;
        var rgba = Rgba(w, h, w * 4);
        var z = new float[w * h];
        for (int i = 0; i < z.Length; i++) z[i] = i * 1.5f;
        z[0] = float.PositiveInfinity;
        z[1] = float.NegativeInfinity;
        z[2] = -0f;
        z[3] = BitConverter.Int32BitsToSingle(0x7FC01234); // NaN with payload
        z[4] = float.Epsilon;
        z[5] = float.MaxValue;
        string path = Path.Combine(_dir, "beauty.exr");

        WriteExr(path, w, h,
        [
            new ExrChannel("R", rgba, 4, 0, w * 4),
            new ExrChannel("G", rgba, 4, 1, w * 4),
            new ExrChannel("B", rgba, 4, 2, w * 4),
            new ExrChannel("A", rgba, 4, 3, w * 4),
            new ExrChannel("Z", z, 1, 0, w),
        ]);

        var exr = ExrFile.Parse(File.ReadAllBytes(path));
        Assert.Equal(["A", "B", "G", "R", "Z"], exr.ChannelNames); // strcmp order, as EXR requires
        Assert.Equal(2, exr.Version);
        Assert.Equal((0, 0, w - 1, h - 1), exr.DataWindow);
        Assert.Equal((0, 0, w - 1, h - 1), exr.DisplayWindow);
        Assert.Equal(0, exr.Compression);
        Assert.Equal(0, exr.LineOrder);
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int i = (y * w + x) * 4;
                Assert.Equal(rgba[i], exr.Get("R", x, y));
                Assert.Equal(rgba[i + 1], exr.Get("G", x, y));
                Assert.Equal(rgba[i + 2], exr.Get("B", x, y));
                Assert.Equal(rgba[i + 3], exr.Get("A", x, y));
                Assert.Equal(BitConverter.SingleToInt32Bits(z[y * w + x]),
                             BitConverter.SingleToInt32Bits(exr.Get("Z", x, y)));
            }
    }

    [Fact]
    public void HonoursRowStridePaddingAndOffsets()
    {
        const int w = 3, h = 4, stride = w * 4 + 7; // padded rows
        var rgba = Rgba(w, h, stride);
        for (int y = 0; y < h; y++)
            for (int k = w * 4; k < stride; k++) rgba[y * stride + k] = float.NaN; // poison padding
        string path = Path.Combine(_dir, "strided.exr");

        WriteExr(path, w, h, [new ExrChannel("Y", rgba, 4, 2, stride)]);

        var exr = ExrFile.Parse(File.ReadAllBytes(path));
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                Assert.Equal(rgba[y * stride + x * 4 + 2], exr.Get("Y", x, y));
    }

    [Fact]
    public void ArbitraryAovNames_IncludingLongAndUnicode()
    {
        const int w = 2, h = 2;
        var normals = new float[w * h * 3];
        for (int i = 0; i < normals.Length; i++) normals[i] = i / 10f;
        var mist = new float[] { 1, 2, 3, 4 };
        string longName = "lightgroup." + new string('x', 40) + ".R"; // > 31 bytes: needs long-names flag
        string unicode = "Ébauche.Y";
        string path = Path.Combine(_dir, "aov.exr");

        WriteExr(path, w, h,
        [
            new ExrChannel("N.X", normals, 3, 0, w * 3),
            new ExrChannel("N.Y", normals, 3, 1, w * 3),
            new ExrChannel("N.Z", normals, 3, 2, w * 3),
            new ExrChannel(longName, mist, 1, 0, w),
            new ExrChannel(unicode, mist, 1, 0, w),
            new ExrChannel("diffuse_direct.R", mist, 1, 0, w),
        ]);

        var exr = ExrFile.Parse(File.ReadAllBytes(path));
        Assert.Equal(2 | 0x400, exr.Version);
        Assert.Equal(["N.X", "N.Y", "N.Z", "diffuse_direct.R", longName, unicode], exr.ChannelNames);
        Assert.Equal(normals[(1 * w + 1) * 3 + 1], exr.Get("N.Y", 1, 1));
        Assert.Equal(4f, exr.Get(longName, 1, 1));
        Assert.Equal(3f, exr.Get(unicode, 0, 1));
    }

    [Fact]
    public void ShortNamesDoNotSetLongNamesFlag()
    {
        string path = Path.Combine(_dir, "short.exr");
        WriteExr(path, 1, 1, [new ExrChannel(new string('a', 31), [1f], 1, 0, 1)]);
        Assert.Equal(2, ExrFile.Parse(File.ReadAllBytes(path)).Version);
    }

    [Fact]
    public void ReplacesExistingFileAndLeavesNoTempFiles()
    {
        string path = Path.Combine(_dir, "nested", "deeper", "out.exr");
        WriteExr(path, 1, 1, [new ExrChannel("Y", [1f], 1, 0, 1)]);
        WriteExr(path, 2, 1, [new ExrChannel("Y", [7f, 8f], 1, 0, 2)]);

        var exr = ExrFile.Parse(File.ReadAllBytes(path));
        Assert.Equal((0, 0, 1, 0), exr.DataWindow);
        Assert.Equal(8f, exr.Get("Y", 1, 0));
        Assert.Equal(["out.exr"], Directory.GetFiles(Path.GetDirectoryName(path)!).Select(Path.GetFileName));
    }

    [Fact]
    public void CancelledWrite_DoesNotTouchExistingFile()
    {
        string path = Path.Combine(_dir, "keep.exr");
        File.WriteAllText(path, "original");
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.ThrowsAny<OperationCanceledException>(() =>
            ExrWriter.Write(path, 1, 1, [new ExrChannel("Y", [1f], 1, 0, 1)], cts.Token));

        Assert.Equal("original", File.ReadAllText(path));
        Assert.Equal(["keep.exr"], Directory.GetFiles(_dir).Select(Path.GetFileName));
    }

    public static TheoryData<string, int, int, ExrChannel[]> InvalidInputs()
    {
        var px = new float[16];
        return new()
        {
            { "zero width", 0, 1, [new("Y", px, 1, 0, 1)] },
            { "negative height", 1, -1, [new("Y", px, 1, 0, 1)] },
            { "no channels", 1, 1, [] },
            { "null channel", 1, 1, [null!] },
            { "empty name", 1, 1, [new("", px, 1, 0, 1)] },
            { "nul in name", 1, 1, [new("a\0b", px, 1, 0, 1)] },
            { "lone surrogate", 1, 1, [new("a\ud800", px, 1, 0, 1)] },
            { "name too long", 1, 1, [new(new string('n', 256), px, 1, 0, 1)] },
            { "duplicate", 1, 1, [new("R", px, 1, 0, 1), new("R", px, 1, 0, 1)] },
            { "null pixels", 1, 1, [new("Y", null!, 1, 0, 1)] },
            { "zero components", 1, 1, [new("Y", px, 0, 0, 1)] },
            { "offset out of pixel", 1, 1, [new("Y", px, 4, 4, 4)] },
            { "negative offset", 1, 1, [new("Y", px, 4, -1, 4)] },
            { "stride too small", 2, 1, [new("Y", px, 4, 0, 7)] },
            { "buffer too small", 2, 2, [new("Y", px, 4, 3, 10)] },
        };
    }

    [Theory]
    [MemberData(nameof(InvalidInputs))]
    public void InvalidInput_ThrowsAndDoesNotTouchExistingFile(string why, int w, int h, ExrChannel[] channels)
    {
        string path = Path.Combine(_dir, "keep.exr");
        File.WriteAllText(path, "original");

        Assert.ThrowsAny<ArgumentException>(() => WriteExr(path, w, h, channels));

        Assert.True(File.ReadAllText(path) == "original", why);
        Assert.Equal(["keep.exr"], Directory.GetFiles(_dir).Select(Path.GetFileName));
    }

    [Fact]
    public void BufferExactlyLargeEnoughIsAccepted()
    {
        // Last pixel of last row ends exactly at the buffer end (no trailing stride padding).
        var px = new float[(2 - 1) * 14 + (3 - 1) * 4 + 3 + 1];
        px[^1] = 42f;
        string path = Path.Combine(_dir, "tight.exr");
        WriteExr(path, 3, 2, [new ExrChannel("A", px, 4, 3, 14)]);
        Assert.Equal(42f, ExrFile.Parse(File.ReadAllBytes(path)).Get("A", 2, 1));
    }

    [Fact]
    public void LargeImageHasCorrectSizeAndOffsets()
    {
        const int w = 1920, h = 1080;
        var rgba = new float[w * h * 4];
        for (int i = 0; i < rgba.Length; i++) rgba[i] = i * 0.001f;
        string path = Path.Combine(_dir, "big.exr");
        WriteExr(path, w, h,
        [
            new ExrChannel("R", rgba, 4, 0, w * 4), new ExrChannel("G", rgba, 4, 1, w * 4),
            new ExrChannel("B", rgba, 4, 2, w * 4), new ExrChannel("A", rgba, 4, 3, w * 4),
        ]);
        var exr = ExrFile.Parse(File.ReadAllBytes(path));
        Assert.Equal(exr.HeaderEnd + 8L * h + h * (8L + w * 16L), exr.FileLength);
        Assert.Equal(rgba[(1079 * w + 1919) * 4 + 1], exr.Get("G", 1919, 1079));
    }

    /// <summary>
    /// Small, deliberately separate reader for uncompressed scanline FLOAT EXR files,
    /// written from the OpenEXR file layout spec. It walks the offset table rather than
    /// assuming positions, and checks the per-chunk y and size fields.
    /// </summary>
    private sealed class ExrFile
    {
        public int Version;
        public List<string> ChannelNames = [];
        public (int, int, int, int) DataWindow, DisplayWindow;
        public int Compression = -1, LineOrder = -1;
        public int HeaderEnd;
        public long FileLength;
        private readonly Dictionary<string, float[]> _planes = [];
        private int _w;

        public float Get(string name, int x, int y) => _planes[name][y * _w + x];

        public static ExrFile Parse(byte[] b)
        {
            var f = new ExrFile { FileLength = b.Length };
            Assert.Equal([0x76, 0x2f, 0x31, 0x01], b[..4]);
            f.Version = BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(4));
            Assert.Equal(2, f.Version & 0xFF);
            Assert.Equal(0, f.Version & 0x200); // not tiled
            int p = 8;
            var attrs = new HashSet<string>();
            while (b[p] != 0)
            {
                string name = ReadZ(b, ref p), type = ReadZ(b, ref p);
                int size = BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(p)); p += 4;
                var v = b.AsSpan(p, size);
                Assert.True(attrs.Add(name), $"duplicate attribute {name}");
                switch (name)
                {
                    case "channels":
                        Assert.Equal("chlist", type);
                        int q = 0;
                        while (v[q] != 0)
                        {
                            int e = v[q..].IndexOf((byte)0);
                            f.ChannelNames.Add(Encoding.UTF8.GetString(v.Slice(q, e)));
                            q += e + 1;
                            Assert.Equal(2, BinaryPrimitives.ReadInt32LittleEndian(v[q..]));      // FLOAT
                            Assert.Equal(1, BinaryPrimitives.ReadInt32LittleEndian(v[(q + 8)..])); // xSampling
                            Assert.Equal(1, BinaryPrimitives.ReadInt32LittleEndian(v[(q + 12)..]));
                            q += 16;
                        }
                        Assert.Equal(size - 1, q);
                        break;
                    case "compression": Assert.Equal(1, size); f.Compression = v[0]; break;
                    case "lineOrder": Assert.Equal(1, size); f.LineOrder = v[0]; break;
                    case "dataWindow": f.DataWindow = Box(v); break;
                    case "displayWindow": f.DisplayWindow = Box(v); break;
                }
                p += size;
            }
            p++;
            f.HeaderEnd = p;
            foreach (var required in new[] { "channels", "compression", "dataWindow", "displayWindow",
                                             "lineOrder", "pixelAspectRatio", "screenWindowCenter", "screenWindowWidth" })
                Assert.Contains(required, attrs);

            var (x0, y0, x1, y1) = f.DataWindow;
            int w = f._w = x1 - x0 + 1, h = y1 - y0 + 1;
            foreach (var n in f.ChannelNames) f._planes[n] = new float[w * h];
            for (int line = 0; line < h; line++)
            {
                long off = (long)BinaryPrimitives.ReadUInt64LittleEndian(b.AsSpan(p + line * 8));
                int c = checked((int)off);
                Assert.Equal(y0 + line, BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(c)));
                Assert.Equal(w * 4 * f.ChannelNames.Count, BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(c + 4)));
                c += 8;
                foreach (var n in f.ChannelNames)
                    for (int x = 0; x < w; x++, c += 4)
                        f._planes[n][line * w + x] = BinaryPrimitives.ReadSingleLittleEndian(b.AsSpan(c));
            }
            return f;
        }

        private static (int, int, int, int) Box(ReadOnlySpan<byte> v) =>
            (BinaryPrimitives.ReadInt32LittleEndian(v), BinaryPrimitives.ReadInt32LittleEndian(v[4..]),
             BinaryPrimitives.ReadInt32LittleEndian(v[8..]), BinaryPrimitives.ReadInt32LittleEndian(v[12..]));

        private static string ReadZ(byte[] b, ref int p)
        {
            int e = Array.IndexOf(b, (byte)0, p);
            string s = Encoding.ASCII.GetString(b, p, e - p);
            p = e + 1;
            return s;
        }
    }
}
