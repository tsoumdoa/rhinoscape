using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Rhinoscape.App.Library;
using Rhinoscape.App.ViewModels;

namespace Rhinoscape.App.Views;

/// <summary>
/// The material library drawer. Swatches can be dragged onto the viewport (see
/// <see cref="MaterialDrop"/>) or onto a layer row here.
/// </summary>
public partial class MaterialLibraryView : UserControl
{
    private const double DragThreshold = 6;
    private PointerPressedEventArgs? _pressed;
    private Point _pressedAt;
    private string? _pressedKey;
    private ListBoxItem? _dropHighlight;

    public MaterialLibraryView()
    {
        InitializeComponent();
        // Tunnel + handledEventsToo: ListBoxItem handles presses for selection; we still need them.
        Swatches.AddHandler(PointerPressedEvent, OnSwatchPressed, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
        Swatches.AddHandler(PointerMovedEvent, OnSwatchMoved, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
        Swatches.AddHandler(PointerReleasedEvent, (_, _) => _pressed = null, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);

        DragDrop.AddDragOverHandler(LayerList, OnLayerDragOver);
        DragDrop.AddDragLeaveHandler(LayerList, (_, _) => Highlight(null));
        DragDrop.AddDropHandler(LayerList, OnLayerDrop);
    }

    private MaterialLibraryViewModel? Vm => DataContext as MaterialLibraryViewModel;

    private void OnSwatchPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(Swatches).Properties.IsLeftButtonPressed) return;
        var item = (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true);
        if (item?.DataContext is not MaterialItem m) return;
        _pressed = e;
        _pressedAt = e.GetPosition(Swatches);
        _pressedKey = m.Key;
    }

    private async void OnSwatchMoved(object? sender, PointerEventArgs e)
    {
        if (_pressed is not { } pressed || _pressedKey is not { } key) return;
        var p = e.GetPosition(Swatches);
        if (Math.Abs(p.X - _pressedAt.X) < DragThreshold && Math.Abs(p.Y - _pressedAt.Y) < DragThreshold) return;
        _pressed = null;
        _pressedKey = null;
        try { await DragDrop.DoDragDropAsync(pressed, MaterialDragData.Create(key), DragDropEffects.Copy); }
        catch (Exception ex) { if (Vm is { } vm) vm.Status = "Drag failed: " + ex.Message; }
        finally { Highlight(null); }
    }

    private LayerTarget? LayerAt(DragEventArgs e, out ListBoxItem? row)
    {
        row = (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true);
        return row?.DataContext as LayerTarget;
    }

    private void OnLayerDragOver(object? sender, DragEventArgs e)
    {
        var layer = LayerAt(e, out var row);
        bool ok = layer != null && MaterialDragData.Read(e) != null && Vm is { CanDrop: true };
        e.DragEffects = ok ? DragDropEffects.Copy : DragDropEffects.None;
        Highlight(ok ? row : null);
        e.Handled = true;
    }

    private void OnLayerDrop(object? sender, DragEventArgs e)
    {
        Highlight(null);
        var layer = LayerAt(e, out _);
        var key = MaterialDragData.Read(e);
        if (layer is null || key is null || Vm is not { } vm) return;
        vm.SelectedLayer = layer;
        vm.AssignToLayer(key, layer);
        e.Handled = true;
    }

    private void Highlight(ListBoxItem? row)
    {
        if (ReferenceEquals(row, _dropHighlight)) return;
        _dropHighlight?.Classes.Remove("droptarget");
        _dropHighlight = row;
        _dropHighlight?.Classes.Add("droptarget");
    }
}
