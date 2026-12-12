namespace Rhinoscape.Protocol;

public enum LampKind : uint { Point, Spot, Rectangle, Linear, Directional }

/// <summary>Immutable document lamp. Centre and full edges are in metres. Direction points into the scene.</summary>
public readonly struct DocumentLight
{
    public const int Limit = 4096;
    public readonly LampKind Kind;
    public readonly Color3 Color;
    public readonly Vector3d Location, Direction, U, V;
    public readonly float Power, Angle, Smooth;
    public readonly bool CastShadows;

    public DocumentLight(LampKind kind, Color3 color, Vector3d location, Vector3d direction,
        Vector3d u, Vector3d v, float power, float angle, float smooth, bool castShadows)
    {
        Kind = kind; Color = color; Location = location; Direction = direction; U = u; V = v;
        Power = power; Angle = angle; Smooth = smooth; CastShadows = castShadows;
    }

    internal void Write(PayloadWriter w)
    {
        w.U32((uint)Kind); w.Color(Color); w.Vec(Location); w.Vec(Direction); w.Vec(U); w.Vec(V);
        w.F32(Power); w.F32(Angle); w.F32(Smooth); w.Bool(CastShadows);
    }

    internal static DocumentLight[] ReadAll(PayloadReader r)
    {
        uint n = r.U32();
        if (n > Limit || n > r.Remaining / 125) throw new ProtocolDecodeException("Invalid document light count.");
        if (n == 0) return Array.Empty<DocumentLight>();
        var lights = new DocumentLight[n];
        for (int i = 0; i < n; i++)
        {
            var lamp = new DocumentLight((LampKind)r.U32(), r.Color(), r.Vec(), r.Vec(), r.Vec(), r.Vec(),
                r.F32(), r.F32(), r.F32(), r.Bool());
            if (!lamp.Valid) throw new ProtocolDecodeException("Invalid document light.");
            lights[i] = lamp;
        }
        return lights;
    }

    private static bool Finite(Vector3d v) => Math.Abs(v.X) < 1e15 && Math.Abs(v.Y) < 1e15 && Math.Abs(v.Z) < 1e15;
    public bool Valid => (uint)Kind <= (uint)LampKind.Directional && Finite(Location) && Finite(Direction) && Finite(U)
        && Finite(V) && Power >= 0 && Power < float.PositiveInfinity && Angle >= 0 && Angle <= 3.142
        && Smooth >= 0 && Smooth <= 1 && Color.R >= 0 && Color.R <= 1 && Color.G >= 0 && Color.G <= 1
        && Color.B >= 0 && Color.B <= 1;
}
