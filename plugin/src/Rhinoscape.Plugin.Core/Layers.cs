namespace Rhinoscape.Plugin.Core;

/// <summary>One row of Rhino's layer table, copied out of RhinoCommon.</summary>
public sealed record LayerSource
{
    public Guid Id { get; init; }
    /// <summary>Guid.Empty for top-level layers.</summary>
    public Guid ParentId { get; init; }
    public string FullPath { get; init; } = "";
    /// <summary>The layer's own visibility flag (Layer.IsVisible).</summary>
    public bool Visible { get; init; } = true;
    public bool IsDeleted { get; init; }
    /// <summary>Display colour as sRGB bytes.</summary>
    public byte R { get; init; }
    public byte G { get; init; }
    public byte B { get; init; }
}

public sealed record ResolvedLayer(Guid Id, string FullPath, Rgb LinearColor, bool EffectiveVisible);

public static class LayerResolver
{
    /// <summary>
    /// A layer is effectively visible only if it and every ancestor are visible and not deleted.
    /// Missing parents are treated as roots; parent cycles (corrupt tables) resolve to hidden.
    /// Colours are not inherited in Rhino, so each layer keeps its own (linearised) colour.
    /// </summary>
    public static IReadOnlyList<ResolvedLayer> Resolve(IEnumerable<LayerSource> layers)
    {
        var byId = new Dictionary<Guid, LayerSource>();
        foreach (var l in layers) byId[l.Id] = l;

        var memo = new Dictionary<Guid, bool>();
        var result = new List<ResolvedLayer>(byId.Count);
        foreach (var l in byId.Values)
        {
            bool vis = EffectiveVisible(l.Id, byId, memo, new HashSet<Guid>());
            result.Add(new ResolvedLayer(l.Id, l.FullPath, ColorSpace.FromBytes(l.R, l.G, l.B), vis));
        }
        return result;
    }

    private static bool EffectiveVisible(Guid id, Dictionary<Guid, LayerSource> byId, Dictionary<Guid, bool> memo, HashSet<Guid> visiting)
    {
        if (memo.TryGetValue(id, out var cached)) return cached;
        if (!byId.TryGetValue(id, out var l)) return true; // unknown parent: treat as root
        if (!visiting.Add(id)) return false;               // cycle
        bool v = l.Visible && !l.IsDeleted;
        if (v && l.ParentId != Guid.Empty && l.ParentId != l.Id)
            v = EffectiveVisible(l.ParentId, byId, memo, visiting);
        else if (l.ParentId == l.Id)
            v = false;
        memo[id] = v;
        return v;
    }
}
