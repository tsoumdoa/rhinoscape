using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Rhinoscape.App.Rendering;

namespace Rhinoscape.App.Views;

/// <summary>The render fills the pane. Where the pane shows more than Rhino's
/// viewport, hairlines mark the edges of the frame Rhino sees and export saves.</summary>
public sealed class FrameGuide : Control
{
    public static readonly StyledProperty<double?> AspectProperty =
        AvaloniaProperty.Register<FrameGuide, double?>(nameof(Aspect));
    public double? Aspect { get => GetValue(AspectProperty); set => SetValue(AspectProperty, value); }
    /// <summary>The picture the guide lies over. Its shape places the frame while
    /// a resized pane still shows the previous render.</summary>
    public static readonly StyledProperty<IImage?> SourceProperty =
        AvaloniaProperty.Register<FrameGuide, IImage?>(nameof(Source));
    public IImage? Source { get => GetValue(SourceProperty); set => SetValue(SourceProperty, value); }

    private static readonly Pen Light = new(new SolidColorBrush(Colors.White, .6), 1);
    private static readonly Pen Dark = new(new SolidColorBrush(Colors.Black, .3), 1);
    static FrameGuide() => AffectsRender<FrameGuide>(AspectProperty, SourceProperty);

    public override void Render(DrawingContext context)
    {
        var image = Source?.Size;
        var pane = RenderController.FrameIn(Bounds.Size, image, null);
        var frame = RenderController.FrameIn(Bounds.Size, image, Aspect);
        void Edge(Point a, Point b, Vector outward)
        {
            context.DrawLine(Dark, a + outward, b + outward);
            context.DrawLine(Light, a, b);
        }
        if (pane.Width - frame.Width >= 2)
        {
            double left = Math.Round(frame.X) - .5, right = Math.Round(frame.Right) + .5;
            Edge(new(left, pane.Y), new(left, pane.Bottom), new(-1, 0));
            Edge(new(right, pane.Y), new(right, pane.Bottom), new(1, 0));
        }
        if (pane.Height - frame.Height >= 2)
        {
            double top = Math.Round(frame.Y) - .5, bottom = Math.Round(frame.Bottom) + .5;
            Edge(new(pane.X, top), new(pane.Right, top), new(0, -1));
            Edge(new(pane.X, bottom), new(pane.Right, bottom), new(0, 1));
        }
    }
}
