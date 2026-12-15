using Rhinoscape.App.Interop;
using Rhinoscape.App.Look;
using Rhinoscape.App.Rendering;
using Rhinoscape.App.Scene;
using Rhinoscape.App.ViewModels;
using Rhinoscape.Protocol;
using FakeHost = Rhinoscape.App.Tests.MainViewModelTests.FakeHost;

namespace Rhinoscape.App.Tests;

/// <summary>API 0.7 render modes, per-mode style settings, backgrounds and their storage.</summary>
public class RenderModesTests
{
    private static (MainViewModel Vm, FakeHost Host) Create(SyncStatus status = SyncStatus.Demo)
    {
        var host = new FakeHost();
        var vm = new MainViewModel(host, status);
        vm.Initialize();
        host.Reset();
        return (vm, host);
    }

    public static TheoryData<ViewMode> AllModes => new(ViewModes.All);
    private static readonly ViewMode[] Stylised = [ViewMode.Ao, ViewMode.Toon, ViewMode.Sketch, ViewMode.Blueprint, ViewMode.XRay];

    // ---- every mode is decided, none falls into another's branch ----

    [Fact]
    public void Every_mode_has_a_label_description_and_menu_place()
    {
        Assert.Equal(Enum.GetValues<ViewMode>().Order(), ViewModes.All.Order());
        Assert.Equal([ViewMode.Photo, ViewMode.Line, ViewMode.Ao, ViewMode.Toon], ViewModes.Pinned);
        foreach (var m in ViewModes.All)
        {
            Assert.False(string.IsNullOrWhiteSpace(m.Label()));
            Assert.EndsWith(".", m.Description());
            Assert.True(m.Description().Length <= 48, $"{m}: keep the menu to one line");
            Assert.True(ViewModes.TryParse(m.Id().ToLowerInvariant(), out var parsed) && parsed == m);
        }
        Assert.True(ViewModes.TryParse("x-ray", out var xray) && xray == ViewMode.XRay);
        Assert.False(ViewModes.TryParse("Clay", out _));
        Assert.False(ViewModes.TryParse("5", out _));
    }

    // Mode | lighting | stylised | surface | key light | always outlines | ink switch | shadows | ghost
    [Theory]
    [InlineData(ViewMode.Photo, true, false, true, false, false, true, true, true)]
    [InlineData(ViewMode.Muted, false, false, false, false, false, true, true, true)]
    [InlineData(ViewMode.Line, false, false, false, false, true, false, true, false)]
    [InlineData(ViewMode.Ao, false, true, true, false, false, true, false, true)]
    [InlineData(ViewMode.Toon, false, true, true, true, true, false, true, true)]
    [InlineData(ViewMode.Sketch, false, true, false, true, true, false, true, false)]
    [InlineData(ViewMode.Blueprint, false, true, false, false, true, false, false, false)]
    [InlineData(ViewMode.XRay, false, true, true, false, false, false, false, false)]
    [InlineData(ViewMode.Resin, true, false, true, false, false, true, false, true)]
    public void Mode_capabilities(ViewMode mode, bool lighting, bool stylised, bool surface, bool keyLight,
                                  bool outlines, bool ink, bool shadows, bool ghost)
    {
        Assert.Equal(lighting, mode.UsesLighting());
        Assert.Equal(stylised, mode.IsStylised());
        Assert.Equal(surface, mode.UsesSurface());
        Assert.Equal(keyLight, mode.UsesKeyLight());
        Assert.Equal(outlines, mode.DrawsOutlines());
        Assert.Equal(ink, mode.OffersInk());
        Assert.Equal(shadows, mode.UsesShadows());
        Assert.Equal(ghost, mode.UsesGhost());

        var (vm, _) = Create(SyncStatus.Connected);
        vm.SelectedMode = mode;
        Assert.Equal(lighting, vm.UsesLighting);
        Assert.Equal(lighting, vm.ShowPresets);
        Assert.Equal(surface, vm.ShowSurface);
        Assert.Equal(keyLight, vm.ShowKeyLight);
        Assert.Equal(mode == ViewMode.Toon, vm.ShowToonBands);
        Assert.Equal(mode == ViewMode.Ao, vm.IsAo);
        Assert.Equal(ink, vm.ShowInkSwitch);
        Assert.Equal(outlines, vm.ShowLineWeight);
        Assert.Equal(mode is ViewMode.Photo or ViewMode.Resin, vm.ShowSoftEdges);
        Assert.Equal(mode == ViewMode.Resin, vm.IsResin);
        Assert.Equal(shadows, vm.ShowShadows);
        Assert.True(vm.ShowStyleSection);
        Assert.Equal(mode is ViewMode.Ao or ViewMode.Toon, vm.ShowStyleGround);
        // The default key light is the camera, so only Photo's lighting shows the time.
        Assert.Equal(lighting, vm.ShowTime);
        vm.KeyLight = KeyLight.Sun;
        Assert.Equal(lighting || keyLight, vm.ShowTime);
        Assert.False(vm.ShowRotation);
    }

    [Theory]
    [MemberData(nameof(AllModes))]
    public void Stylised_modes_are_display_ready_pictures_with_an_exposure_offset(ViewMode mode)
    {
        foreach (var preset in Presets.All)
        {
            var look = RenderStyle.Default.ComposeLook(preset, mode, 0.5);
            if (!mode.IsStylised() && mode != ViewMode.Line) continue;
            Assert.Equal(RsViewTransform.Standard, look.View);
            Assert.False(look.AutoExposure);
            Assert.Equal(0.5f, look.ExposureEv);
            Assert.Equal((0f, 0f, 0f, 0f), (look.Haze, look.Glare, look.Grain, look.Vignette));
            Assert.Equal(6500f, look.WhiteBalanceK);
        }
    }

    // ---- render settings and look ----

    [Fact]
    public void Render_settings_keep_unused_values_at_their_defaults()
    {
        var style = new RenderStyle
        {
            Surface = SurfaceKind.Clay, ClayColor = Srgb8.Parse("#C47E62"), AoDistance = 2.5, AoStrength = 2,
            ToonBands = 5, KeyLight = KeyLight.Camera, SoftEdges = true, InkOutlines = true, LineWeight = 2,
        };
        var flags = RenderFlags.NoShadows | RenderFlags.Ground | RenderFlags.NoLamps;
        var photo = style.ToRenderParams(ViewMode.Photo, 64, 1, flags);
        Assert.Equal(SurfaceKind.Clay, photo.Surface);
        Assert.Equal(Srgb8.Parse("#C47E62").ToLinear(), photo.ClayColor);
        Assert.Equal(flags | RenderFlags.SoftEdges, photo.Flags);
        Assert.Equal((1f, 1f, 3u, KeyLight.Sun), (photo.AoDistance, photo.AoStrength, photo.ToonBands, photo.KeyLight));

        var ao = style.ToRenderParams(ViewMode.Ao, 64, 1, flags);
        Assert.Equal((2.5f, 2f), (ao.AoDistance, ao.AoStrength));
        Assert.Equal(SurfaceKind.Clay, ao.Surface);
        // AO is all occlusion and soft edges belong to Photo. The ground is the style's own.
        Assert.Equal(RenderFlags.NoLamps | RenderFlags.Ground, ao.Flags);
        Assert.Equal(RenderFlags.NoLamps, (style with { Ground = false }).ToRenderParams(ViewMode.Ao, 64, 1, flags).Flags);
        Assert.True(style.ToRenderParams(ViewMode.Toon, 64, 1, 0).Flags.HasFlag(RenderFlags.Ground));
        Assert.False((style with { Ground = false }).ToRenderParams(ViewMode.Toon, 64, 1, flags).Flags.HasFlag(RenderFlags.Ground));
        Assert.False(style.ToRenderParams(ViewMode.Line, 64, 1, flags).Flags.HasFlag(RenderFlags.Ground));

        var toon = style.ToRenderParams(ViewMode.Toon, 64, 1, flags);
        Assert.Equal((5u, KeyLight.Camera), (toon.ToonBands, toon.KeyLight));
        Assert.True(toon.Flags.HasFlag(RenderFlags.NoShadows));

        var sketch = style.ToRenderParams(ViewMode.Sketch, 64, 1, 0);
        Assert.Equal((SurfaceKind.Material, default(Rgb), KeyLight.Camera), (sketch.Surface, sketch.ClayColor, sketch.KeyLight));

        // Look-only settings never change the render settings.
        foreach (var mode in ViewModes.All)
        {
            var a = style.ToRenderParams(mode, 64, 1, 0);
            var b = (style with { InkOutlines = false, LineWeight = 3, Background = Background.Solid(Srgb8.Parse("#000000")) })
                .ToRenderParams(mode, 64, 1, 0);
            var c = (style with { Background = Background.Gradient(Srgb8.Parse("#FFFFFF"), Srgb8.Parse("#000000")) })
                .ToRenderParams(mode, 64, 1, 0);
            Assert.Equal(b, c);
            Assert.Equal(a.Flags | RenderFlags.Transparent, b.Flags);
            Assert.Equal(a with { Flags = b.Flags }, b);
        }
    }

    [Fact]
    public unsafe void Render_settings_and_look_reach_the_native_structs()
    {
        var p = new RenderStyle { Surface = SurfaceKind.Layer, ToonBands = 4, KeyLight = KeyLight.Camera, Background = Background.Transparent }
            .ToRenderParams(ViewMode.Toon, 32, 1, RenderFlags.NoShadows);
        var s = rs_render_settings.Create();
        p.Fill(ref s);
        Assert.Equal(72u, s.struct_size);
        Assert.Equal(RsMode.Toon, s.mode);
        Assert.Equal(RenderFlags.NoShadows | RenderFlags.Transparent | RenderFlags.Ground, s.flags);
        Assert.Equal((uint)RsSurface.Layer, s.surface);
        Assert.Equal((4u, (uint)RsToonLight.Camera, 1f, 1f, 0f), (s.toon_bands, s.toon_light, s.ao_strength, s.ao_distance, s.edge_radius));
        // The layer colour laid over the default clay at the default amount.
        Assert.Equal(0.5f, s.color_amount);
        Assert.Equal(1f, s.resin_opacity); // Resin only
        Assert.Equal(RenderStyle.Default.ClayColor.ToLinear().R, s.clay_color[0], 5);

        var clay = new RenderStyle { Surface = SurfaceKind.Clay, ClayColor = new Srgb8(255, 128, 0) }.ToRenderParams(ViewMode.Ao, 1, 1, 0);
        clay.Fill(ref s);
        Assert.Equal(RsMode.Ao, s.mode);
        Assert.Equal(1f, s.clay_color[0], 5);
        Assert.Equal(Rgb.FromSrgb8(0, 128, 0).G, s.clay_color[1], 5);
        Assert.Equal(0f, s.clay_color[2]);

        var look = new RenderStyle { InkOutlines = true, Background = Background.Gradient(new(255, 255, 255), new(0, 0, 0)) }
            .ComposeLook(Presets.Default, ViewMode.Ao, 0).ToNativeLook();
        Assert.Equal(96u, look.struct_size);
        Assert.Equal(1f, look.outline);
        Assert.Equal((uint)RsBackdrop.Gradient, look.backdrop);
        Assert.Equal((1f, 1f, 1f), (look.backdrop_color[0], look.backdrop_color[1], look.backdrop_color[2]));
        Assert.Equal((0f, 0f, 0f), (look.backdrop_color2[0], look.backdrop_color2[1], look.backdrop_color2[2]));
    }

    [Theory]
    [MemberData(nameof(AllModes))]
    public void Outlines_and_line_weight_follow_the_mode(ViewMode mode)
    {
        var off = new RenderStyle { LineWeight = 2.5 }.ComposeLook(Presets.Default, mode, 0);
        var on = new RenderStyle { LineWeight = 2.5, InkOutlines = true }.ComposeLook(Presets.Default, mode, 0);
        // 0 keeps the mode's own outlines (drawn in Line, Toon, Sketch and Blueprint); 1 adds ink.
        Assert.Equal(0f, off.Outline);
        Assert.Equal(mode.OffersInk() ? 1f : 0f, on.Outline);
        Assert.Equal(mode.DrawsOutlines() ? 2.5f : 1f, off.LineWeight);
        Assert.Equal(mode.DrawsOutlines() || mode.OffersInk() ? 2.5f : 1f, on.LineWeight);
        // Resin shows its own white sheet behind the model; every other mode leaves the backdrop off.
        Assert.Equal(mode == ViewMode.Resin ? RsBackdrop.Solid : RsBackdrop.None, off.Backdrop);
    }

    [Fact]
    public void Photo_with_default_style_is_the_preset_look()
    {
        Assert.Equal(Presets.ComposeLook(Presets.GoldenHour, ViewMode.Photo, -1),
            RenderStyle.Default.ComposeLook(Presets.GoldenHour, ViewMode.Photo, -1));
        Assert.Equal(new RenderParams(ViewMode.Photo, 256, 1), RenderStyle.Default.ToRenderParams(ViewMode.Photo, 256, 1, 0));
    }

    // ---- the view model drives it, restarting only when it must ----

    [Fact]
    public void Look_only_settings_never_restart_the_render()
    {
        var (vm, host) = Create();
        vm.SelectedMode = ViewMode.Ao;
        vm.Background = BackgroundKind.Colour;
        host.Reset();

        vm.SelectedSolidSwatch = vm.SolidSwatches[4];
        vm.SolidColorText = "#123456";
        vm.InkOutlines = true;
        vm.LineWeight = 2;
        vm.Background = BackgroundKind.Gradient;
        vm.SelectedGradientSwatch = vm.GradientSwatches[2];
        vm.GradientBottomText = "#abc";
        var gradient = host.Looks[^1];
        vm.Background = BackgroundKind.Transparent;
        vm.Surface = SurfaceKind.Material; // unchanged: nothing at all is pushed
        vm.ToonBands = 5;                   // Toon only
        vm.KeyLight = KeyLight.Sun;         // Toon and Sketch only
        vm.SoftEdges = true;                // Photo only

        Assert.Empty(host.Options);
        Assert.Empty(host.Environments);
        Assert.Equal(11, host.Looks.Count);
        var look = host.Looks[^1];
        Assert.Equal(RsBackdrop.None, look.Backdrop);
        Assert.Equal(RsBackdrop.Gradient, gradient.Backdrop);
        Assert.Equal(Swatches.Gradients[2].Top.ToLinear(), gradient.BackdropColor);
        Assert.Equal(Srgb8.Parse("#AABBCC").ToLinear(), gradient.BackdropColor2);
        Assert.Equal(1f, look.Outline);
        Assert.Equal(2f, look.LineWeight);
    }

    [Fact]
    public void Render_settings_restart_once_and_keep_the_look()
    {
        var (vm, host) = Create();
        vm.Surface = SurfaceKind.Clay;
        Assert.Equal(SurfaceKind.Clay, Assert.Single(host.Options).Surface);
        vm.SelectedClaySwatch = vm.ClaySwatches[3];
        Assert.Equal(Swatches.Clay[3].Top.ToLinear(), host.Options[^1].ClayColor);
        vm.SoftEdges = true;
        Assert.True(host.Options[^1].Flags.HasFlag(RenderFlags.SoftEdges));
        vm.Background = BackgroundKind.Colour; // a transparent render is a new render
        Assert.True(host.Options[^1].Flags.HasFlag(RenderFlags.Transparent));
        Assert.Equal(RsBackdrop.Solid, host.Looks[^1].Backdrop);
        Assert.Equal(Swatches.Solid[0].Top.ToLinear(), host.Looks[^1].BackdropColor);
        Assert.Equal(4, host.Options.Count);
        Assert.Empty(host.Environments);

        vm.SelectedMode = ViewMode.Ao;
        host.Reset();
        vm.AoDistanceSlider = 2; // moving the slider leaves the automatic distance
        Assert.False(vm.AoDistanceAuto);
        vm.AoStrength = 1.5;
        Assert.Equal((2f, 1.5f), (host.Options[^1].AoDistance, host.Options[^1].AoStrength));
        Assert.Equal("2.0 m", vm.AoDistanceText);
        Assert.Equal("1.50×", vm.AoStrengthText);
    }

    [Fact]
    public void Toon_and_sketch_light_from_the_time_of_day_and_hand_back_photo_lighting()
    {
        var (vm, host) = Create(SyncStatus.Connected);
        vm.Lighting = LightingSource.Rhino;
        vm.TimeOfDay = 9;
        vm.KeyLight = KeyLight.Sun;
        host.Reset();

        vm.SelectedMode = ViewMode.Toon;
        var env = Assert.Single(host.Environments);
        Assert.False(host.FollowSun);
        Assert.Equal(Presets.Default.Environment(9), env);
        Assert.True(vm.ShowTime);
        vm.TimeOfDay = 16;
        Assert.Equal(Presets.Default.Environment(16), host.Environments[^1]);
        vm.KeyLight = KeyLight.Camera;
        Assert.False(vm.ShowTime);
        Assert.Equal(KeyLight.Camera, host.Options[^1].KeyLight);

        host.Reset();
        vm.SelectedMode = ViewMode.Sketch; // same sun: no new environment
        Assert.Empty(host.Environments);
        vm.SelectedMode = ViewMode.Photo;   // back to the Rhino sun
        Assert.Single(host.Environments);
        Assert.True(host.FollowSun);
    }

    [Fact]
    public void Mode_strip_and_more_menu_track_the_mode()
    {
        var (vm, host) = Create();
        Assert.Equal(["Photo", "Line", "AO", "Toon"], vm.PinnedModeItems.Select(i => i.Label));
        Assert.Equal(ViewMode.Photo, vm.SelectedPinnedMode!.Mode);
        Assert.Equal("More", vm.MoreLabel);
        Assert.False(vm.IsMoreMode);

        vm.SelectedMode = ViewMode.XRay;
        Assert.Null(vm.SelectedPinnedMode);
        Assert.Equal("X-ray", vm.MoreLabel);
        Assert.True(vm.IsMoreMode);
        Assert.Single(vm.ModeItems, i => i.IsCurrent);
        Assert.True(vm.ModeItems.Single(i => i.Mode == ViewMode.XRay).IsCurrent);
        Assert.Equal(ViewMode.XRay, host.Options[^1].Mode);

        vm.SelectedPinnedMode = null; // the strip clearing its selection never changes the mode
        Assert.Equal(ViewMode.XRay, vm.SelectedMode);
        vm.SelectedPinnedMode = vm.PinnedModeItems[2];
        Assert.Equal(ViewMode.Ao, vm.SelectedMode);
    }

    [Fact]
    public void Typed_colours_apply_when_complete_and_the_field_resets_on_leaving()
    {
        var (vm, _) = Create();
        vm.Background = BackgroundKind.Colour;
        vm.SolidColorText = "#12";
        Assert.Equal(Swatches.Solid[0].Top, vm.SolidColor);
        vm.SolidColorText = " 336699 ";
        Assert.Equal(new Srgb8(0x33, 0x66, 0x99), vm.SolidColor);
        Assert.Null(vm.SelectedSolidSwatch);
        Assert.Equal("#336699", vm.SolidColorText);
        vm.SelectedSolidSwatch = vm.SolidSwatches[2];
        Assert.Equal(Swatches.Solid[2].Top, vm.SolidColor);
        Assert.Same(vm.SolidSwatches[2], vm.SelectedSolidSwatch);
    }

    [Fact]
    public void Apply_style_sets_every_control_and_pushes_once()
    {
        var (vm, host) = Create();
        var style = new RenderStyle
        {
            Surface = SurfaceKind.Layer, ClayColor = Swatches.Clay[2].Top, AoDistance = 0.4, AoStrength = 3, ToonBands = 2,
            KeyLight = KeyLight.Camera, InkOutlines = true, LineWeight = 0.5, SoftEdges = true,
            Background = Background.Gradient(Swatches.Gradients[3].Top, Swatches.Gradients[3].Bottom),
        };
        vm.ApplyStyle(style);
        Assert.Equal(style, vm.CurrentStyle);
        Assert.Single(host.Options);
        Assert.Single(host.Looks);
        Assert.Same(vm.GradientSwatches[3], vm.SelectedGradientSwatch);
    }

    // ---- stored form ----

    [Fact]
    public void Style_string_round_trips_and_omits_defaults()
    {
        Assert.Equal("", RenderStyle.Default.ToStyleString());
        var style = new RenderStyle
        {
            Surface = SurfaceKind.Clay, ClayColor = Srgb8.Parse("#C47E62"), AoDistance = 1.25, AoStrength = 0.5, ToonBands = 4,
            KeyLight = KeyLight.Sun, InkOutlines = true, LineWeight = 1.75, SoftEdges = true,
            Background = Background.Gradient(Srgb8.Parse("#FFFFFF"), Srgb8.Parse("#D5DADE")), Ground = false,
        };
        var text = style.ToStyleString();
        Assert.Equal("sf=clay&clay=c47e62&ao=1.25&aos=0.5&tb=4&key=sun&ink=1&lw=1.75&soft=1&bg=ffffff,d5dade&gr=0", text);
        Assert.Equal(style, RenderStyle.FromStyleString(text));
        // The long key names of earlier builds of this branch still read.
        Assert.Equal(style, RenderStyle.FromStyleString(
            "surface=clay&clay=c47e62&ao=1.25&aos=0.5&bands=4&key=sun&ink=1&weight=1.75&soft=1&bg=ffffff,d5dade&ground=0"));
        // The automatic AO distance is the default; "auto" reads back to it.
        Assert.True(RenderStyle.Default.AoDistanceIsAuto);
        Assert.Equal("aos=2", (RenderStyle.Default with { AoStrength = 2 }).ToStyleString());
        Assert.Equal(RenderStyle.Default, RenderStyle.FromStyleString("ao=auto"));
    }

    [Fact]
    public void Automatic_ao_distance_follows_the_model_size()
    {
        var house = new Bounds3(new(0, 0, 0), new(20, 12, 6)); // 24.1 m across
        Assert.Equal(3.0, RenderStyle.AutoAoDistance(house), 9);
        Assert.Equal(1, RenderStyle.AutoAoDistance(null));
        Assert.Equal(RenderStyle.MinAutoAoDistance, RenderStyle.AutoAoDistance(new(new(0, 0, 0), new(0.3, 0.3, 0.3))));
        Assert.Equal(RenderStyle.MaxAutoAoDistance, RenderStyle.AutoAoDistance(new(new(0, 0, 0), new(500, 500, 50))));
        Assert.Equal(3f, RenderStyle.Default.ToRenderParams(ViewMode.Ao, 1, 1, 0, house).AoDistance, 5);
        Assert.Equal(1.2f, RenderStyle.Default.ToRenderParams(ViewMode.Ao, 1, 1, 0, house).AoStrength, 5);
        Assert.Equal(2f, (RenderStyle.Default with { AoDistance = 2 }).ToRenderParams(ViewMode.Ao, 1, 1, 0, house).AoDistance);
    }

    [Fact]
    public void Xray_keeps_its_own_glow_for_the_default_clay()
    {
        var clay = new RenderStyle { Surface = SurfaceKind.Clay };
        Assert.Equal(SurfaceKind.Clay, clay.ToRenderParams(ViewMode.XRay, 1, 1, 0).Surface);
        Assert.Equal(default(Rgb), clay.ToRenderParams(ViewMode.XRay, 1, 1, 0).ClayColor);
        var sage = clay with { ClayColor = Swatches.Clay[4].Top };
        Assert.Equal(Swatches.Clay[4].Top.ToLinear(), sage.ToRenderParams(ViewMode.XRay, 1, 1, 0).ClayColor);
    }

    // ---- colour amount: the material or layer colour over the clay model ----

    [Theory]
    [MemberData(nameof(AllModes))]
    public void Colour_amount_reaches_only_ao_and_toon_with_material_or_layer(ViewMode mode)
    {
        foreach (var surface in Enum.GetValues<SurfaceKind>())
        {
            var style = new RenderStyle { Surface = surface, ColorAmount = 0.35 };
            var p = style.ToRenderParams(mode, 1, 1, 0);
            bool fades = (mode is ViewMode.Ao or ViewMode.Toon) && (surface is SurfaceKind.Material or SurfaceKind.Layer);
            Assert.Equal(fades ? 0.35f : 1f, p.ColorAmount, 5);
            Assert.Equal(fades, style.FadesColour(mode));
            // Elsewhere a change of the amount never changes the render settings (no restart).
            if (!fades) Assert.Equal(p, (style with { ColorAmount = 0.8 }).ToRenderParams(mode, 1, 1, 0));
        }
    }

    [Fact]
    public void A_faded_colour_sends_the_clay_colour_it_is_laid_over()
    {
        var sand = Srgb8.Parse("#D8C6A5");
        var style = new RenderStyle { Surface = SurfaceKind.Material, ClayColor = sand, ColorAmount = 0.5 };
        Assert.Equal(sand.ToLinear(), style.ToRenderParams(ViewMode.Ao, 1, 1, 0).ClayColor);
        Assert.Equal(sand.ToLinear(), (style with { Surface = SurfaceKind.Layer }).ToRenderParams(ViewMode.Toon, 1, 1, 0).ClayColor);
        // The default clay is sent too: the fade needs its base.
        Assert.Equal(RenderStyle.Default.ClayColor.ToLinear(), RenderStyle.Default.ToRenderParams(ViewMode.Ao, 1, 1, 0).ClayColor);
        // Full colour: no fade, so no clay (the render settings are as before).
        var full = style with { ColorAmount = 1 };
        Assert.Equal((default(Rgb), 1f), (full.ToRenderParams(ViewMode.Ao, 1, 1, 0).ClayColor, full.ToRenderParams(ViewMode.Ao, 1, 1, 0).ColorAmount));
        Assert.Equal(default(Rgb), style.ToRenderParams(ViewMode.Photo, 1, 1, 0).ClayColor);
        // Out-of-range amounts are clamped; a stored amount below the slider shows at its end.
        Assert.Equal(0.1f, (style with { ColorAmount = 0 }).ToRenderParams(ViewMode.Ao, 1, 1, 0).ColorAmount);
    }

    [Fact]
    public void Colour_amount_round_trips_in_the_style_string()
    {
        Assert.Equal(0.5, RenderStyle.Default.ColorAmount);
        Assert.Equal("", RenderStyle.Default.ToStyleString());
        var style = RenderStyle.Default with { ColorAmount = 0.35 };
        Assert.Equal("ca=0.35", style.ToStyleString());
        Assert.Equal(style, RenderStyle.FromStyleString("ca=0.35"));
        Assert.Equal("ca=1", (RenderStyle.Default with { ColorAmount = 1 }).ToStyleString());
        // Clamped like its neighbours; unreadable values keep the default.
        Assert.Equal(RenderStyle.MinColorAmount, RenderStyle.FromStyleString("ca=0").ColorAmount);
        Assert.Equal(1.0, RenderStyle.FromStyleString("ca=7").ColorAmount);
        var skipped = new List<string>();
        Assert.Equal(RenderStyle.Default, RenderStyle.FromStyleString("ca=lots", skipped));
        Assert.Equal(["ca 'lots'"], skipped);
    }

    [Fact]
    public void Colour_slider_and_clay_chips_show_where_the_colour_is_laid_over_clay()
    {
        var (vm, host) = Create();
        Assert.False(vm.ShowColorAmount); // Photo
        Assert.False(vm.ShowClayColours);
        vm.SelectedMode = ViewMode.Ao;
        Assert.True(vm.ShowColorAmount);
        Assert.True(vm.ShowClayColours); // the default 50% fades over the clay
        Assert.Equal("50%", vm.ColorAmountText);

        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        host.Reset();
        vm.ColorAmount = 1;
        Assert.Equal("100%", vm.ColorAmountText);
        Assert.False(vm.ShowClayColours); // full colour: the clay does not show
        Assert.Contains(nameof(vm.ShowClayColours), changed);
        Assert.Equal(1f, Assert.Single(host.Options).ColorAmount);
        vm.ColorAmount = 0.25;
        Assert.True(vm.ShowClayColours);
        Assert.Equal(0.25f, host.Options[^1].ColorAmount);
        Assert.Equal("ca=0.25", vm.CurrentStyle.ToStyleString());

        vm.Surface = SurfaceKind.Layer;
        Assert.True(vm.ShowColorAmount);
        vm.Surface = SurfaceKind.Clay;
        Assert.False(vm.ShowColorAmount);
        Assert.True(vm.ShowClayColours);
        vm.Surface = SurfaceKind.Material;
        vm.SelectedMode = ViewMode.Toon;
        Assert.True(vm.ShowColorAmount);
        vm.SelectedMode = ViewMode.XRay;
        Assert.False(vm.ShowColorAmount);
        Assert.False(vm.ShowClayColours);

        // Outside AO and Toon the amount restarts nothing.
        host.Reset();
        vm.ColorAmount = 0.6;
        Assert.Empty(host.Options);

        vm.ApplyStyle(RenderStyle.Default with { ColorAmount = 0.7 });
        Assert.Equal(0.7, vm.ColorAmount);
        Assert.Equal(0.7, vm.CurrentStyle.ColorAmount);
    }

    // ---- resin: opacity, tints and its own sheet ----

    [Theory]
    [MemberData(nameof(AllModes))]
    public void Resin_opacity_reaches_only_resin(ViewMode mode)
    {
        foreach (var surface in Enum.GetValues<SurfaceKind>())
        {
            var style = new RenderStyle { Surface = surface, ResinOpacity = 0.3 };
            var p = style.ToRenderParams(mode, 1, 1, 0);
            Assert.Equal(mode == ViewMode.Resin ? 0.3f : 1f, p.ResinOpacity, 5);
            // Elsewhere a change of the opacity never changes the render settings (no restart).
            if (mode != ViewMode.Resin) Assert.Equal(p, (style with { ResinOpacity = 0.8 }).ToRenderParams(mode, 1, 1, 0));
        }
        // Clamped to the slider's range.
        Assert.Equal(0.05f, new RenderStyle { ResinOpacity = 0 }.ToRenderParams(ViewMode.Resin, 1, 1, 0).ResinOpacity);
        Assert.Equal(1f, new RenderStyle { ResinOpacity = 3 }.ToRenderParams(ViewMode.Resin, 1, 1, 0).ResinOpacity);
    }

    [Fact]
    public void Resin_clay_takes_the_resin_colour_always_as_chosen()
    {
        var clay = new RenderStyle { Surface = SurfaceKind.Clay };
        Assert.Equal(Swatches.Resin[0].Top, clay.ResinColor);
        // The default resin colour is sent as itself: aqua (backend.h kDefaultResinTint), not zero.
        var p = clay.ToRenderParams(ViewMode.Resin, 1, 1, 0);
        Assert.Equal(SurfaceKind.Clay, p.Surface);
        Assert.Equal(0.036f, p.ClayColor.R, 2);
        Assert.Equal(0.480f, p.ClayColor.G, 2);
        Assert.Equal(0.434f, p.ClayColor.B, 2);
        var amber = clay with { ResinColor = Swatches.Resin[2].Top };
        Assert.Equal(Swatches.Resin[2].Top.ToLinear(), amber.ToRenderParams(ViewMode.Resin, 1, 1, 0).ClayColor);
        // The default clay colour is no longer a stand-in: an off-white resin stays off-white.
        var offWhite = clay with { ResinColor = Srgb8.Parse("#EFEBE4") };
        Assert.Equal(Srgb8.Parse("#EFEBE4").ToLinear(), offWhite.ToRenderParams(ViewMode.Resin, 1, 1, 0).ClayColor);
        // Resin never uses the clay colour, and the other modes never use the resin colour.
        Assert.Equal(p, (clay with { ClayColor = Swatches.Clay[3].Top }).ToRenderParams(ViewMode.Resin, 1, 1, 0));
        foreach (var mode in ViewModes.All.Where(m => m != ViewMode.Resin))
            foreach (var surface in Enum.GetValues<SurfaceKind>())
            {
                var style = new RenderStyle { Surface = surface };
                Assert.Equal(style.ToRenderParams(mode, 1, 1, 0), (style with { ResinColor = Swatches.Resin[3].Top }).ToRenderParams(mode, 1, 1, 0));
            }
        // The material and layer surfaces carry their own colours in Resin.
        Assert.Equal(default(Rgb), (amber with { Surface = SurfaceKind.Material }).ToRenderParams(ViewMode.Resin, 1, 1, 0).ClayColor);
        Assert.Equal(default(Rgb), (amber with { Surface = SurfaceKind.Layer }).ToRenderParams(ViewMode.Resin, 1, 1, 0).ClayColor);
        Assert.Equal(6, Swatches.Resin.Count);
        Assert.Equal(Swatches.Resin.Count, Swatches.Resin.Select(s => s.Top).Distinct().Count());
        // The first chip is the default (backend.h kDefaultResinTint, in sRGB).
        Assert.Equal(0.036f, Swatches.Resin[0].Top.ToLinear().R, 2);
        Assert.Equal(0.480f, Swatches.Resin[0].Top.ToLinear().G, 2);
        Assert.Equal(0.434f, Swatches.Resin[0].Top.ToLinear().B, 2);
    }

    [Fact]
    public void Resin_colour_is_stored_only_for_resin_views_and_resin_views_store_no_clay()
    {
        var style = RenderStyle.Default with { Surface = SurfaceKind.Clay, ClayColor = Swatches.Clay[3].Top, ResinColor = Srgb8.Parse("#EFEBE4") };
        Assert.Equal("sf=clay&clay=c47e62&rc=efebe4", style.ToStyleString());
        Assert.Equal("sf=clay&rc=efebe4", style.ToStyleString(ViewMode.Resin));
        Assert.Equal("sf=clay&clay=c47e62", style.ToStyleString(ViewMode.Ao));
        Assert.Equal("sf=clay", (style with { ResinColor = RenderStyle.Default.ResinColor }).ToStyleString(ViewMode.Resin));
        Assert.Equal(style, RenderStyle.FromStyleString(style.ToStyleString()));
        Assert.Equal(Srgb8.Parse("#EFEBE4"), RenderStyle.FromStyleString(style.ToStyleString(ViewMode.Resin)).ResinColor);
        Assert.Equal(new Srgb8(0xF0, 0xA0, 0x30), RenderStyle.FromStyleString("rc=#F0A030").ResinColor);
        var skipped = new List<string>();
        Assert.Equal(RenderStyle.Default, RenderStyle.FromStyleString("rc=amber", skipped));
        Assert.Equal(["rc 'amber'"], skipped);
    }

    [Fact]
    public void Resin_shows_its_own_white_sheet_and_has_no_ground_or_shadow_switch()
    {
        var p = RenderStyle.Default.ToRenderParams(ViewMode.Resin, 1, 1, RenderFlags.Ground | RenderFlags.NoShadows);
        // The model is rendered over a transparent film and the look puts the mode's white sheet
        // behind it. Resin casts no shadows, so it takes neither the ground nor the shadow switch.
        Assert.Equal(RenderFlags.Transparent, p.Flags);
        var look = RenderStyle.Default.ComposeLook(Presets.Default, ViewMode.Resin, 0);
        Assert.Equal(RsBackdrop.Solid, look.Backdrop);
        Assert.Equal(BackgroundPresets.ResinSheet.ToLinear(), look.BackdropColor);
        // Photo keeps the scene's own sky.
        Assert.Equal(RenderFlags.Ground, RenderStyle.Default.ToRenderParams(ViewMode.Photo, 1, 1, RenderFlags.Ground).Flags);
        Assert.Equal(RsBackdrop.None, RenderStyle.Default.ComposeLook(Presets.Default, ViewMode.Photo, 0).Backdrop);
        // Resin is lit like Photo: the preset's own look and exposure metering.
        Assert.Equal(Presets.ComposeLook(Presets.Default, ViewMode.Photo, 0).AutoExposure, look.AutoExposure);
    }

    [Fact]
    public void Resin_opacity_is_stored_only_for_resin_views()
    {
        Assert.Equal(0.5, RenderStyle.Default.ResinOpacity);
        var style = RenderStyle.Default with { ResinOpacity = 0.3 };
        Assert.Equal("op=0.3", style.ToStyleString());
        Assert.Equal("op=0.3", style.ToStyleString(ViewMode.Resin));
        Assert.Equal("", style.ToStyleString(ViewMode.Toon)); // it does nothing there
        Assert.Equal("", RenderStyle.Default.ToStyleString(ViewMode.Resin));
        Assert.Equal(style, RenderStyle.FromStyleString("op=0.3"));
        Assert.Equal(RenderStyle.MinResinOpacity, RenderStyle.FromStyleString("op=0").ResinOpacity);
        Assert.Equal(1.0, RenderStyle.FromStyleString("op=7").ResinOpacity);
        var skipped = new List<string>();
        Assert.Equal(RenderStyle.Default, RenderStyle.FromStyleString("op=clear", skipped));
        Assert.Equal(["op 'clear'"], skipped);
    }

    [Fact]
    public void Resin_named_views_keep_their_opacity_and_others_leave_it_alone()
    {
        var (vm, _) = Create(SyncStatus.Connected);
        vm.SelectedMode = ViewMode.Resin;
        vm.ResinOpacity = 0.35;
        vm.Surface = SurfaceKind.Clay;
        vm.SelectedResinSwatch = vm.ResinSwatches[2];
        var saved = vm.CaptureViewSettings();
        Assert.Equal("Resin", saved.Mode);
        Assert.Equal("sf=clay&op=0.35&rc=f0a030", saved.Style);

        var other = Create(SyncStatus.Connected).Vm;
        other.ResinOpacity = 0.8;
        Assert.Empty(other.ApplyViewSettings(saved));
        Assert.Equal((ViewMode.Resin, 0.35), (other.SelectedMode, other.ResinOpacity));
        Assert.Equal(vm.CurrentStyle, other.CurrentStyle);

        // A Toon view says nothing about the opacity: the one in use stays.
        vm.SelectedMode = ViewMode.Toon;
        var toon = vm.CaptureViewSettings();
        Assert.DoesNotContain("op=", toon.Style);
        Assert.Empty(other.ApplyViewSettings(toon));
        Assert.Equal((ViewMode.Toon, 0.35), (other.SelectedMode, other.ResinOpacity));
    }

    [Fact]
    public void Resin_views_leave_the_clay_colour_alone_and_others_the_resin_colour()
    {
        var (vm, _) = Create(SyncStatus.Connected);
        vm.SelectedMode = ViewMode.Resin;
        vm.Surface = SurfaceKind.Clay;
        vm.SelectedResinSwatch = vm.ResinSwatches[4];
        vm.ClayColor = Swatches.Clay[5].Top; // not stored by a Resin view
        var resin = vm.CaptureViewSettings();
        Assert.Equal("sf=clay&rc=5fd09a", resin.Style);

        var other = Create(SyncStatus.Connected).Vm;
        other.SelectedMode = ViewMode.Ao;
        other.SelectedClaySwatch = other.ClaySwatches[3];
        Assert.Empty(other.ApplyViewSettings(resin));
        Assert.Equal((ViewMode.Resin, Swatches.Resin[4].Top), (other.SelectedMode, other.ResinColor));
        Assert.Equal(Swatches.Clay[3].Top, other.ClayColor);

        // An AO view says nothing about the resin colour: the one in use stays.
        vm.SelectedMode = ViewMode.Ao;
        vm.SelectedResinSwatch = vm.ResinSwatches[1]; // not stored by an AO view
        var ao = vm.CaptureViewSettings();
        Assert.Equal("sf=clay&clay=7f8c99", ao.Style);
        Assert.Empty(other.ApplyViewSettings(ao));
        Assert.Equal((ViewMode.Ao, Swatches.Clay[5].Top, Swatches.Resin[4].Top), (other.SelectedMode, other.ClayColor, other.ResinColor));
    }

    [Fact]
    public void Resin_shows_the_opacity_slider_and_resin_chips_and_keeps_the_clay_colours_apart()
    {
        var (vm, host) = Create();
        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        Assert.False(vm.IsResin);
        vm.SelectedMode = ViewMode.Ao;
        vm.Surface = SurfaceKind.Clay;
        changed.Clear();
        vm.SelectedClaySwatch = vm.ClaySwatches[3];
        var aoClay = vm.ClayColor;
        // The clay chips leave the resin chips alone.
        Assert.DoesNotContain(nameof(MainViewModel.SelectedResinSwatch), changed);
        Assert.Equal(RenderStyle.Default.ResinColor, vm.ResinColor);

        vm.SelectedMode = ViewMode.Resin;
        Assert.True(vm.IsResin);
        Assert.Equal("50%", vm.ResinOpacityText);
        Assert.True(vm.ShowResinColours);
        Assert.False(vm.ShowClayColours);
        Assert.False(vm.ShowColorAmount);
        // The resin starts from its default colour, not the AO clay, which stays as it is.
        Assert.Equal(aoClay, vm.ClayColor);
        Assert.Same(vm.ResinSwatches[0], vm.SelectedResinSwatch);
        Assert.Equal(Swatches.Resin[0].Top.ToLinear(), host.Options[^1].ClayColor);
        changed.Clear();
        vm.SelectedResinSwatch = vm.ResinSwatches[3];
        Assert.Equal(Swatches.Resin[3].Top, vm.ResinColor);
        Assert.Equal(Swatches.Resin[3].Top.ToLinear(), host.Options[^1].ClayColor);
        // The resin chips leave the clay chips alone.
        Assert.Contains(nameof(MainViewModel.SelectedResinSwatch), changed);
        Assert.DoesNotContain(nameof(MainViewModel.SelectedClaySwatch), changed);
        Assert.Equal(aoClay, vm.ClayColor);
        Assert.Same(vm.ClaySwatches[3], vm.SelectedClaySwatch);

        host.Reset();
        vm.ResinOpacity = 0.25;
        Assert.Equal("25%", vm.ResinOpacityText);
        Assert.Equal(0.25f, Assert.Single(host.Options).ResinOpacity);

        // Back to AO: its clay is sent, and the resin colour waits for the next visit.
        vm.SelectedMode = ViewMode.Ao;
        Assert.Equal(aoClay, vm.ClayColor);
        Assert.Equal(aoClay.ToLinear(), host.Options[^1].ClayColor);
        Assert.False(vm.IsResin);
        Assert.False(vm.ShowResinColours);
        vm.SelectedClaySwatch = vm.ClaySwatches[4];
        Assert.Equal(Swatches.Resin[3].Top, vm.ResinColor);
        vm.SelectedMode = ViewMode.Resin;
        Assert.Equal(Swatches.Resin[3].Top, vm.ResinColor);
        Assert.Equal(Swatches.Clay[4].Top, vm.ClayColor);
        Assert.Equal(Swatches.Resin[3].Top.ToLinear(), host.Options[^1].ClayColor);

        vm.Surface = SurfaceKind.Material;
        Assert.False(vm.ShowResinColours);
        // Outside Resin the opacity restarts nothing.
        vm.SelectedMode = ViewMode.Photo;
        host.Reset();
        vm.ResinOpacity = 0.6;
        Assert.Empty(host.Options);
    }

    [Fact]
    public void Style_string_reading_is_tolerant()
    {
        var skipped = new List<string>();
        var s = RenderStyle.FromStyleString("future=1&surface=plastic&ao=999&bands=3.6&bg=nope&clay=FFF&&weight=abc", skipped);
        Assert.Equal(RenderStyle.MaxAoDistance, s.AoDistance);
        Assert.Equal(4, s.ToonBands);
        Assert.Equal(new Srgb8(255, 255, 255), s.ClayColor);
        Assert.Equal(SurfaceKind.Material, s.Surface);
        Assert.Equal(BackgroundKind.Scene, s.Background.Kind);
        Assert.Equal(["surface 'plastic'", "bg 'nope'", "weight 'abc'"], skipped);
        Assert.Equal(RenderStyle.Default, RenderStyle.FromStyleString(null));
    }

    [Theory]
    [InlineData("scene", BackgroundKind.Scene, null, null)]
    [InlineData("Transparent", BackgroundKind.Transparent, null, null)]
    [InlineData("#f3efe7", BackgroundKind.Colour, "#F3EFE7", "#F3EFE7")]
    [InlineData("fff,#000000", BackgroundKind.Gradient, "#FFFFFF", "#000000")]
    public void Backgrounds_parse(string text, BackgroundKind kind, string? top, string? bottom)
    {
        Assert.True(Background.TryParse(text, out var b));
        Assert.Equal(kind, b.Kind);
        if (top != null) Assert.Equal((top, bottom), (b.Top.ToString(), b.Bottom.ToString()));
        Assert.True(Background.TryParse(b.Id, out var again));
        Assert.Equal(b, again);
    }

    [Theory]
    [InlineData("")]
    [InlineData("#12345")]
    [InlineData("red")]
    [InlineData("#fff,#000,#111")]
    [InlineData("#GGGGGG")]
    public void Bad_backgrounds_are_rejected(string text) => Assert.False(Background.TryParse(text, out _));

    [Fact]
    public void Named_views_round_trip_the_mode_and_its_style()
    {
        var (vm, _) = Create(SyncStatus.Connected);
        vm.SelectedMode = ViewMode.Toon;
        vm.ApplyStyle(new RenderStyle
        {
            Surface = SurfaceKind.Clay, ToonBands = 4, KeyLight = KeyLight.Sun, LineWeight = 1.5,
            Background = Background.Solid(Srgb8.Parse("#F3EFE7")), Ground = false,
        });
        var saved = vm.CaptureViewSettings();
        Assert.Equal("Toon", saved.Mode);
        Assert.Equal("sf=clay&tb=4&key=sun&lw=1.5&bg=f3efe7&gr=0", saved.Style);
        Assert.False(saved.TransparentBackground);

        // Through the wire, as an older plugin would see and store it, and back.
        var wire = (ViewSettingsApply)MessageCodec.DecodeFrame(MessageCodec.EncodeFrame(new ViewSettingsApply { ViewName = "A", Settings = saved }));
        Assert.Equal(saved, wire.Settings);

        var other = Create(SyncStatus.Connected).Vm;
        Assert.Empty(other.ApplyViewSettings(wire.Settings));
        Assert.Equal(ViewMode.Toon, other.SelectedMode);
        Assert.Equal(vm.CurrentStyle, other.CurrentStyle);
        Assert.Equal(saved, other.CaptureViewSettings());
    }

    [Fact]
    public void Old_named_view_settings_reset_the_style_and_keep_their_transparency()
    {
        var (vm, _) = Create(SyncStatus.Connected);
        vm.SelectedMode = ViewMode.Ao;
        vm.ApplyStyle(new RenderStyle { Surface = SurfaceKind.Clay, InkOutlines = true, Background = Background.Solid(new(0, 0, 0)) });
        // Saved by 0.1.0: no style, transparent sky on.
        var old = new ViewSettings
        {
            Mode = "Line", PresetId = "overcast-soft", Lighting = "preset", TimeOfDay = 12, TransparentBackground = true,
            MaxSamples = 256, ResolutionScale = 1,
        };
        Assert.Empty(vm.ApplyViewSettings(old));
        Assert.Equal(ViewMode.Line, vm.SelectedMode);
        Assert.Equal(RenderStyle.Default with { Background = Background.Transparent }, vm.CurrentStyle);
        // Saved again unchanged, it is the same record: an older plugin reports Unchanged.
        Assert.Equal(old, vm.CaptureViewSettings());
    }

    [Fact]
    public void A_transparent_background_travels_as_the_old_switch()
    {
        var (vm, _) = Create(SyncStatus.Connected);
        vm.Background = BackgroundKind.Transparent;
        var saved = vm.CaptureViewSettings();
        Assert.True(saved.TransparentBackground);
        Assert.Equal("", saved.Style);
        vm.Background = BackgroundKind.Colour;
        saved = vm.CaptureViewSettings();
        Assert.False(saved.TransparentBackground);
        Assert.Equal("bg=ffffff", saved.Style);
    }

    [Fact]
    public void Unreadable_style_values_are_reported_and_the_rest_applies()
    {
        var (vm, _) = Create(SyncStatus.Connected);
        var s = new ViewSettings
        {
            Mode = "Ao", Style = "surface=clay&bg=purple&ao=2", PresetId = "overcast-soft", Lighting = "preset", TimeOfDay = 12,
            MaxSamples = 256, ResolutionScale = 1,
        };
        var skipped = vm.ApplyViewSettings(s);
        Assert.Equal(["bg 'purple'"], skipped);
        Assert.Equal(ViewMode.Ao, vm.SelectedMode);
        Assert.Equal(SurfaceKind.Clay, vm.Surface);
        Assert.Equal(2, vm.AoDistance);
    }

    // ---- command line ----

    [Fact]
    public void Command_line_accepts_every_mode_and_style_option()
    {
        foreach (var mode in ViewModes.All)
            Assert.Equal(mode, AppOptions.Parse(["--mode", mode.Id().ToLowerInvariant()]).Mode);
        Assert.Equal(ViewMode.XRay, AppOptions.Parse(["--mode", "x-ray"]).Mode);

        var o = AppOptions.Parse(["--mode", "toon", "--surface", "layer", "--ao-distance", "2.5", "--ao-strength", "0.5",
            "--toon-bands", "5", "--toon-light", "camera", "--outline", "--line-weight", "1.5", "--soft-edges", "--ground",
            "--background", "#FFFFFF,#D5DADE", "--no-shadows"]);
        Assert.Equal(new RenderStyle
        {
            Surface = SurfaceKind.Layer, AoDistance = 2.5, AoStrength = 0.5, ToonBands = 5, KeyLight = KeyLight.Camera,
            InkOutlines = true, LineWeight = 1.5, SoftEdges = true,
            Background = Background.Gradient(Srgb8.Parse("#FFFFFF"), Srgb8.Parse("#D5DADE")),
        }, o.Style);
        Assert.Equal(RenderFlags.Ground | RenderFlags.NoShadows, o.Flags);

        var clay = AppOptions.Parse(["--mode", "ao", "--clay-color", "#C47E62"]);
        Assert.Equal((SurfaceKind.Clay, Srgb8.Parse("#C47E62")), (clay.Style.Surface, clay.Style.ClayColor));
        Assert.Equal(BackgroundKind.Transparent, AppOptions.Parse(["--transparent"]).Style.Background.Kind);
        Assert.Equal(BackgroundKind.Colour, AppOptions.Parse(["--background", "f3efe7"]).Style.Background.Kind);
        Assert.Equal(BackgroundKind.Scene, AppOptions.Parse(["--transparent", "--background", "scene"]).Style.Background.Kind);
        Assert.Equal(0u, (uint)(AppOptions.Parse(["--transparent"]).Flags & RenderFlags.Transparent));
        Assert.False(AppOptions.Parse(["--no-ground"]).Style.Ground);
        Assert.True(AppOptions.Parse(["--ao-distance", "2", "--ao-distance", "auto"]).Style.AoDistanceIsAuto);
        Assert.Equal(0.3, AppOptions.Parse(["--mode", "ao", "--color-amount", "0.3"]).Style.ColorAmount);
        Assert.Equal(0.3, AppOptions.Parse(["--mode", "resin", "--opacity", "0.3"]).Style.ResinOpacity);
        Assert.Equal(ViewMode.Resin, AppOptions.Parse(["--mode", "resin", "--lighting", "cloudy"]).Mode);
        // In Resin the clay colour option sets the resin colour, before or after the mode.
        var amber = AppOptions.Parse(["--mode", "resin", "--surface", "clay", "--clay-color", "#F0A030"]).Style;
        Assert.Equal((SurfaceKind.Clay, Srgb8.Parse("#F0A030"), RenderStyle.Default.ClayColor), (amber.Surface, amber.ResinColor, amber.ClayColor));
        Assert.Equal(Srgb8.Parse("#F0A030").ToLinear(), amber.ToRenderParams(ViewMode.Resin, 1, 1, 0).ClayColor);
        var offWhite = AppOptions.Parse(["--clay-color", "#EFEBE4", "--mode", "resin"]).Style;
        Assert.Equal((SurfaceKind.Clay, Srgb8.Parse("#EFEBE4")), (offWhite.Surface, offWhite.ResinColor));
        Assert.Equal(Srgb8.Parse("#EFEBE4").ToLinear(), offWhite.ToRenderParams(ViewMode.Resin, 1, 1, 0).ClayColor);
        Assert.Equal(RenderStyle.Default.ResinColor, clay.Style.ResinColor);
        // A surface after the clay colour keeps the material over that clay.
        var sand = AppOptions.Parse(["--mode", "ao", "--clay-color", "#D8C6A5", "--surface", "material"]).Style;
        Assert.Equal((SurfaceKind.Material, Srgb8.Parse("#D8C6A5")), (sand.Surface, sand.ClayColor));
        Assert.Equal(Srgb8.Parse("#D8C6A5").ToLinear(), sand.ToRenderParams(ViewMode.Ao, 1, 1, 0).ClayColor);
    }

    [Theory]
    [InlineData("--mode", "paper")]
    [InlineData("--surface", "plastic")]
    [InlineData("--clay-color", "beige")]
    [InlineData("--ao-distance", "0")]
    [InlineData("--ao-strength", "9")]
    [InlineData("--toon-bands", "6")]
    [InlineData("--toon-bands", "2.5")]
    [InlineData("--toon-light", "moon")]
    [InlineData("--line-weight", "NaN")]
    [InlineData("--color-amount", "0.05")]
    [InlineData("--color-amount", "1.5")]
    [InlineData("--opacity", "0.01")]
    [InlineData("--opacity", "1.5")]
    [InlineData("--background", "#12,#34")]
    public void Command_line_rejects_bad_style_values(string option, string value) =>
        Assert.Throws<ArgumentException>(() => AppOptions.Parse([option, value]));

    [Fact]
    public void Lighting_choice_is_photo_only_on_the_command_line()
    {
        Assert.Throws<ArgumentException>(() => AppOptions.Parse(["--mode", "toon", "--lighting", "cloudy"]));
        Assert.Throws<ArgumentException>(() => AppOptions.Parse(["--mode", "ao", "--pipe", "x", "--lighting", "rhino"]));
        Assert.Equal(15, AppOptions.Parse(["--mode", "toon", "--hour", "15"]).PresetHour);
    }

    // ---- the core accepts every mode (reference backend) ----

    [Theory]
    [MemberData(nameof(AllModes))]
    public async Task Every_mode_renders_through_the_shared_settings_path(ViewMode mode)
    {
        if (!CoreLibrary.TryLoad()) Assert.Skip("rhinoscape_core.dll not found: " + CoreLibrary.LastLoadError);
        using var session = CoreSession.Create(new SessionOptions(RsBackendKind.Reference, RsDeviceKind.Cpu));
        var done = new TaskCompletionSource<rs_frame_info>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.FrameAvailable += f => { if (f.samples >= 2 || f.converged != 0) done.TrySetResult(f); };
        var sink = new CoreSceneSink(session);
        DemoScene.Build(sink, new OrbitCamera().ToCameraData(), Presets.Default.Environment(12));
        var style = new RenderStyle
        {
            Surface = SurfaceKind.Clay, InkOutlines = true, SoftEdges = true, KeyLight = KeyLight.Camera,
            Background = Background.Gradient(Srgb8.Parse("#FFFFFF"), Srgb8.Parse("#D5DADE")),
        };
        session.SetLook(style.ComposeLook(Presets.Default, mode, 0).ToNativeLook());
        sink.Commit(1);
        var s = rs_render_settings.Create();
        style.ToRenderParams(mode, 2, 1, 0).Fill(ref s);
        s.width = 64; s.height = 48; s.max_samples = 2; s.preview_scale = 1;
        session.StartRender(s);
        var frame = await done.Task.WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);
        Assert.Equal((64u, 48u), (frame.width, frame.height));
        byte[]? pixels = null;
        Assert.True(session.TryReadDisplay(ref pixels, out _, out _));
    }
}
