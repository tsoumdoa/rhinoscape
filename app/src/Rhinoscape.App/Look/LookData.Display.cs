using Rhinoscape.App.Interop;
using Rhinoscape.App.Scene;

namespace Rhinoscape.App.Look;

// API 0.7 additions to the look: outlines and the backdrop. Kept apart from Presets.cs,
// which holds the photographic look. See RenderStyle.ComposeLook.
public sealed partial record LookData
{
    /// <summary>Ink outlines: 0 = the mode's own (drawn in Line, Toon, Sketch and Blueprint), &gt; 0 = opacity, &lt; 0 = none.</summary>
    public float Outline { get; init; }

    /// <summary>What is composited behind the model in the display image. Needs a transparent render.</summary>
    public RsBackdrop Backdrop { get; init; }

    /// <summary>Linear colour of a solid backdrop, or the top of a gradient.</summary>
    public Rgb BackdropColor { get; init; }

    /// <summary>Linear colour at the bottom of a gradient backdrop.</summary>
    public Rgb BackdropColor2 { get; init; }

    /// <summary><see cref="ToNative"/> with the API 0.7 fields. Use this to send a look to the core.</summary>
    public unsafe rs_look_desc ToNativeLook()
    {
        var d = ToNative();
        d.outline = Outline;
        d.backdrop = (uint)Backdrop;
        d.backdrop_color[0] = BackdropColor.R;
        d.backdrop_color[1] = BackdropColor.G;
        d.backdrop_color[2] = BackdropColor.B;
        d.backdrop_color2[0] = BackdropColor2.R;
        d.backdrop_color2[1] = BackdropColor2.G;
        d.backdrop_color2[2] = BackdropColor2.B;
        return d;
    }
}
