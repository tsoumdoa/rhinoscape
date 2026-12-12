using Avalonia.Controls;
using Avalonia.Input;
using Rhinoscape.App.Library;
using Rhinoscape.App.ViewModels;

namespace Rhinoscape.App.Views;

/// <summary>
/// Makes the viewport a drop target for library swatches: the drop point becomes a ray through
/// the rendered camera, and the plugin assigns the material to the first object it hits.
/// </summary>
public static class MaterialDrop
{
    public static void Attach(Control viewport, Func<MainViewModel?> vm)
    {
        DragDrop.SetAllowDrop(viewport, true);
        DragDrop.AddDragOverHandler(viewport, (_, e) =>
        {
            bool ok = MaterialDragData.Read(e) != null && vm()?.MaterialLibrary is { CanDrop: true } && vm()?.Frame != null;
            e.DragEffects = ok ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        });
        DragDrop.AddDropHandler(viewport, (_, e) =>
        {
            var main = vm();
            var key = MaterialDragData.Read(e);
            if (main?.MaterialLibrary is not { } lib || key is null || main.Frame is not { } frame) return;
            var p = e.GetPosition(viewport);
            lib.DropOnViewport(key, frame.Size.Width, frame.Size.Height, viewport.Bounds.Width, viewport.Bounds.Height, p.X, p.Y);
            e.Handled = true;
        });
    }
}
