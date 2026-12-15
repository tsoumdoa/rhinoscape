using Rhinoscape.App.Look;
using Rhinoscape.App.ViewModels;
using Rhinoscape.Protocol;
using FakeHost = Rhinoscape.App.Tests.MainViewModelTests.FakeHost;

namespace Rhinoscape.App.Tests;

/// <summary>Style values at the ends of their ranges.</summary>
public class StyleEdgeCaseTests
{
    [Fact]
    public void The_longest_style_fits_an_older_plugins_mode_field()
    {
        // Every key present, every value at its longest. An older plugin keeps 128 characters
        // of the mode text and would cut anything longer off without warning.
        var longest = new RenderStyle
        {
            Surface = SurfaceKind.Layer, ClayColor = Srgb8.Parse("#987654"), ColorAmount = 0.987, AoDistance = 19.987, AoStrength = 3.987,
            ToonBands = 5, KeyLight = KeyLight.Sun, InkOutlines = true, LineWeight = 3.987, SoftEdges = true,
            Background = Background.Gradient(Srgb8.Parse("#112233"), Srgb8.Parse("#445566")), Ground = false, AoOverlay = true,
            ResinOpacity = 0.987, ResinColor = Srgb8.Parse("#876543"),
        };
        Assert.Equal(15, longest.ToStyleString().Split('&').Length); // a new key must be added here, and still fit
        Assert.Equal(longest, RenderStyle.FromStyleString(longest.ToStyleString()));
        // A view stores the style it was saved in: the resin opacity and colour only for Resin,
        // the clay colour for every other mode.
        foreach (var mode in ViewModes.All)
        {
            string text = longest.ToStyleString(mode);
            Assert.Equal(mode == ViewMode.Resin ? 14 : 13, text.Split('&').Length);
            Assert.Equal(mode == ViewMode.Resin, text.Contains("rc="));
            Assert.Equal(mode != ViewMode.Resin, text.Contains("clay="));
            int length = mode.Id().Length + 1 + text.Length;
            // Resin's text (no clay, opacity and resin colour) is 119 characters, every other 112.
            Assert.Equal(mode == ViewMode.Resin ? 119 : 112, text.Length);
            Assert.True(length <= 128, $"{mode}: {length} characters: {text}");
        }
    }

    [Fact]
    public void A_black_clay_is_black_not_the_default_clay()
    {
        var black = new RenderStyle { Surface = SurfaceKind.Clay, ClayColor = new Srgb8(0, 0, 0) };
        var sent = black.ToRenderParams(ViewMode.Ao, 1, 1, 0).ClayColor;
        // All zero would ask the core for its default warm white.
        Assert.True(sent.R > 0 && sent.G > 0 && sent.B > 0);
        Assert.True(sent.R < 0.001f);
        Assert.Equal(new Srgb8(128, 0, 0).ToLinear(), (black with { ClayColor = new Srgb8(128, 0, 0) }).ToRenderParams(ViewMode.Ao, 1, 1, 0).ClayColor);
    }

    [Fact]
    public void An_occlusion_distance_beyond_the_slider_survives_loading_and_saving()
    {
        var host = new FakeHost();
        var vm = new MainViewModel(host, SyncStatus.Demo);
        vm.Initialize();
        vm.SelectedMode = ViewMode.Ao;
        vm.ApplyStyle(RenderStyle.FromStyleString("ao=12"));
        Assert.Equal(12f, host.Options[^1].AoDistance);
        Assert.Equal(12, vm.CurrentStyle.AoDistance);
        Assert.Equal("12.0 m", vm.AoDistanceText);
        // The slider shows its end stop; echoing that back is not the user moving it.
        Assert.Equal(MainViewModel.MaxAoDistanceSlider, vm.AoDistanceSlider);
        vm.AoDistanceSlider = MainViewModel.MaxAoDistanceSlider;
        Assert.Equal(12, vm.CurrentStyle.AoDistance);
        vm.AoDistanceSlider = 2;
        Assert.Equal(2, vm.CurrentStyle.AoDistance);
    }
}
