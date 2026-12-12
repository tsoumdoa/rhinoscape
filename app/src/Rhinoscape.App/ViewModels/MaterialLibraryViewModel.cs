using System.Globalization;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rhinoscape.App.Library;
using Rhinoscape.App.Scene;
using Rhinoscape.Protocol;

namespace Rhinoscape.App.ViewModels;

/// <summary>Sends material requests to the live Rhino session (implemented by the protocol link).</summary>
public interface IMaterialAssignSender
{
    /// <summary>The live session, or null when not connected.</summary>
    Guid? Session { get; }
    /// <summary>Sends if <paramref name="request"/>'s session is still live; false otherwise.</summary>
    bool Send(MaterialAssign request);
}

/// <summary>One swatch in the library drawer.</summary>
public sealed class MaterialItem
{
    private readonly string? _swatchPath;
    private Bitmap? _swatch;
    private bool _swatchTried;

    public MaterialItem(LibraryMaterial material, string? libraryRoot)
    {
        Material = material;
        _swatchPath = libraryRoot is null ? null : MaterialCatalog.ResolveFile(libraryRoot, material, material.Swatch);
        var c = material.BaseColor;
        Fallback = new SolidColorBrush(Color.FromRgb(Byte(c.R), Byte(c.G), Byte(c.B)));
    }

    public LibraryMaterial Material { get; }
    public string Key => Material.Key;
    public string Name => Material.Name;
    public string Category => Material.Category;
    public IBrush Fallback { get; }

    public string SizeText => Material.IsTextured
        ? string.Format(CultureInfo.InvariantCulture, "Tile {0} × {1} m{2}", Metres(Material.SizeX), Metres(Material.SizeY), Material.Source.ScaleNote != null ? " (estimated)" : "")
        : "Untextured";

    public string SourceText => Material.Source.Url != null
        ? $"{Material.Source.Title ?? Material.Source.Asset} · {Material.Source.Authors} · {Material.Source.Name} · CC0"
        : "rhinoscape · CC0";

    public string ToolTip => $"{Name}\n{Material.Notes}\n{SizeText}\n{SourceText}";

    /// <summary>The swatch image, loaded on first use from the app's own library folder; null if unavailable.</summary>
    public Bitmap? Swatch
    {
        get
        {
            if (_swatchTried) return _swatch;
            _swatchTried = true;
            try { if (_swatchPath != null && File.Exists(_swatchPath)) _swatch = new Bitmap(_swatchPath); }
            catch (Exception) { _swatch = null; } // the colour fallback shows instead
            return _swatch;
        }
    }

    private static string Metres(double m) => m.ToString(m < 1 ? "0.##" : "0.#", CultureInfo.InvariantCulture);
    private static byte Byte(float v) => (byte)Math.Clamp(Math.Round(v * 255), 0, 255);
    public override string ToString() => Name;
}

/// <summary>
/// The material library drawer (design doc F8). Requests go to the live Rhino session only and
/// one at a time; a reply counts only for the request and session it answers.
/// </summary>
public sealed partial class MaterialLibraryViewModel : ObservableObject
{
    public const string AllCategories = "All";
    public static readonly TimeSpan ReplyTimeout = TimeSpan.FromSeconds(15);

    private readonly MaterialCatalog? _catalog;
    private IMaterialAssignSender? _sender;
    private Guid? _session;
    private uint _nextRequestId;
    private (uint Id, Guid Session, DateTime SentUtc, string Name)? _pending;

    public MaterialLibraryViewModel(LoadedLibrary library)
    {
        _catalog = library.Catalog;
        AllItems = _catalog?.Materials.Select(m => new MaterialItem(m, library.Root)).ToList() ?? new List<MaterialItem>();
        Categories = new[] { AllCategories }.Concat(AllItems.Select(i => i.Category).Distinct()).ToList();
        _items = AllItems;
        _status = library.Error;
    }

    public IReadOnlyList<MaterialItem> AllItems { get; }
    public IReadOnlyList<string> Categories { get; }
    public bool IsAvailable => _catalog != null;
    public Func<DateTime> UtcNow { get; set; } = () => DateTime.UtcNow;

    /// <summary>The camera the core renders with (for viewport drops). Set by the app.</summary>
    public Func<CameraData?>? CameraProvider { get; set; }

    [ObservableProperty] private string _selectedCategory = AllCategories;
    [ObservableProperty] private IReadOnlyList<MaterialItem> _items;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(SelectedDetails), nameof(SelectedSource))]
    [NotifyCanExecuteChangedFor(nameof(ApplyToSelectionCommand), nameof(ApplyToLayerCommand))]
    private MaterialItem? _selectedMaterial;
    [ObservableProperty] private IReadOnlyList<LayerTarget> _layers = [];
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(ApplyToLayerCommand))] private LayerTarget? _selectedLayer;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(SelectionButtonText))]
    [NotifyCanExecuteChangedFor(nameof(ApplyToSelectionCommand))]
    private int _selectionCount;
    [ObservableProperty] private string? _status;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanDrop))]
    [NotifyCanExecuteChangedFor(nameof(ApplyToSelectionCommand), nameof(ApplyToLayerCommand))]
    private bool _isBusy;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanDrop), nameof(Hint))]
    [NotifyCanExecuteChangedFor(nameof(ApplyToSelectionCommand), nameof(ApplyToLayerCommand))]
    private bool _isConnected;

    public string SelectionButtonText => SelectionCount switch
    {
        0 => "Apply to Rhino selection",
        1 => "Apply to 1 selected object",
        var n => $"Apply to {n} selected objects",
    };

    public string SelectedDetails => SelectedMaterial is { } m ? $"{m.Name} · {m.SizeText}" : "Pick a material, or drag one onto the image.";
    public string SelectedSource => SelectedMaterial?.SourceText ?? "";
    public bool CanDrop => IsAvailable && IsConnected && !IsBusy;
    public string Hint => IsConnected
        ? "Drag a swatch onto an object in the image or onto a layer. Rhino writes a PBR material into the model; undo there."
        : "Connect to Rhino (RhinoscapeOpen) to apply materials.";

    partial void OnSelectedCategoryChanged(string value) =>
        Items = value == AllCategories || string.IsNullOrEmpty(value) ? AllItems : AllItems.Where(i => i.Category == value).ToList();

    public IMaterialAssignSender? Sender
    {
        get => _sender;
        set { _sender = value; OnSession(value?.Session); }
    }

    // ------------------------------------------------------------------ link callbacks (UI thread)

    /// <summary>The live session changed (null: disconnected). Pending requests of the old session are void.</summary>
    public void OnSession(Guid? session)
    {
        if (_session == session && IsConnected == (session != null)) return;
        _session = session;
        if (_pending is { } p && p.Session != session)
        {
            _pending = null;
            IsBusy = false;
            Status = "The Rhino session changed before it answered. Check the model and try again.";
        }
        SelectionCount = 0;
        IsConnected = session != null && _catalog != null;
    }

    public void OnSelectionCount(Guid session, uint count)
    {
        if (session == _session) SelectionCount = (int)Math.Min(count, int.MaxValue);
    }

    public void OnResult(Guid session, MaterialAssignResult result)
    {
        if (_pending is not { } p || p.Session != session || p.Id != result.RequestId || session != _session) return;
        _pending = null;
        IsBusy = false;
        Status = string.IsNullOrEmpty(result.Message) ? result.Status.ToString() : result.Message;
    }

    public void SetLayers(IReadOnlyList<LayerTarget> layers)
    {
        var keep = SelectedLayer;
        Layers = layers;
        SelectedLayer = keep is null ? null : layers.FirstOrDefault(l => l.LayerId == keep.LayerId && l.FullPath == keep.FullPath);
    }

    /// <summary>Called about once a second: gives up on a request Rhino never answered.</summary>
    public void Tick()
    {
        if (_pending is { } p && UtcNow() - p.SentUtc > ReplyTimeout)
        {
            _pending = null;
            IsBusy = false;
            Status = "Rhino did not answer. It may be busy; check the model before trying again.";
        }
    }

    // ------------------------------------------------------------------ actions

    private bool CanApplyToSelection() => SelectedMaterial != null && CanDrop;
    private bool CanApplyToLayer() => SelectedMaterial != null && SelectedLayer != null && CanDrop;

    [RelayCommand(CanExecute = nameof(CanApplyToSelection))]
    private void ApplyToSelection()
    {
        if (SelectedMaterial is { } m) Request(m.Key, MaterialTargetKind.Selection);
    }

    [RelayCommand(CanExecute = nameof(CanApplyToLayer))]
    private void ApplyToLayer()
    {
        if (SelectedMaterial is { } m && SelectedLayer is { } l) AssignToLayer(m.Key, l);
    }

    public bool AssignToLayer(string key, LayerTarget layer) =>
        Request(key, MaterialTargetKind.Layer, r => { r.LayerId = layer.LayerId; r.LayerPath = layer.FullPath; });

    public bool AssignByRay(string key, Vec3 origin, Vec3 direction) =>
        Request(key, MaterialTargetKind.Ray, r =>
        {
            r.RayOrigin = new Vector3d(origin.X, origin.Y, origin.Z);
            r.RayDirection = new Vector3d(direction.X, direction.Y, direction.Z);
        });

    /// <summary>A drop on the viewport at (x, y) of a view of the given size showing a frame of the given size.</summary>
    public bool DropOnViewport(string key, double frameWidth, double frameHeight, double viewWidth, double viewHeight, double x, double y)
    {
        var camera = CameraProvider?.Invoke();
        if (camera is null || !ViewportRay.TryCompute(camera, frameWidth, frameHeight, viewWidth, viewHeight, x, y, out var o, out var d))
        {
            Status = "Drop the material onto the rendered image.";
            return false;
        }
        return AssignByRay(key, o, d);
    }

    private bool Request(string key, MaterialTargetKind target, Action<MaterialAssign>? fill = null)
    {
        var item = AllItems.FirstOrDefault(i => i.Key == key);
        if (_catalog is null || item is null) { Status = "That material is not in this library."; return false; }
        if (IsBusy) { Status = "Waiting for Rhino to finish the previous material."; return false; }
        if (_sender is null || _session is not { } session || _sender.Session != session)
        {
            Status = "Not connected to Rhino.";
            return false;
        }
        var request = new MaterialAssign
        {
            RequestId = ++_nextRequestId,
            SessionId = session,
            CatalogDigest = _catalog.Digest,
            MaterialKey = key,
            Target = target,
        };
        fill?.Invoke(request);
        if (!_sender.Send(request))
        {
            Status = "Not connected to Rhino.";
            return false;
        }
        _pending = (request.RequestId, session, UtcNow(), item.Name);
        IsBusy = true;
        Status = $"Applying {item.Name}…";
        return true;
    }
}
