using Rhinoscape.Plugin.Core;
using Rhinoscape.Plugin.Core.NamedViews;
using Rhinoscape.Protocol;

namespace Rhinoscape.Plugin.Core.Tests;

/// <summary>Design doc F10: app settings per Rhino named view, stored in the .3dm.</summary>
public class NamedViewSettingsTests
{
    private static readonly CameraPose Front = new(new Vec3(0, -50, 10), new Vec3(0, 1, 0), new Vec3(0, 0, 1), false);
    private static readonly CameraPose Aerial = new(new Vec3(40, -40, 60), new Vec3(-1, 1, -1.2), new Vec3(0, 0, 1), false);
    private static readonly CameraPose Plan = new(new Vec3(0, 0, 100), new Vec3(0, 0, -1), new Vec3(0, 1, 0), true);
    private static readonly CameraPose Elsewhere = new(new Vec3(3, -20, 2), new Vec3(0, 1, 0), new Vec3(0, 0, 1), false);

    private static ViewSettings Settings(string mode = "Photo", double ev = 0.5) => new()
    {
        Mode = mode, PresetId = "golden-hour", Lighting = "preset", RotationDeg = 0, TimeOfDay = 17.5, ExposureEv = ev,
        Shadows = true, TransparentBackground = false, MaxSamples = 256, ResolutionScale = 1,
    };

    /// <summary>In-memory stand-in for the RhinoDoc: named views, active camera and data strings. Counts writes.</summary>
    private sealed class FakeDoc : INamedViewDocument
    {
        public List<NamedViewInfo> Views { get; } = new();
        public CameraPose? Camera { get; set; }
        public Dictionary<string, string> Data { get; } = new();
        public int Writes, Deletes;
        public IReadOnlyList<NamedViewInfo> NamedViews() => Views.ToList();
        public CameraPose? ActiveCamera() => Camera;
        public string? ReadData(string entry) => Data.TryGetValue(entry, out var v) ? v : null;
        public void WriteData(string entry, string value) { Writes++; Data[entry] = value; }
        public void DeleteData(string entry) { Deletes++; Data.Remove(entry); }
    }

    private sealed class Harness
    {
        public FakeDoc Doc { get; } = new();
        public List<(Guid Session, Message Message)> Sent { get; } = new();
        public Guid Live { get; set; }
        public NamedViewSettingsService Service { get; }
        public Harness()
        {
            Doc.Views.Add(new NamedViewInfo("Front", Guid.NewGuid(), Front));
            Doc.Views.Add(new NamedViewInfo("Aerial", Guid.NewGuid(), Aerial));
            Doc.Views.Add(new NamedViewInfo("Plan", Guid.Empty, Plan)); // e.g. an old file without ids
            Doc.Camera = Elsewhere;
            Service = new NamedViewSettingsService(Doc, (s, m) => { if (s != Live) return false; Sent.Add((s, m)); return true; });
        }
        public Guid Start() { Live = Guid.NewGuid(); Service.SessionStarted(Live); return Live; }
        public List<T> Take<T>() where T : Message
        {
            var r = Sent.Select(x => x.Message).OfType<T>().ToList();
            Sent.Clear();
            return r;
        }
        public ViewSettingsResult Save(string view, ViewSettings s, uint id = 1)
        {
            Service.Handle(Live, new ViewSettingsSave { RequestId = id, ViewName = view, Settings = s });
            return Sent.Select(x => x.Message).OfType<ViewSettingsResult>().Last();
        }
    }

    // ------------------------------------------------------------------ storage format

    [Fact]
    public void Format_round_trips_and_escapes_names_and_ids()
    {
        var s = Settings("Clay", -1.3);
        s.Lighting = "sunset"; s.RotationDeg = 123.456; s.MaxSamples = 0; s.ResolutionScale = 0.35; s.TransparentBackground = true;
        string text = ViewSettingsFormat.Serialize("Hof; Süd=1 % ok", s);
        Assert.DoesNotContain("Hof;", text);
        Assert.True(ViewSettingsFormat.TryParse(text, out var name, out var back));
        Assert.Equal("Hof; Süd=1 % ok", name);
        Assert.Equal(s, back);
        Assert.Equal("name:A%5CB%20C", ViewSettingsFormat.EntryForName(@"A\B C"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("mode=Photo;lighting=preset")] // no version
    [InlineData("v=1;lighting=preset")] // no mode
    [InlineData("v=1;mode=Photo;lighting=preset;ev=abc")]
    [InlineData("v=1;mode=Photo;lighting=preset;ev=NaN")]
    [InlineData("v=1;mode=Photo;lighting=preset;shadows=yes")]
    [InlineData("v=1;mode=Photo;lighting=preset;samples=-1")]
    [InlineData("garbage")]
    public void Format_rejects_malformed_values(string? text) => Assert.False(ViewSettingsFormat.TryParse(text, out _, out _));

    [Fact]
    public void Format_ignores_unknown_keys_in_the_current_version()
    {
        Assert.True(ViewSettingsFormat.TryParse("v=1;mode=Line;lighting=rhino;future=xyz", out _, out var s));
        Assert.Equal("Line", s.Mode);
        Assert.Equal(1, s.ResolutionScale);
        Assert.True(s.Shadows);
    }

    [Fact]
    public void Format_stores_the_style_as_keys_an_older_plugin_ignores()
    {
        var s = Settings("Toon");
        s.Style = "surface=clay&bands=4&bg=ffffff,d5dade";
        string text = ViewSettingsFormat.Serialize("A", s);
        Assert.Contains(";mode=Toon;", text);
        Assert.EndsWith(";surface=clay;bands=4;bg=ffffff%2Cd5dade", text);
        Assert.True(ViewSettingsFormat.TryParse(text, out _, out var back));
        Assert.Equal(s, back);
    }

    [Fact]
    public void Format_reads_a_style_an_older_plugin_stored_inside_the_mode()
    {
        // An older plugin keeps the app's "Mode?Style" wire string as the mode.
        var stored = "v=1;view=A;mode=" + Uri.EscapeDataString("Ao?surface=clay&ao=2") + ";lighting=preset;bg=000000";
        Assert.True(ViewSettingsFormat.TryParse(stored, out _, out var s));
        Assert.Equal("Ao", s.Mode);
        Assert.Equal("surface=clay&ao=2&bg=000000", s.Style);
    }

    [Fact]
    public void Format_style_keys_never_override_the_record()
    {
        var s = Settings("Line");
        s.Style = "mode=Photo&ev=9&Bad=1&a;b=2&ink=1&ink=0&" + string.Join("&", Enumerable.Range(0, 40).Select(i => $"k{i}=1"));
        string text = ViewSettingsFormat.Serialize("A", s);
        Assert.True(ViewSettingsFormat.TryParse(text, out _, out var back));
        Assert.Equal(("Line", 0.5), (back.Mode, back.ExposureEv));
        var pairs = ViewSettings.SplitStyle(back.Style);
        Assert.Equal(ViewSettingsFormat.MaxStyleEntries, pairs.Count);
        Assert.Equal(("ink", "1"), (pairs[0].Key, pairs[0].Value));
        Assert.DoesNotContain(pairs, p => p.Key is "mode" or "ev" or "Bad" or "a;b");
    }

    // ------------------------------------------------------------------ matching

    [Fact]
    public void Matcher_needs_the_same_camera_but_ignores_tiny_noise_and_lens()
    {
        Assert.True(NamedViewMatcher.Matches(Front, Front with { Location = new Vec3(0, -50 + 1e-9, 10) }));
        Assert.True(NamedViewMatcher.Matches(Front, Front with { Direction = new Vec3(0, 7, 0) })); // length does not matter
        Assert.False(NamedViewMatcher.Matches(Front, Front with { Location = new Vec3(0, -49.9, 10) }));
        Assert.False(NamedViewMatcher.Matches(Front, Front with { Direction = new Vec3(0.01, 1, 0) }));
        Assert.False(NamedViewMatcher.Matches(Front, Front with { Up = new Vec3(0.1, 0, 1) })); // roll
        Assert.False(NamedViewMatcher.Matches(Front, Front with { IsParallel = true }));
        // Large coordinates (mm models): relative tolerance.
        var far = new CameraPose(new Vec3(1e6, 2e6, 5e3), new Vec3(1, 0, 0), new Vec3(0, 0, 1), false);
        Assert.True(NamedViewMatcher.Matches(far, far with { Location = far.Location + new Vec3(1e-3, 0, 0) }));
    }

    [Fact]
    public void Matcher_requires_an_unambiguous_pose()
    {
        var views = new[] { new NamedViewInfo("A", Guid.Empty, Front), new NamedViewInfo("B", Guid.Empty, Front) };
        Assert.Null(NamedViewMatcher.Match(Front, views));
        Assert.Equal("A", NamedViewMatcher.Match(Front, views.Take(1).ToList())!.Name);
        Assert.Null(NamedViewMatcher.Match(Elsewhere, views));
    }

    // ------------------------------------------------------------------ service

    [Fact]
    public void Session_start_sends_the_list_and_nothing_else_writes_the_document()
    {
        var h = new Harness();
        h.Service.Poll(); // no session: nothing
        Assert.Empty(h.Sent);
        h.Start();
        var list = Assert.Single(h.Take<NamedViewList>());
        Assert.Equal(new[] { "Front", "Aerial", "Plan" }, list.Views.Select(v => v.Name));
        Assert.All(list.Views, v => Assert.False(v.HasSettings));
        Assert.Null(list.ActiveView);
        h.Service.Poll();
        h.Service.Poll();
        Assert.Empty(h.Sent); // unchanged list is not resent
        Assert.Equal(0, h.Doc.Writes + h.Doc.Deletes);
    }

    [Fact]
    public void Save_writes_once_and_marks_the_view_and_a_repeat_is_unchanged()
    {
        var h = new Harness();
        h.Start();
        h.Sent.Clear();
        var r = h.Save("Front", Settings());
        Assert.Equal(ViewSettingsStatus.Saved, r.Status);
        Assert.Equal(1, h.Doc.Writes);
        var key = Assert.Single(h.Doc.Data.Keys);
        Assert.StartsWith("id:", key); // keyed by NamedViewId
        Assert.True(Assert.Single(h.Take<NamedViewList>()).Views.Single(v => v.Name == "Front").HasSettings);

        Assert.Equal(ViewSettingsStatus.Unchanged, h.Save("Front", Settings(), 2).Status);
        Assert.Equal(1, h.Doc.Writes);
        Assert.Empty(h.Take<ViewSettingsApply>()); // a save never comes back as an apply
    }

    [Fact]
    public void Request_answers_with_apply_or_not_found_without_writing()
    {
        var h = new Harness();
        h.Start();
        h.Save("Aerial", Settings("Paper", -1));
        h.Sent.Clear();
        int writes = h.Doc.Writes;

        h.Service.Handle(h.Live, new ViewSettingsRequest { RequestId = 11, ViewName = "Aerial" });
        var apply = Assert.Single(h.Take<ViewSettingsApply>());
        Assert.Equal(11u, apply.RequestId);
        Assert.Equal(ViewSettingsReason.Requested, apply.Reason);
        Assert.Equal("Paper", apply.Settings.Mode);
        Assert.Equal(-1, apply.Settings.ExposureEv);

        h.Service.Handle(h.Live, new ViewSettingsRequest { RequestId = 12, ViewName = "Front" });
        var r = Assert.Single(h.Take<ViewSettingsResult>());
        Assert.Equal((12u, ViewSettingsStatus.NotFound), (r.RequestId, r.Status));

        h.Service.Handle(h.Live, new ViewSettingsRequest { RequestId = 13, ViewName = "Nope" });
        Assert.Equal(ViewSettingsStatus.NotFound, Assert.Single(h.Take<ViewSettingsResult>()).Status);
        Assert.Equal(writes, h.Doc.Writes);
    }

    [Fact]
    public void Save_to_an_unknown_view_does_not_touch_the_document()
    {
        var h = new Harness();
        h.Start();
        Assert.Equal(ViewSettingsStatus.NotFound, h.Save("Missing", Settings()).Status);
        Assert.Equal(0, h.Doc.Writes);
    }

    [Fact]
    public void Messages_from_a_stale_session_are_ignored()
    {
        var h = new Harness();
        var old = h.Start();
        h.Service.SessionEnded(old);
        h.Start();
        h.Sent.Clear();
        h.Service.Handle(old, new ViewSettingsSave { RequestId = 1, ViewName = "Front", Settings = Settings() });
        h.Service.Handle(old, new ViewSettingsRequest { RequestId = 2, ViewName = "Front" });
        Assert.Empty(h.Sent);
        Assert.Equal(0, h.Doc.Writes);
    }

    [Fact]
    public void Restoring_a_saved_view_applies_it_once_per_transition()
    {
        var h = new Harness();
        h.Start();
        h.Save("Front", Settings("Clay"));
        h.Sent.Clear();

        h.Doc.Camera = Front; // the user restored "Front" in Rhino
        h.Service.Poll();
        Assert.Equal("Front", Assert.Single(h.Sent.Select(x => x.Message).OfType<NamedViewList>()).ActiveView);
        var apply = Assert.Single(h.Take<ViewSettingsApply>());
        Assert.Equal((0u, ViewSettingsReason.ViewRestored, "Front", "Clay"), (apply.RequestId, apply.Reason, apply.ViewName, apply.Settings.Mode));
        h.Service.Poll();
        Assert.Empty(h.Sent);

        // A detour into an unnamed viewport preserves unsaved edits.
        h.Doc.Camera = Elsewhere; h.Service.Poll();
        Assert.Empty(h.Take<ViewSettingsApply>());
        h.Doc.Camera = Front; h.Service.Poll();
        Assert.Empty(h.Take<ViewSettingsApply>());

        // Switching between two distinct named views still recalls both.
        h.Save("Aerial", Settings("Paper"));
        h.Sent.Clear();
        h.Doc.Camera = Aerial; h.Service.Poll();
        Assert.Equal("Aerial", Assert.Single(h.Take<ViewSettingsApply>()).ViewName);
        h.Doc.Camera = Front; h.Service.Poll();
        Assert.Equal("Front", Assert.Single(h.Take<ViewSettingsApply>()).ViewName);
        h.Service.Handle(h.Live, new ViewSettingsSave { RequestId = 4, ViewName = "Aerial", Remove = true });
        h.Sent.Clear();

        // Staying on it, or saving to it, never re-applies (no echo).
        h.Service.Poll();
        h.Save("Front", Settings("Line"), 5);
        h.Service.Poll();
        Assert.Empty(h.Take<ViewSettingsApply>());

        // A view without settings: list changes, no apply.
        h.Doc.Camera = Aerial; h.Service.Poll();
        Assert.Empty(h.Take<ViewSettingsApply>());
    }

    [Fact]
    public void Session_start_applies_the_view_the_viewport_already_shows()
    {
        // Saved before (e.g. loaded from a .3dm), active camera already on the view.
        var h = new Harness();
        h.Doc.Data[ViewSettingsFormat.EntryForId(h.Doc.Views[0].Id)] = ViewSettingsFormat.Serialize("Front", Settings("Muted"));
        h.Doc.Camera = Front;
        h.Start();
        var apply = Assert.Single(h.Take<ViewSettingsApply>());
        Assert.Equal(ViewSettingsReason.SessionStart, apply.Reason);
        Assert.Equal("Muted", apply.Settings.Mode);
        h.Service.Poll();
        Assert.Empty(h.Sent);
    }

    [Fact]
    public void Renamed_view_keeps_its_settings_and_id_less_views_use_the_name()
    {
        var h = new Harness();
        h.Start();
        h.Save("Front", Settings("Clay"));
        h.Save("Plan", Settings("Line"), 2);
        Assert.Contains(ViewSettingsFormat.EntryForName("Plan"), h.Doc.Data.Keys);

        h.Doc.Views[0] = h.Doc.Views[0] with { Name = "Street front" };
        h.Sent.Clear();
        h.Service.Poll();
        var list = Assert.Single(h.Take<NamedViewList>());
        Assert.True(list.Views.Single(v => v.Name == "Street front").HasSettings);
        Assert.True(list.Views.Single(v => v.Name == "Plan").HasSettings);
    }

    [Fact]
    public void Duplicate_ids_fall_back_to_names_and_name_entries_migrate_to_ids()
    {
        var h = new Harness();
        var shared = Guid.NewGuid();
        h.Doc.Views[0] = h.Doc.Views[0] with { Id = shared };
        h.Doc.Views[1] = h.Doc.Views[1] with { Id = shared }; // copied views
        h.Start();
        h.Save("Front", Settings("Clay"));
        h.Save("Aerial", Settings("Paper"), 2);
        Assert.Contains(ViewSettingsFormat.EntryForName("Front"), h.Doc.Data.Keys);
        Assert.Contains(ViewSettingsFormat.EntryForName("Aerial"), h.Doc.Data.Keys);

        // Once the id is unique again, a save moves the entry to the id key.
        h.Doc.Views[1] = h.Doc.Views[1] with { Id = Guid.NewGuid() };
        Assert.Equal(ViewSettingsStatus.Saved, h.Save("Aerial", Settings("Paper"), 3).Status);
        Assert.Contains(ViewSettingsFormat.EntryForId(h.Doc.Views[1].Id), h.Doc.Data.Keys);
        Assert.DoesNotContain(ViewSettingsFormat.EntryForName("Aerial"), h.Doc.Data.Keys);
    }

    [Fact]
    public void Remove_deletes_and_reports_not_found_when_nothing_is_stored()
    {
        var h = new Harness();
        h.Start();
        h.Save("Front", Settings());
        h.Service.Handle(h.Live, new ViewSettingsSave { RequestId = 2, ViewName = "Front", Remove = true });
        Assert.Equal(ViewSettingsStatus.Removed, h.Sent.Select(x => x.Message).OfType<ViewSettingsResult>().Last().Status);
        Assert.Empty(h.Doc.Data);
        h.Service.Handle(h.Live, new ViewSettingsSave { RequestId = 3, ViewName = "Front", Remove = true });
        Assert.Equal(ViewSettingsStatus.NotFound, h.Sent.Select(x => x.Message).OfType<ViewSettingsResult>().Last().Status);
        Assert.Equal(1, h.Doc.Deletes);
    }

    [Fact]
    public void Unreadable_stored_values_count_as_no_settings()
    {
        var h = new Harness();
        h.Doc.Data[ViewSettingsFormat.EntryForId(h.Doc.Views[0].Id)] = "corrupt";
        h.Doc.Camera = Front;
        h.Start();
        Assert.DoesNotContain(h.Sent, x => x.Message is ViewSettingsApply);
        Assert.False(Assert.Single(h.Take<NamedViewList>()).Views[0].HasSettings);
        Assert.Equal(0, h.Doc.Writes);
    }

    [Theory]
    [InlineData("corrupt", true)]
    [InlineData("v=2;mode=Line;lighting=rhino;future=xyz", false)]
    public void Save_and_forget_preserve_unsupported_data_in_either_entry(string raw, bool byName)
    {
        var h = new Harness();
        var key = byName ? ViewSettingsFormat.EntryForName("Front") : ViewSettingsFormat.EntryForId(h.Doc.Views[0].Id);
        h.Doc.Data[key] = raw;
        h.Start();
        Assert.Equal(ViewSettingsStatus.Failed, h.Save("Front", Settings()).Status);
        h.Service.Handle(h.Live, new ViewSettingsSave { RequestId = 2, ViewName = "Front", Remove = true });
        Assert.Equal(raw, h.Doc.Data[key]);
        Assert.Equal(0, h.Doc.Writes + h.Doc.Deletes);
    }

    [Fact]
    public void Write_failure_is_reported_as_failed()
    {
        var doc = new ThrowingDoc();
        doc.Views.Add(new NamedViewInfo("Front", Guid.NewGuid(), Front));
        var sent = new List<Message>();
        var live = Guid.NewGuid();
        var service = new NamedViewSettingsService(doc, (s, m) => { sent.Add(m); return true; });
        service.SessionStarted(live);
        service.Handle(live, new ViewSettingsSave { RequestId = 1, ViewName = "Front", Settings = Settings() });
        var r = sent.OfType<ViewSettingsResult>().Single();
        Assert.Equal(ViewSettingsStatus.Failed, r.Status);
        Assert.Contains("read-only", r.Message);
    }

    private sealed class ThrowingDoc : INamedViewDocument
    {
        public List<NamedViewInfo> Views { get; } = new();
        public IReadOnlyList<NamedViewInfo> NamedViews() => Views;
        public CameraPose? ActiveCamera() => null;
        public string? ReadData(string entry) => null;
        public void WriteData(string entry, string value) => throw new InvalidOperationException("read-only");
        public void DeleteData(string entry) => throw new InvalidOperationException("read-only");
    }
}
