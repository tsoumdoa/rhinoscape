using CommunityToolkit.Mvvm.ComponentModel;

namespace Rhinoscape.App.ViewModels;

// Design doc F8: the curated material library in the right drawer.
public partial class MainViewModel
{
    /// <summary>The library drawer; null when the app has no library (e.g. tests, or no core).</summary>
    [ObservableProperty] private MaterialLibraryViewModel? _materialLibrary;
}
