using Rhino;
using Rhino.Geometry;
using Rhinoscape.Plugin.Core;
using P = Rhinoscape.Protocol;

namespace Rhinoscape.Plugin;

/// <summary>Read only on Rhino's main thread, at the same cadence as ChangeQueue flushes.</summary>
internal static class DocumentLights
{
    private static P.Vector3d Vector(Vector3d v) => new(v.X, v.Y, v.Z);
    private static float Linear(byte channel)
    {
        double x = channel / 255.0;
        return (float)(x <= .04045 ? x / 12.92 : Math.Pow((x + .055) / 1.055, 2.4));
    }

    public static void Refresh(RhinoDoc doc, SceneStore store)
    {
        var lamps = new List<P.DocumentLight>();
        double scale = store.MetresPerUnit;
        foreach (var obj in doc.Lights)
        {
            if (obj == null || obj.IsDeleted || obj.IsHidden || !obj.Attributes.Visible) continue;
            int layer = obj.Attributes.LayerIndex;
            if (layer >= 0 && layer < doc.Layers.Count && !doc.Layers[layer].IsVisible) continue;
            var l = obj.LightGeometry;
            if (l == null || !l.IsEnabled || l.IsSunLight || l.Intensity <= 0 || !l.Location.IsValid) continue;
            var kind = l.IsPointLight ? P.LampKind.Point : l.IsSpotLight ? P.LampKind.Spot :
                l.IsRectangularLight ? P.LampKind.Rectangle : l.IsLinearLight ? P.LampKind.Linear :
                l.IsDirectionalLight ? P.LampKind.Directional : (P.LampKind?)null;
            if (!kind.HasValue) continue;
            var u = l.IsRectangularLight || l.IsLinearLight ? l.Length * scale : Vector3d.Zero;
            var v = l.IsRectangularLight ? l.Width * scale : Vector3d.Zero;
            var d = l.Direction;
            if (!d.Unitize()) d = -Vector3d.ZAxis;
            var center = (Vector3d)l.Location * scale + (u + v) * .5;
            var c = l.Diffuse;
            // Rhino's unitless slider has no universal energy conversion. Prefer explicit radiant power.
            double power = l.PowerWatts > 0 ? l.PowerWatts : l.IsDirectionalLight ? 3 : 60;
            double angle = l.IsSpotLight ? Math.Max(.001, Math.Min(Math.PI, 2 * l.SpotAngleRadians)) : 0;
            var lamp = new P.DocumentLight(kind.Value, new(Linear(c.R), Linear(c.G), Linear(c.B)),
                Vector(center), Vector(d), Vector(u), Vector(v), (float)(power * l.Intensity),
                (float)angle, l.IsSpotLight ? (float)Math.Min(1, Math.Max(0, 1 - l.HotSpot)) : 0, l.ShadowIntensity > 0);
            if (lamp.Valid) lamps.Add(lamp);
            if (lamps.Count == P.DocumentLight.Limit) break;
        }
        var ground = doc.RenderSettings.GroundPlane;
        uint mode = !ground.Enabled ? 0u : ground.AutoAltitude ? 2u : 1u;
        store.SetLighting(lamps.ToArray(), mode, mode == 1 ? ground.Altitude * scale : 0, mode != 0 && ground.ShadowOnly);
    }
}
