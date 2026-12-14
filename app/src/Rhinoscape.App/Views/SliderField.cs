using Avalonia;
using Avalonia.Controls;

namespace Rhinoscape.App.Views;

/// <summary>A one-row slider that carries its own label and formatted value,
/// so a parameter needs no separate caption or readout.</summary>
public sealed class SliderField : Slider
{
    public static readonly StyledProperty<string?> LabelProperty =
        AvaloniaProperty.Register<SliderField, string?>(nameof(Label));
    public string? Label { get => GetValue(LabelProperty); set => SetValue(LabelProperty, value); }

    public static readonly StyledProperty<string?> ValueTextProperty =
        AvaloniaProperty.Register<SliderField, string?>(nameof(ValueText));
    public string? ValueText { get => GetValue(ValueTextProperty); set => SetValue(ValueTextProperty, value); }
}
