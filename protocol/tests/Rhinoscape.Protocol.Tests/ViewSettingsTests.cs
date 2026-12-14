using System.Collections.Concurrent;
using Rhinoscape.Protocol;

namespace Rhinoscape.Protocol.Tests;

/// <summary>Named-view settings messages 70-74 (design doc F10).</summary>
public class ViewSettingsCodecTests
{
    public static ViewSettings SampleSettings() => new()
    {
        Mode = "Clay", PresetId = "golden-hour", Lighting = "sunset", RotationDeg = 135, TimeOfDay = 17.5, ExposureEv = -0.7,
        Shadows = false, TransparentBackground = true, MaxSamples = 1024, ResolutionScale = 0.75,
    };

    /// <summary>One sample per message type; also fed into <see cref="CodecTests.AllMessages"/>.</summary>
    public static IEnumerable<object[]> Samples()
    {
        yield return new object[] { new NamedViewList
        {
            Views = { new NamedViewEntry { Name = "Entrance", HasSettings = true }, new NamedViewEntry { Name = "Hof · Süd" } },
            ActiveView = "Entrance",
        } };
        yield return new object[] { new NamedViewList() };
        yield return new object[] { new ViewSettingsSave { RequestId = 7, ViewName = "Entrance", Settings = SampleSettings() } };
        yield return new object[] { new ViewSettingsSave { RequestId = 8, ViewName = "Entrance", Remove = true } };
        yield return new object[] { new ViewSettingsRequest { RequestId = 9, ViewName = "Hof · Süd" } };
        yield return new object[] { new ViewSettingsApply { RequestId = 0, Reason = ViewSettingsReason.ViewRestored, ViewName = "Entrance", Settings = SampleSettings() } };
        yield return new object[] { new ViewSettingsResult { RequestId = 7, Status = ViewSettingsStatus.Saved, ViewName = "Entrance", Message = "ok" } };
    }

    [Theory]
    [MemberData(nameof(Samples))]
    public void View_settings_messages_round_trip(Message original)
    {
        var decoded = MessageCodec.DecodeFrame(MessageCodec.EncodeFrame(original));
        Assert.IsType(original.GetType(), decoded);
        Assert.Equivalent(original, decoded, strict: true);
        Assert.Equal(MessageCodec.EncodeFrame(original), MessageCodec.EncodeFrame(decoded));
    }

    [Fact]
    public void Type_ids_are_70_to_74()
    {
        Assert.Equal(70, (int)MessageType.NamedViewList);
        Assert.Equal(71, (int)MessageType.ViewSettingsSave);
        Assert.Equal(72, (int)MessageType.ViewSettingsRequest);
        Assert.Equal(73, (int)MessageType.ViewSettingsApply);
        Assert.Equal(74, (int)MessageType.ViewSettingsResult);
        Assert.All(Samples(), s => Assert.True(ViewSettingsProtocol.IsViewSettings(((Message)s[0]).Type)));
        Assert.False(ViewSettingsProtocol.IsViewSettings(MessageType.Camera));
    }

    [Fact]
    public void Directions_are_classified()
    {
        Assert.True(ViewSettingsProtocol.IsPluginToApp(new NamedViewList()));
        Assert.True(ViewSettingsProtocol.IsPluginToApp(new ViewSettingsApply()));
        Assert.True(ViewSettingsProtocol.IsPluginToApp(new ViewSettingsResult()));
        Assert.True(ViewSettingsProtocol.IsAppToPlugin(new ViewSettingsSave()));
        Assert.True(ViewSettingsProtocol.IsAppToPlugin(new ViewSettingsRequest()));
        Assert.False(ViewSettingsProtocol.IsAppToPlugin(new ViewSettingsApply()));
    }

    [Fact]
    public void Malformed_payloads_fail_to_decode()
    {
        // Unknown reason byte.
        var apply = MessageCodec.EncodePayload(new ViewSettingsApply { ViewName = "a", Settings = SampleSettings() });
        apply[4] = 9;
        Assert.Throws<ProtocolDecodeException>(() => MessageCodec.DecodePayload(MessageType.ViewSettingsApply, apply, 0, apply.Length));

        // Unknown status byte.
        var result = MessageCodec.EncodePayload(new ViewSettingsResult { ViewName = "a" });
        result[4] = 200;
        Assert.Throws<ProtocolDecodeException>(() => MessageCodec.DecodePayload(MessageType.ViewSettingsResult, result, 0, result.Length));

        // Non-finite numbers.
        var nan = SampleSettings();
        nan.ExposureEv = double.NaN;
        var save = MessageCodec.EncodePayload(new ViewSettingsSave { ViewName = "a", Settings = nan });
        Assert.Throws<ProtocolDecodeException>(() => MessageCodec.DecodePayload(MessageType.ViewSettingsSave, save, 0, save.Length));

        // List count above the cap.
        var list = MessageCodec.EncodePayload(new NamedViewList());
        BitConverter.GetBytes((uint)NamedViewList.MaxEntries + 1).CopyTo(list, 0);
        Assert.Throws<ProtocolDecodeException>(() => MessageCodec.DecodePayload(MessageType.NamedViewList, list, 0, list.Length));

        // Truncated.
        var req = MessageCodec.EncodePayload(new ViewSettingsRequest { RequestId = 1, ViewName = "Entrance" });
        Assert.Throws<ProtocolDecodeException>(() => MessageCodec.DecodePayload(MessageType.ViewSettingsRequest, req, 0, req.Length - 1));
    }

    [Fact]
    public void Settings_equality_covers_every_field()
    {
        var a = SampleSettings();
        Assert.Equal(a, a.Clone());
        var b = a.Clone(); b.MaxSamples++;
        Assert.NotEqual(a, b);
        var c = a.Clone(); c.TransparentBackground = !c.TransparentBackground;
        Assert.NotEqual(a, c);
    }
}

[Collection("pipes")]
public class ViewSettingsPipeTests
{
    private static readonly PipeConnectionOptions Relaxed = new() { PingInterval = TimeSpan.FromMilliseconds(300), MaxMissedPongs = 3 };

    private sealed class NullSink : ISceneSink
    {
        public volatile int Commits;
        public void Clear() { }
        public void SetMesh(ulong id, MeshData m) { }
        public void RemoveMesh(ulong id) { }
        public void SetInstance(InstanceUpsert i) { }
        public void RemoveInstance(ulong id) { }
        public void SetMaterial(MaterialUpsert m) { }
        public void SetLayer(LayerUpsert l) { }
        public void RemoveMaterial(uint id) { }
        public void RemoveLayer(uint id) { }
        public void SetCamera(CameraMessage c) { }
        public void SetEnvironment(EnvironmentMessage e) { }
        public void Commit(ulong r) => Commits++;
    }

    [Fact]
    public async Task Messages_flow_both_ways_and_stay_bound_to_their_session()
    {
        string pipe = $"rhinoscape-test-{Guid.NewGuid():N}";
        using var server = new SceneServer(pipe, b => { }, new SceneServerOptions { DocumentName = "views.3dm", Connection = Relaxed });
        var atPlugin = new ConcurrentQueue<(Guid, Message)>();
        server.ViewSettingsReceived += (id, m) => atPlugin.Enqueue((id, m));
        server.Start();

        var sink = new NullSink();
        using var client = new SceneClient(pipe, sink, new SceneClientOptions { Connection = Relaxed });
        var atApp = new ConcurrentQueue<(Guid, Message)>();
        client.ViewSettingsReceived += (id, m) => atApp.Enqueue((id, m));
        var commits = 0;
        client.Committed += (_, _) => Interlocked.Increment(ref commits);
        client.Start();
        Wait.Until(() => Volatile.Read(ref commits) >= 1 && client.Session is not null, what: "first session");
        Guid session = client.Session!.SessionId;
        Assert.Equal(session, server.SessionId);

        // plugin -> app, including while a delta batch is open (control messages may interleave).
        using (var batch = server.BeginDelta()!)
        {
            Assert.True(server.SendViewSettings(session, new NamedViewList { Views = { new NamedViewEntry { Name = "A", HasSettings = true } }, ActiveView = "A" }));
            batch.SetCamera(new CameraMessage { ViewportName = "Perspective" });
            batch.Commit();
        }
        Wait.Until(() => atApp.Count == 1 && Volatile.Read(ref commits) >= 2, what: "list and delta");
        Assert.True(atApp.TryDequeue(out var got));
        Assert.Equal(session, got.Item1);
        Assert.Equal("A", Assert.IsType<NamedViewList>(got.Item2).ActiveView);

        // app -> plugin.
        Assert.True(client.SendViewSettings(session, new ViewSettingsRequest { RequestId = 5, ViewName = "A" }));
        Wait.Until(() => atPlugin.Count == 1, what: "request at plugin");
        Assert.True(atPlugin.TryDequeue(out var req));
        Assert.Equal(session, req.Item1);
        Assert.Equal(5u, Assert.IsType<ViewSettingsRequest>(req.Item2).RequestId);

        // A stale or foreign session id is refused on both sides.
        Assert.False(server.SendViewSettings(Guid.NewGuid(), new NamedViewList()));
        Assert.False(client.SendViewSettings(Guid.NewGuid(), new ViewSettingsRequest { RequestId = 6 }));

        // Wrong direction is a programming error.
        Assert.Throws<ArgumentException>(() => server.SendViewSettings(session, new ViewSettingsSave()));
        Assert.Throws<ArgumentException>(() => client.SendViewSettings(session, new ViewSettingsApply()));

        // Reconnect: the old session id no longer reaches anyone.
        client.DropConnection("test");
        Wait.Until(() => client.Session is { } s && s.SessionId != session && server.SessionId == s.SessionId, what: "second session");
        Assert.False(server.SendViewSettings(session, new NamedViewList()));
        Assert.False(client.SendViewSettings(session, new ViewSettingsRequest { RequestId = 7 }));
        Assert.Equal(ClientState.Connected, client.State);

        await client.StopAsync();
        await server.StopAsync("done");
    }
}

/// <summary>The app's per-mode style travels after the mode, <c>Mode?Style</c>, in the unchanged payload.</summary>
public class ViewSettingsStyleTests
{
    private static ViewSettings Styled() => new()
    {
        Mode = "Toon", Style = "surface=clay&bands=4&bg=f3efe7", PresetId = "overcast-soft", Lighting = "preset",
        TimeOfDay = 12, Shadows = true, MaxSamples = 256, ResolutionScale = 1,
    };

    [Fact]
    public void Style_round_trips_and_counts_for_equality()
    {
        var s = Styled();
        var decoded = (ViewSettingsApply)MessageCodec.DecodeFrame(MessageCodec.EncodeFrame(new ViewSettingsApply { ViewName = "A", Settings = s }));
        Assert.Equal("Toon", decoded.Settings.Mode);
        Assert.Equal(s.Style, decoded.Settings.Style);
        Assert.Equal(s, decoded.Settings);
        var other = s.Clone();
        other.Style = "";
        Assert.NotEqual(s, other);
        Assert.EndsWith(" surface=clay&bands=4&bg=f3efe7", s.ToString());
    }

    [Fact]
    public void Without_a_style_the_bytes_are_those_of_the_previous_release()
    {
        var plain = Styled();
        plain.Style = "";
        Assert.Equal("Toon", plain.WireMode);
        // Mode as the only string: identical to a frame written before Style existed.
        var withModeOnly = new ViewSettingsSave { RequestId = 1, ViewName = "A", Settings = plain };
        var legacy = new ViewSettingsSave { RequestId = 1, ViewName = "A", Settings = plain.Clone() };
        legacy.Settings.WireMode = "Toon";
        Assert.Equal(MessageCodec.EncodeFrame(legacy), MessageCodec.EncodeFrame(withModeOnly));
    }

    [Fact]
    public void An_older_peer_sees_one_mode_string_and_hands_it_back_intact()
    {
        var s = Styled();
        Assert.Equal("Toon?surface=clay&bands=4&bg=f3efe7", s.WireMode);
        // What a peer that predates Style stores and later sends back.
        var echoed = new ViewSettings { WireMode = s.WireMode };
        Assert.Equal(("Toon", s.Style), (echoed.Mode, echoed.Style));
    }

    [Theory]
    [InlineData("", "", "")]
    [InlineData("Photo", "Photo", "")]
    [InlineData("Photo?", "Photo", "")]
    [InlineData("?bg=ffffff", "", "bg=ffffff")]
    [InlineData("Ao?ao=2?x", "Ao", "ao=2?x")]
    public void Wire_mode_splits_at_the_first_separator(string wire, string mode, string style)
    {
        var s = new ViewSettings { WireMode = wire };
        Assert.Equal((mode, style), (s.Mode, s.Style));
    }

    [Fact]
    public void Style_pairs_split_and_join()
    {
        var pairs = ViewSettings.SplitStyle("a=1&&b&c=x=y");
        Assert.Equal(new[] { ("a", "1"), ("b", ""), ("c", "x=y") }, pairs.Select(p => (p.Key, p.Value)));
        Assert.Equal("a=1&b=&c=x=y", ViewSettings.JoinStyle(pairs));
        Assert.Empty(ViewSettings.SplitStyle(null));
    }
}
