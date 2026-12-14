using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Rhinoscape.App.Rendering;
using Rhinoscape.App.Scene;
using Rhinoscape.App.ViewModels;

namespace Rhinoscape.App.Views;

/// <summary>Project the world axes onto the current camera plane. The same
/// basis unprojects a click onto a face, edge, or isometric corner.</summary>
public sealed class ViewCube : Control
{
    public static readonly StyledProperty<CameraData?> CameraProperty =
        AvaloniaProperty.Register<ViewCube, CameraData?>(nameof(Camera));
    public CameraData? Camera { get => GetValue(CameraProperty); set => SetValue(CameraProperty, value); }

    public static readonly (string Label, Vec3 Normal)[] Faces =
    [
        ("Top", Vec3.UnitZ), ("Bottom", new(0, 0, -1)),
        ("Front", new(0, -1, 0)), ("Back", new(0, 1, 0)),
        ("Right", new(1, 0, 0)), ("Left", new(-1, 0, 0)),
    ];
    private static readonly IBrush Ink = Brush.Parse("#F7F7F7");
    private static readonly IBrush Hover = Brush.Parse("#EC007C6C");
    private static readonly IBrush[] Fills = [Brush.Parse("#C54E4E4E"), Brush.Parse("#C5333333"), Brush.Parse("#C5222222")];
    private static readonly Pen Outline = new(Brush.Parse("#A6F7F7F7"), 1);
    private Point? _pointer, _press;
    private bool _dragging;
    private double Scale => Math.Min(Bounds.Width, Bounds.Height) * .29;
    static ViewCube() => AffectsRender<ViewCube>(CameraProperty);

    internal Vec3? Hit(Point position)
    {
        if (Camera is not { } c || Scale <= 0) return null;
        var v = position - new Rect(Bounds.Size).Center;
        var point = ViewCamera.Right(c) * (v.X / Scale) - ViewCamera.Up(c) * (v.Y / Scale);
        var f = ViewCamera.Forward(c);
        foreach (var (_, normal) in Faces)
        {
            double facing = f.Dot(normal);
            if (facing >= -1e-6) continue;
            var hit = point + f * ((1 - point.Dot(normal)) / facing);
            if (Math.Max(Math.Abs(hit.X), Math.Max(Math.Abs(hit.Y), Math.Abs(hit.Z))) > 1.00001) continue;
            static int Snap(double x) => Math.Abs(x) > .74 ? Math.Sign(x) : 0;
            return new(Snap(hit.X), Snap(hit.Y), Snap(hit.Z));
        }
        return null;
    }

    public override void Render(DrawingContext context)
    {
        if (Camera is not { } c) return;
        var f = ViewCamera.Forward(c);
        var r = ViewCamera.Right(c);
        var u = ViewCamera.Up(c);
        var centre = new Rect(Bounds.Size).Center;
        Point Project(Vec3 v) => centre + new Vector(v.Dot(r), -v.Dot(u)) * Scale;
        var hover = !_dragging && _pointer is Point p ? Hit(p) : null;
        for (int i = 0; i < Faces.Length; i++)
        {
            var (label, normal) = Faces[i];
            double facing = -normal.Dot(f);
            if (facing <= 1e-6) continue;
            var x = Faces[(i + 2) % 6].Normal;
            var y = Vec3.Cross(normal, x);
            var shape = new StreamGeometry();
            using (var path = shape.Open())
            {
                path.BeginFigure(Project(normal - x - y), true);
                path.LineTo(Project(normal + x - y));
                path.LineTo(Project(normal + x + y));
                path.LineTo(Project(normal - x + y));
                path.EndFigure(true);
            }
            context.DrawGeometry(hover?.Dot(normal) > 0 ? Hover : Fills[i / 2], Outline, shape);
            if (facing < .36) continue;
            var text = new FormattedText(label, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                new Typeface(FontFamily.Default, weight: FontWeight.SemiBold), facing > .75 ? 10 : 9, Ink);
            var at = Project(normal);
            context.DrawText(text, new(at.X - text.Width / 2, at.Y - text.Height / 2));
        }
        if (hover is { } target && target.Length > 1)
            context.DrawEllipse(Ink, null, Project(target), 2.5, 2.5);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        _press = _pointer = e.GetPosition(this);
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        var p = e.GetPosition(this);
        if (_press is { } start && (_dragging || ((Vector)(p - start)).Length > 3) &&
            DataContext is MainViewModel vm && vm.BeginNavigation())
        {
            var delta = p - (_dragging ? _pointer!.Value : start);
            _dragging = true;
            vm.Navigate(NavigateKind.Orbit, delta.X, delta.Y, 260);
        }
        _pointer = p;
        InvalidateVisual();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        if (_press != null && !_dragging && Hit(e.GetPosition(this)) is { } direction &&
            DataContext is MainViewModel vm) vm.Orient(direction);
        e.Pointer.Capture(null);
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        _press = null;
        _dragging = false;
        InvalidateVisual();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        if (!_dragging) _pointer = null;
        InvalidateVisual();
    }
}
