using System.Buffers.Binary;
using Rhinoscape.Protocol;

namespace Rhinoscape.Protocol.Tests;

public class CodecTests
{
    public static IEnumerable<object[]> AllMessages()
    {
        var t = new double[16];
        for (int i = 0; i < 16; i++) t[i] = i * 1.25 - 3;
        yield return new object[] { new Hello { ProtocolVersion = 1, AppVersion = "0.0.1-dev ünïcødé" } };
        yield return new object[] { new Welcome { SessionId = Guid.NewGuid(), DocumentId = Guid.NewGuid(), DocumentName = "Haus.3dm", RhinoVersion = "8.14", UnitScaleToMetres = 0.001 } };
        yield return new object[] { new ErrorMessage { Code = ErrorCode.VersionMismatch, Message = "nope" } };
        yield return new object[] { new Goodbye { Reason = "document closed" } };
        yield return new object[] { new Ping { Nonce = 0xDEADBEEFCAFEUL } };
        yield return new object[] { new Pong { Nonce = ulong.MaxValue } };
        yield return new object[] { new SnapshotBegin { Revision = 42 } };
        yield return new object[] { new SnapshotEnd { Revision = 42, MeshCount = 1, InstanceCount = 2, MaterialCount = 3, LayerCount = 4, CameraCount = 1, EnvironmentCount = 1 } };
        yield return new object[] { new DeltaBegin { Revision = 43 } };
        yield return new object[] { new DeltaEnd { Revision = 43 } };
        yield return new object[] { new MeshDefine { MeshId = 0x0123456789ABCDEFUL, VertexCount = 24, TriangleCount = 12, HasNormals = true, HasUvs = false, MapName = @"Local\rhinoscape-x-1", Offset = 4096, Length = 720 } };
        yield return new object[] { new MeshRelease { MeshId = 7 } };
        yield return new object[] { new InstanceUpsert { InstanceId = 99, MeshId = 7, Transform = t, MaterialId = 3, LayerId = 2, ObjectIndex = 17, Visible = false, CastShadows = true } };
        yield return new object[] { new InstanceRemove { InstanceId = 99 } };
        yield return new object[] { new MaterialUpsert { MaterialId = 3, Name = "Oak", BaseColor = new Color3(0.4f, 0.25f, 0.1f), Metallic = 0.1f, Roughness = 0.6f, Specular = 0.4f, Transmission = 0.2f, Ior = 1.45f, Alpha = 0.9f, EmissionColor = new Color3(1, 0.5f, 0), EmissionStrength = 2, ThinWalled = true, BaseColorTexture = @"C:\tex\oak.png" } };
        yield return new object[] { new MaterialUpsert { MaterialId = 4, Name = "", BaseColorTexture = null } };
        foreach (var sample in MaterialCodecTests.Samples()) yield return sample; // F6 extension
        yield return new object[] { new LayerUpsert { LayerId = 2, FullPath = "Site::Buildings::Haus A", Color = new Color3(0.2f, 0.3f, 0.4f), Visible = false } };
        yield return new object[] { new CameraMessage { Projection = Projection.Parallel, Eye = new Vector3d(10, -20, 5), Target = new Vector3d(0, 0, 1), Up = new Vector3d(0, 0, 1), FovYDeg = 35, OrthoHeight = 12.5, LensShiftX = 0.1, LensShiftY = -0.2, NearClip = 0.05, FarClip = 5000, ViewportName = "Perspective", NamedView = "Entrance", FrustumAspect = 16.0 / 9 } };
        yield return new object[] { new MaterialRemove { MaterialId = 12 } };
        yield return new object[] { new LayerRemove { LayerId = 34 } };
        yield return new object[] { new EnvironmentMessage { Kind = EnvironmentKind.Hdri, SkyColor = new Color3(0.1f, 0.2f, 0.3f), Strength = 1.5f, SunDirection = new Vector3d(0.3, 0.4, 0.866), SunStrength = 4, SunAngleDeg = 1, HdriPath = @"D:\hdri\sky.exr", HdriRotationDeg = 90, GroundShadowCatcher = true } };
        yield return new object[] { new RequestSnapshot { Reason = "gap" } };
        yield return new object[] { new Applied { Revision = 43 } };
        yield return new object[] { new MeshesReceived { MapName = @"Local\rhinoscape-x-1" } };
        foreach (var sample in ViewSettingsCodecTests.Samples()) yield return sample; // 70-74
        foreach (var sample in MaterialLibraryCodecTests.Samples()) yield return sample; // 60-62
    }

    [Theory]
    [MemberData(nameof(AllMessages))]
    public void Every_message_round_trips(Message original)
    {
        var frame = MessageCodec.EncodeFrame(original);
        Assert.Equal((uint)(frame.Length - 4), BinaryPrimitives.ReadUInt32LittleEndian(frame));
        Assert.Equal((ushort)original.Type, BinaryPrimitives.ReadUInt16LittleEndian(frame.AsSpan(4)));

        var decoded = MessageCodec.DecodeFrame(frame);
        Assert.IsType(original.GetType(), decoded);
        Assert.Equivalent(original, decoded, strict: true);
        Assert.Equal(frame, MessageCodec.EncodeFrame(decoded));
    }

    [Fact]
    public void Lamp_payload_round_trips_and_rejects_invalid_counts_ground_and_vectors()
    {
        var lamp = new DocumentLight(LampKind.Spot, new(.8f, .6f, .2f), new(1, 2, 3), new(0, 0, -1),
            default, default, 60, 1.1f, .25f, true);
        var env = new EnvironmentMessage { GroundMode = 1, GroundElevation = -3.5, Lights = [lamp] };
        var frame = MessageCodec.EncodeFrame(env);
        var copy = Assert.IsType<EnvironmentMessage>(MessageCodec.DecodeFrame(frame));
        Assert.Equal(lamp, Assert.Single(copy.Lights));
        Assert.Equal(-3.5, copy.GroundElevation);
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(frame.Length - 129), uint.MaxValue);
        Assert.Throws<ProtocolDecodeException>(() => MessageCodec.DecodeFrame(frame));
        env.GroundElevation = double.NaN;
        Assert.Throws<ProtocolDecodeException>(() => MessageCodec.DecodeFrame(MessageCodec.EncodeFrame(env)));
        env.GroundElevation = 0;
        env.Lights = [new(LampKind.Point, default, new(double.NaN, 1, 1), default, default, default, 2, 0, 0, true)];
        Assert.Throws<ProtocolDecodeException>(() => MessageCodec.DecodeFrame(MessageCodec.EncodeFrame(env)));
    }

    [Fact]
    public void Samples_cover_every_message_type()
    {
        var covered = AllMessages().Select(o => ((Message)o[0]).Type).ToHashSet();
        foreach (MessageType t in Enum.GetValues(typeof(MessageType)))
            Assert.Contains(t, covered);
    }

    [Fact]
    public void Truncated_payload_throws_decode_exception()
    {
        var frame = MessageCodec.EncodeFrame(new Welcome { DocumentName = "x" });
        Assert.Throws<ProtocolDecodeException>(() => MessageCodec.DecodePayload(MessageType.Welcome, frame, 6, frame.Length - 7));
    }

    [Fact]
    public void Trailing_bytes_and_unknown_types_throw_decode_exception()
    {
        var payload = MessageCodec.EncodePayload(new Applied { Revision = 1 }).Concat(new byte[] { 0 }).ToArray();
        Assert.Throws<ProtocolDecodeException>(() => MessageCodec.DecodePayload(MessageType.Applied, payload, 0, payload.Length));
        Assert.Throws<ProtocolDecodeException>(() => MessageCodec.DecodePayload((MessageType)999, Array.Empty<byte>(), 0, 0));
        var badBool = MessageCodec.EncodePayload(new LayerUpsert());
        badBool[^1] = 7;
        Assert.Throws<ProtocolDecodeException>(() => MessageCodec.DecodePayload(MessageType.LayerUpsert, badBool, 0, badBool.Length));
    }

    /// <summary>Returns at most one byte per read: worst-case partial reads.</summary>
    private sealed class TrickleStream : MemoryStream
    {
        public TrickleStream(byte[] data) : base(data) { }
        public override int Read(byte[] buffer, int offset, int count) => base.Read(buffer, offset, Math.Min(count, 1));
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => Task.FromResult(Read(buffer, offset, count));
    }

    [Fact]
    public async Task Frame_reader_handles_partial_reads()
    {
        var all = AllMessages().Select(o => (Message)o[0]).ToList();
        var bytes = all.SelectMany(MessageCodec.EncodeFrame).ToArray();
        var reader = new FrameReader(new TrickleStream(bytes));
        foreach (var m in all)
        {
            var f = await reader.ReadFrameAsync();
            Assert.NotNull(f);
            Assert.Equal(m.Type, f!.Value.Type);
            Assert.Equivalent(m, MessageCodec.DecodePayload(f.Value.Type, f.Value.Payload, 0, f.Value.Payload.Length), strict: true);
        }
        Assert.Null(await reader.ReadFrameAsync());
    }

    /// <summary>Serves one scripted chunk per read; a null chunk throws once.</summary>
    private sealed class ScriptedStream : Stream
    {
        private readonly Queue<byte[]?> _chunks;
        public ScriptedStream(params byte[]?[] chunks) { _chunks = new Queue<byte[]?>(chunks); }
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_chunks.Count == 0) return 0;
            var chunk = _chunks.Dequeue() ?? throw new IOException("transient read failure");
            Assert.True(chunk.Length <= count);
            Buffer.BlockCopy(chunk, 0, buffer, offset, chunk.Length);
            return chunk.Length;
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct)
        {
            try { return Task.FromResult(Read(buffer, offset, count)); }
            catch (Exception ex) { return Task.FromException<int>(ex); }
        }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task Frame_reader_does_not_replay_buffered_bytes_after_a_failed_read()
    {
        var first = MessageCodec.EncodeFrame(new Ping { Nonce = 1 });
        var second = MessageCodec.EncodeFrame(new Pong { Nonce = 2 });
        var reader = new FrameReader(new ScriptedStream(first, null, second));

        var a = await reader.ReadFrameAsync();
        Assert.Equal(MessageType.Ping, a!.Value.Type);
        await Assert.ThrowsAsync<IOException>(() => reader.ReadFrameAsync());

        // The failed read must leave the buffer empty, not re-serve the Ping bytes.
        var b = await reader.ReadFrameAsync();
        Assert.NotNull(b);
        Assert.Equal(MessageType.Pong, b!.Value.Type);
        Assert.Null(await reader.ReadFrameAsync());
    }

    [Fact]
    public async Task Frame_reader_rejects_oversize_frames()
    {
        var header = new byte[6];
        BinaryPrimitives.WriteUInt32LittleEndian(header, ProtocolConstants.MaxFrameLength + 1u);
        var reader = new FrameReader(new MemoryStream(header));
        await Assert.ThrowsAsync<ProtocolDecodeException>(() => reader.ReadFrameAsync());
    }

    [Fact]
    public async Task Frame_reader_reports_truncated_stream()
    {
        var frame = MessageCodec.EncodeFrame(new Goodbye { Reason = "bye" });
        var reader = new FrameReader(new MemoryStream(frame, 0, frame.Length - 1));
        await Assert.ThrowsAsync<EndOfStreamException>(() => reader.ReadFrameAsync());
    }

    [Fact]
    public void Xxh64_matches_System_IO_Hashing()
    {
        var rng = new Random(7);
        foreach (int len in new[] { 0, 1, 3, 4, 7, 8, 15, 31, 32, 33, 63, 64, 65, 100, 1000, 4097 })
        {
            var data = new byte[len];
            rng.NextBytes(data);
            ulong expected = System.IO.Hashing.XxHash64.HashToUInt64(data);
            Assert.Equal(expected, Xxh64.Hash(data));
            Assert.Equal(System.IO.Hashing.XxHash64.HashToUInt64(data, 12345), Xxh64.Hash(data, 12345));

            // Streaming in odd chunk sizes gives the same result.
            var h = new Xxh64();
            for (int o = 0; o < len;)
            {
                int n = Math.Min(len - o, rng.Next(1, 40));
                h.Append(data.Skip(o).Take(n).ToArray());
                o += n;
            }
            Assert.Equal(expected, h.GetCurrentHash());
        }
    }

    [Fact]
    public void MeshHasher_equals_package_XxHash64_over_header_and_buffers()
    {
        var box = TestMeshes.Box(1, 2, 3);
        var reference = new System.IO.Hashing.XxHash64();
        var header = new byte[10];
        BinaryPrimitives.WriteUInt32LittleEndian(header, (uint)box.VertexCount);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4), (uint)box.TriangleCount);
        header[8] = 1; header[9] = 1;
        reference.Append(header);
        reference.Append(System.Runtime.InteropServices.MemoryMarshal.AsBytes(box.Positions.AsSpan()));
        reference.Append(System.Runtime.InteropServices.MemoryMarshal.AsBytes(box.Normals.AsSpan()));
        reference.Append(System.Runtime.InteropServices.MemoryMarshal.AsBytes(box.Uvs.AsSpan()));
        reference.Append(System.Runtime.InteropServices.MemoryMarshal.AsBytes(box.Indices.AsSpan()));
        Assert.Equal(reference.GetCurrentHashAsUInt64(), MeshHasher.Compute(box));
    }

    [Fact]
    public void Mesh_maps_round_trip_and_hash_is_content_based()
    {
        var box = TestMeshes.Box(1, 2, 3);
        var tri = TestMeshes.Triangle(2);
        ulong boxId = MeshHasher.Compute(box), triId = MeshHasher.Compute(tri);
        Assert.Equal(boxId, MeshHasher.Compute(TestMeshes.Box(1, 2, 3)));
        Assert.NotEqual(boxId, MeshHasher.Compute(TestMeshes.Box(1, 2, 3.0001f)));

        using var writer = new MeshMapWriter(Guid.NewGuid());
        var defs = writer.WriteMeshes(new[] { new KeyValuePair<ulong, MeshData>(triId, tri), new KeyValuePair<ulong, MeshData>(boxId, box) });
        Assert.Equal(2, defs.Count);
        Assert.Equal(defs[0].MapName, defs[1].MapName);
        Assert.Equal(0UL, defs[1].Offset % 16);
        Assert.False(defs[0].HasNormals);
        Assert.True(defs[1].HasUvs);

        using var reader = new MeshMapReader();
        Assert.True(tri.ContentEquals(reader.Read(defs[0])));
        Assert.True(box.ContentEquals(reader.Read(defs[1])));

        // Corrupt id → hash mismatch; unknown map → MeshMapException.
        var bad = MessageCodec.DecodeFrame(MessageCodec.EncodeFrame(defs[1])) as MeshDefine;
        bad!.MeshId ^= 1;
        Assert.Throws<MeshMapException>(() => reader.Read(bad));
        reader.Close(defs[0].MapName);
        Assert.True(writer.Release(defs[0].MapName));
        Assert.Equal(0, writer.LiveMapCount);
        Assert.Throws<MeshMapException>(() => reader.Read(defs[0]));
    }
}
