namespace Rhinoscape.App.Scene;

/// <summary>
/// A small built-in test scene so the app is usable without Rhino: a ground
/// plane, massing boxes on coloured layers (all instances of one unit box), a
/// grid of instanced spheres, and whatever camera/environment the caller passes.
/// </summary>
public static class DemoScene
{
    public const ulong GroundMeshId = 1, BoxMeshId = 2, SphereMeshId = 3;

    public const uint LayerGround = 1, LayerMassingA = 2, LayerMassingB = 3, LayerMassingC = 4, LayerObjects = 5;
    public const uint MatGround = 1, MatTerracotta = 2, MatSlate = 3, MatSage = 4, MatMetal = 5, MatPlaster = 6;

    public static int InstanceCount { get; private set; }

    /// <summary>Stages the full scene into <paramref name="sink"/> (does not commit).</summary>
    public static void Build(ISceneSink sink, CameraData camera, EnvironmentData environment)
    {
        sink.Clear();

        sink.UpsertLayer(LayerGround, new LayerData(Rgb.FromSrgb8(200, 200, 196), FullPath: "Ground"));
        sink.UpsertLayer(LayerMassingA, new LayerData(Rgb.FromSrgb8(214, 110, 82), FullPath: "Massing::Retail"));
        sink.UpsertLayer(LayerMassingB, new LayerData(Rgb.FromSrgb8(86, 128, 186), FullPath: "Massing::Office"));
        sink.UpsertLayer(LayerMassingC, new LayerData(Rgb.FromSrgb8(122, 170, 118), FullPath: "Massing::Residential"));
        sink.UpsertLayer(LayerObjects, new LayerData(Rgb.FromSrgb8(232, 196, 92), FullPath: "Objects"));

        sink.UpsertMaterial(MatGround, new MaterialData(Rgb.Gray(0.45f), Roughness: 0.9f, Name: "Ground"));
        sink.UpsertMaterial(MatTerracotta, new MaterialData(Rgb.FromSrgb8(190, 104, 78), Roughness: 0.7f, Name: "Terracotta"));
        sink.UpsertMaterial(MatSlate, new MaterialData(Rgb.FromSrgb8(96, 112, 132), Roughness: 0.45f, Name: "Slate"));
        sink.UpsertMaterial(MatSage, new MaterialData(Rgb.FromSrgb8(150, 168, 136), Roughness: 0.6f, Name: "Sage"));
        sink.UpsertMaterial(MatMetal, new MaterialData(Rgb.FromSrgb8(210, 200, 185), Metallic: 1f, Roughness: 0.3f, Name: "Brushed brass"));
        sink.UpsertMaterial(MatPlaster, new MaterialData(Rgb.Gray(0.75f), Roughness: 0.85f, Name: "Plaster"));

        sink.UpsertMesh(GroundMeshId, MeshFactory.Ground(80));
        sink.UpsertMesh(BoxMeshId, MeshFactory.Box());
        sink.UpsertMesh(SphereMeshId, MeshFactory.Icosphere(2));

        uint objectIndex = 0;
        ulong id = 1;
        int count = 0;
        sink.UpsertInstance(id++, new InstanceData(GroundMeshId, Transforms.Identity(), MatGround, LayerGround, objectIndex++));
        count++;

        // Massing boxes: (sx, sy, sz, x, y, material, layer)
        (double, double, double, double, double, uint, uint)[] boxes =
        [
            (4, 3, 6, -4, 2, MatTerracotta, LayerMassingA),
            (3, 3, 9, 0.5, 4.5, MatSlate, LayerMassingB),
            (5, 2.5, 3, -1, -2, MatSage, LayerMassingC),
            (2, 2, 4.5, -6.5, -2.5, MatPlaster, LayerMassingB),
            (6, 1.2, 1.2, 2, -5.5, MatTerracotta, LayerMassingA),
            (2.5, 4, 2, 5, 6, MatSage, LayerMassingC),
        ];
        id = 100;
        foreach (var (sx, sy, sz, x, y, mat, layer) in boxes)
        {
            sink.UpsertInstance(id++, new InstanceData(BoxMeshId, Transforms.ScaleTranslate(sx, sy, sz, x, y, 0), mat, layer, objectIndex++));
            count++;
        }

        // A grid of one small mesh, instanced (exercises the shared-mesh path).
        id = 1000;
        for (int i = 0; i < 8; i++)
        for (int j = 0; j < 8; j++)
        {
            double s = 0.45 + 0.1 * ((i + j) % 3);
            var t = Transforms.ScaleTranslate(s, s, s, 4.5 + i * 1.1, -3.5 + j * 1.1, 0);
            sink.UpsertInstance(id++, new InstanceData(SphereMeshId, t, (i + j) % 4 == 0 ? MatMetal : MatPlaster, LayerObjects, objectIndex++));
            count++;
        }
        InstanceCount = count;

        sink.SetCamera(camera);
        sink.SetEnvironment(environment);
    }
}
