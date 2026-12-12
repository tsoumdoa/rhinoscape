using Avalonia.Input;

namespace Rhinoscape.App.Library;

/// <summary>Drag-and-drop payload for library swatches: the material key, in-process only.</summary>
public static class MaterialDragData
{
    public static readonly DataFormat<string> Format = DataFormat.CreateInProcessFormat<string>("rhinoscape-material-key");

    public static IDataTransfer Create(string key)
    {
        var data = new DataTransfer();
        data.Add(DataTransferItem.Create(Format, key));
        return data;
    }

    public static string? Read(DragEventArgs e) =>
        e.DataTransfer is { } d && d.Contains(Format) ? d.TryGetValue(Format) : null;
}
