using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rhinoscape.App.Look;
using Rhinoscape.Protocol;

namespace Rhinoscape.App.ViewModels;

/// <summary>What the named-view controls ask for; implemented by the session-bound protocol link.</summary>
public interface INamedViewActions
{
    /// <summary>Each returns false if no Rhino session is available.</summary>
    bool Save(string viewName, ViewSettings settings);
    bool Recall(string viewName);
    bool Forget(string viewName);
}

/// <summary>One row of the named-view picker.</summary>
public sealed class NamedViewItem(string name, bool hasSettings, bool isActive)
{
    public string Name { get; } = name;
    public bool HasSettings { get; } = hasSettings;
    public bool IsActive { get; } = isActive;
    public override string ToString() => Name + (HasSettings ? " •" : "") + (IsActive ? "  (current)" : "");
}

// Design doc F10: the app's settings saved per Rhino named view, in the .3dm.
public partial class MainViewModel
{
    /// <summary>Set by the app when connected to Rhino. Null: the named-view controls are disabled.</summary>
    public INamedViewActions? NamedViewActions
    {
        get => _namedViewActions;
        set { _namedViewActions = value; NotifyNamedViewCommands(); }
    }
    private INamedViewActions? _namedViewActions;

    [ObservableProperty] private IReadOnlyList<NamedViewItem> _namedViewItems = [];
    [ObservableProperty] private NamedViewItem? _selectedNamedView;
    /// <summary>Apply a view's saved settings when that view is restored in Rhino.</summary>
    [ObservableProperty] private bool _recallOnViewRestore = true;

    public bool HasNamedViews => NamedViewItems.Count > 0;
    public string NamedViewHint => NamedViewActions is null
        ? "Connect to Rhino to use named views."
        : HasNamedViews ? "• = settings saved in the .3dm" : "No named views in this model.";

    partial void OnNamedViewItemsChanged(IReadOnlyList<NamedViewItem> value)
    {
        OnPropertyChanged(nameof(HasNamedViews));
        OnPropertyChanged(nameof(NamedViewHint));
    }

    partial void OnSelectedNamedViewChanged(NamedViewItem? value) => NotifyNamedViewCommands();

    private void NotifyNamedViewCommands()
    {
        OnPropertyChanged(nameof(NamedViewHint));
        SaveNamedViewCommand.NotifyCanExecuteChanged();
        RecallNamedViewCommand.NotifyCanExecuteChanged();
        ForgetNamedViewCommand.NotifyCanExecuteChanged();
    }

    private bool CanUseNamedView() => NamedViewActions is not null && SelectedNamedView is not null;
    private bool CanRecallNamedView() => CanUseNamedView() && SelectedNamedView!.HasSettings;

    [RelayCommand(CanExecute = nameof(CanUseNamedView))]
    private void SaveNamedView()
    {
        if (SelectedNamedView is { } v && NamedViewActions?.Save(v.Name, CaptureViewSettings()) == false)
            StatusMessage = "Not connected to Rhino.";
    }

    [RelayCommand(CanExecute = nameof(CanRecallNamedView))]
    private void RecallNamedView()
    {
        if (SelectedNamedView is { } v && NamedViewActions?.Recall(v.Name) == false)
            StatusMessage = "Not connected to Rhino.";
    }

    [RelayCommand(CanExecute = nameof(CanRecallNamedView))]
    private void ForgetNamedView()
    {
        if (SelectedNamedView is { } v && NamedViewActions?.Forget(v.Name) == false)
            StatusMessage = "Not connected to Rhino.";
    }

    /// <summary>
    /// Replaces the picker's rows. Keeps the selected view if it still exists; otherwise selects
    /// the view Rhino currently shows, or the first one.
    /// </summary>
    public void SetNamedViews(NamedViewList? list)
    {
        string? keep = SelectedNamedView?.Name;
        string? active = list?.ActiveView;
        // Follow Rhino: when it moves onto a (different) named view, select that one.
        if (active is not null && active != _lastActiveNamedView) keep = active;
        _lastActiveNamedView = active;
        var items = list is null
            ? (IReadOnlyList<NamedViewItem>)[]
            : list.Views.Select(v => new NamedViewItem(v.Name, v.HasSettings, v.Name == active)).ToList();
        NamedViewItems = items;
        SelectedNamedView = items.FirstOrDefault(i => i.Name == keep)
            ?? items.FirstOrDefault(i => i.IsActive)
            ?? items.FirstOrDefault();
        NotifyNamedViewCommands();
    }
    private string? _lastActiveNamedView;

    /// <summary>Selects the view Rhino just switched to, so Save targets it.</summary>
    public void SelectNamedView(string name)
    {
        if (NamedViewItems.FirstOrDefault(i => i.Name == name) is { } item) SelectedNamedView = item;
    }

    /// <summary>
    /// The current mode and its style (surface, AO, toon, outlines, soft edges, background),
    /// preset, lighting, rotation, time, exposure, shadows and advanced render settings.
    /// </summary>
    public ViewSettings CaptureViewSettings() => new()
    {
        Mode = SelectedMode.Id(),
        // A transparent background travels as TransparentBackground, as it always has.
        Style = (CurrentStyle is { Background.Kind: BackgroundKind.Transparent } style
            ? style with { Background = Look.Background.Scene } : CurrentStyle).ToStyleString(SelectedMode),
        PresetId = SelectedPreset.Id,
        Lighting = Lighting.Id,
        RotationDeg = Rotation,
        TimeOfDay = TimeOfDay,
        ExposureEv = ExposureEv,
        Shadows = Shadows,
        // For apps that predate Style: only a transparent background is what they would show.
        TransparentBackground = Background == BackgroundKind.Transparent,
        MaxSamples = CurrentRenderOptions.MaxSamples,
        ResolutionScale = ResolutionScale,
    };

    /// <summary>
    /// Applies saved settings through the normal properties (so the renderer gets the same pushes
    /// as from the UI). Nothing here talks back to Rhino, so applying can never trigger a save.
    /// Unknown or unavailable ids leave that setting as it is and are reported in the result.
    /// </summary>
    public IReadOnlyList<string> ApplyViewSettings(ViewSettings s)
    {
        var skipped = new List<string>();
        var style = RenderStyle.FromStyleString(s.Style, skipped);
        var styleKeys = ViewSettings.SplitStyle(s.Style).Select(p => p.Key).ToHashSet();
        if (ViewModes.TryParse(s.Mode, out var mode)) SelectedMode = mode;
        else if (s.Mode == "Clay")
        {
            // Clay was a mode before 0.1.0. It is now Photo with a clay surface.
            SelectedMode = ViewMode.Photo;
            if (!styleKeys.Contains("surface")) style = style with { Surface = SurfaceKind.Clay };
        }
        else skipped.Add($"mode '{s.Mode}'");
        // Settings saved before backgrounds existed only know the transparent switch.
        if (!styleKeys.Contains("bg") && s.TransparentBackground) style = style with { Background = Look.Background.Transparent };
        // Only a view saved in Resin carries the resin opacity and colour, and only one saved in
        // another mode the clay colour (ToStyleString): a view keeps the current values of the
        // settings its mode does not store.
        if (!styleKeys.Contains("op") && SelectedMode != ViewMode.Resin) style = style with { ResinOpacity = ResinOpacity };
        if (!styleKeys.Contains("rc") && SelectedMode != ViewMode.Resin) style = style with { ResinColor = ResinColor };
        if (!styleKeys.Contains("clay") && SelectedMode == ViewMode.Resin) style = style with { ClayColor = ClayColor };

        if (LightingSources.FirstOrDefault(l => l.Id == s.Lighting) is { } lighting) Lighting = lighting;
        else skipped.Add($"lighting '{s.Lighting}'");

        // A preset change resets time and exposure, so set those after it.
        if (PresetItems.FirstOrDefault(p => p.Preset.Id == s.PresetId) is { } preset) SelectedPresetItem = preset;
        else skipped.Add($"preset '{s.PresetId}'");
        TimeOfDay = Math.Clamp(s.TimeOfDay, MinHour, MaxHour);
        ExposureEv = Math.Clamp(Math.Round(s.ExposureEv, 1), -3, 3);
        double rotation = s.RotationDeg % 360;
        Rotation = Math.Round(rotation < 0 ? rotation + 360 : rotation);

        Shadows = s.Shadows;
        ApplyStyle(style);
        MaxSamples = Math.Min(s.MaxSamples, 65536u);
        ResolutionScale = Math.Clamp(s.ResolutionScale, 0.25, 2);
        return skipped;
    }

    /// <summary>Formats the outcome of an apply for the status line.</summary>
    internal static string DescribeApplied(string viewName, IReadOnlyList<string> skipped) =>
        skipped.Count == 0
            ? string.Format(CultureInfo.InvariantCulture, "Applied the settings of '{0}'.", viewName)
            : string.Format(CultureInfo.InvariantCulture, "Applied the settings of '{0}' except {1} (not available here).", viewName, string.Join(", ", skipped));
}
