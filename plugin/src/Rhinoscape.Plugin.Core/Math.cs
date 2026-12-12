namespace Rhinoscape.Plugin.Core;

/// <summary>4x4 row-major matrices as double[16], column-vector convention (p' = M * p).</summary>
public static class Matrix
{
    public static double[] Identity() => new double[] { 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1 };

    public static double[] Translation(Vec3 t) => new double[] { 1, 0, 0, t.X, 0, 1, 0, t.Y, 0, 0, 1, t.Z, 0, 0, 0, 1 };

    /// <summary>
    /// Returns S * m where S is a uniform scale by <paramref name="scale"/> about the origin.
    /// Applied to a model-space transform this converts its output from model units to metres
    /// (rows 0-2, including the translation column, are scaled; the projective row is kept).
    /// </summary>
    public static double[] PreScale(double[] m, double scale)
    {
        if (m is null || m.Length != 16) throw new ArgumentException("Matrix must have 16 elements.", nameof(m));
        var r = (double[])m.Clone();
        for (int i = 0; i < 12; i++) r[i] *= scale;
        return r;
    }

    public static double[] Multiply(double[] a, double[] b)
    {
        var r = new double[16];
        for (int row = 0; row < 4; row++)
            for (int col = 0; col < 4; col++)
            {
                double s = 0;
                for (int k = 0; k < 4; k++) s += a[row * 4 + k] * b[k * 4 + col];
                r[row * 4 + col] = s;
            }
        return r;
    }

    public static Vec3 TransformPoint(double[] m, Vec3 p)
    {
        double x = m[0] * p.X + m[1] * p.Y + m[2] * p.Z + m[3];
        double y = m[4] * p.X + m[5] * p.Y + m[6] * p.Z + m[7];
        double z = m[8] * p.X + m[9] * p.Y + m[10] * p.Z + m[11];
        double w = m[12] * p.X + m[13] * p.Y + m[14] * p.Z + m[15];
        return w != 0 && w != 1 ? new Vec3(x / w, y / w, z / w) : new Vec3(x, y, z);
    }

    public static bool Equal(double[]? a, double[]? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null || a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++)
            if (!a[i].Equals(b[i])) return false;
        return true;
    }
}

/// <summary>Rhino unit systems to metres. Codes are Rhino.UnitSystem enum values.</summary>
public static class Units
{
    /// <summary>
    /// Metres per model unit for a Rhino.UnitSystem value, or null for None, CustomUnits,
    /// Unset and unknown codes (the plugin then asks RhinoCommon, which knows the custom scale).
    /// </summary>
    public static double? MetresPerUnit(int rhinoUnitSystem) => rhinoUnitSystem switch
    {
        1 => 1e-6,            // Microns
        2 => 1e-3,            // Millimeters
        3 => 1e-2,            // Centimeters
        4 => 1.0,             // Meters
        5 => 1e3,             // Kilometers
        6 => 2.54e-8,         // Microinches
        7 => 2.54e-5,         // Mils
        8 => 0.0254,          // Inches
        9 => 0.3048,          // Feet
        10 => 1609.344,       // Miles
        12 => 1e-10,          // Angstroms
        13 => 1e-9,           // Nanometers
        14 => 0.1,            // Decimeters
        15 => 10.0,           // Dekameters
        16 => 100.0,          // Hectometers
        17 => 1e6,            // Megameters
        18 => 1e9,            // Gigameters
        19 => 0.9144,         // Yards
        20 => 0.0254 / 72.0,  // PrinterPoints
        21 => 0.0254 / 6.0,   // PrinterPicas
        22 => 1852.0,         // NauticalMiles
        23 => 1.495978707e11, // AstronomicalUnits
        24 => 9.4607304725808e15, // LightYears
        25 => 3.08567758149137e16, // Parsecs
        _ => null,            // 0 None, 11 CustomUnits, 255 Unset
    };
}

/// <summary>Colour helpers. Rhino colours (layer, legacy and PBR material) are treated as sRGB-encoded.</summary>
public static class ColorSpace
{
    public static float SrgbToLinear(float c)
    {
        if (c <= 0f) return 0f;
        if (c <= 0.04045f) return c / 12.92f;
        return (float)Math.Pow((c + 0.055) / 1.055, 2.4);
    }

    /// <summary>Linearises an sRGB colour given as 0..1 floats. Values above 1 (HDR) use the same curve.</summary>
    public static Rgb SrgbToLinear(Rgb c) => new(SrgbToLinear(c.R), SrgbToLinear(c.G), SrgbToLinear(c.B));

    public static Rgb FromBytes(byte r, byte g, byte b) => SrgbToLinear(new Rgb(r / 255f, g / 255f, b / 255f));
}
