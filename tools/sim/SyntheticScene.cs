using Rhinoscape.Protocol;

namespace Rhinoscape.Sim;

/// <summary>
/// Synthetic document in metres: a ground plane, boxes on three layers, a 40 x 50 grid of
/// chairs sharing one mesh, a few materials, a perspective camera and a sun. Thread-safe:
/// snapshots (thread pool) and steps (main loop) lock the model.
/// </summary>
internal sealed class SyntheticScene
{
    private const uint LayerSite = 1, LayerBuildings = 2, LayerFurniture = 3;
    private const uint MatConcrete = 1, MatRed = 2, MatOak = 3, MatGlass = 4;
    private const ulong GroundId = 1, FirstBoxId = 100, FirstChairId = 10_000;

    private readonly SceneModel _doc = new();
    private readonly object _lock = new();
    private readonly ulong _cubeMeshId;
    private double _cameraAngle = -2.2;
    /// <summary>Instances of hidden layers: like Rhino's ChangeQueue, they are removed from the scene, not flagged invisible.</summary>
    private readonly Dictionary<ulong, InstanceUpsert> _hidden = new();

    public SyntheticScene()
    {
        _doc.SetLayer(new LayerUpsert { LayerId = LayerSite, FullPath = "Site", Color = new Color3(0.35f, 0.35f, 0.35f) });
        _doc.SetLayer(new LayerUpsert { LayerId = LayerBuildings, FullPath = "Site::Buildings", Color = new Color3(0.8f, 0.15f, 0.1f) });
        _doc.SetLayer(new LayerUpsert { LayerId = LayerFurniture, FullPath = "Interior::Furniture", Color = new Color3(0.1f, 0.3f, 0.8f) });

        _doc.SetMaterial(new MaterialUpsert { MaterialId = MatConcrete, Name = "Concrete", BaseColor = new Color3(0.55f, 0.55f, 0.52f), Roughness = 0.9f });
        _doc.SetMaterial(new MaterialUpsert { MaterialId = MatRed, Name = "Painted red", BaseColor = new Color3(0.6f, 0.08f, 0.05f), Roughness = 0.4f });
        _doc.SetMaterial(new MaterialUpsert { MaterialId = MatOak, Name = "Oak", BaseColor = new Color3(0.45f, 0.3f, 0.15f), Roughness = 0.6f });
        _doc.SetMaterial(new MaterialUpsert { MaterialId = MatGlass, Name = "Glass", BaseColor = new Color3(0.95f, 0.97f, 1f), Roughness = 0.02f, Transmission = 1f, Ior = 1.5f, ThinWalled = true });

        // Ground: 120 m x 120 m quad.
        var ground = Quad(120);
        ulong groundMesh = Add(ground);
        _doc.SetInstance(new InstanceUpsert { InstanceId = GroundId, MeshId = groundMesh, MaterialId = MatConcrete, LayerId = LayerSite, ObjectIndex = 0, CastShadows = false });

        // Boxes: one unit cube mesh, scaled per instance. Spread over the three layers.
        _cubeMeshId = Add(MeshBuilder.Box(0, 0, 0, 1, 1, 1));
        var boxes = new (double X, double Y, double Sx, double Sy, double Sz, uint Layer, uint Mat)[]
        {
            (-20, 5, 8, 12, 9, LayerBuildings, MatRed),
            (-8, 30, 10, 6, 15, LayerBuildings, MatConcrete),
            (45, 10, 6, 6, 24, LayerBuildings, MatGlass),
            (40, 40, 14, 8, 6, LayerBuildings, MatRed),
            (-15, -10, 3, 3, 0.5, LayerSite, MatConcrete),
            (10, -12, 2, 1, 1, LayerFurniture, MatOak),
        };
        for (int i = 0; i < boxes.Length; i++)
        {
            var b = boxes[i];
            _doc.SetInstance(new InstanceUpsert
            {
                InstanceId = FirstBoxId + (ulong)i, MeshId = _cubeMeshId, MaterialId = b.Mat, LayerId = b.Layer, ObjectIndex = (uint)(1 + i),
                Transform = ScaleTranslate(b.Sx, b.Sy, b.Sz, b.X, b.Y, b.Sz / 2),
            });
        }

        // 40 x 50 chairs at 0.8 m pitch: one MeshDefine, 2000 instances.
        ulong chairMesh = Add(MeshBuilder.Chair());
        int n = 0;
        for (int ix = 0; ix < 40; ix++)
        for (int iy = 0; iy < 50; iy++, n++)
        {
            _doc.SetInstance(new InstanceUpsert
            {
                InstanceId = FirstChairId + (ulong)n, MeshId = chairMesh, MaterialId = MatOak, LayerId = LayerFurniture, ObjectIndex = (uint)(100 + n),
                Transform = ScaleTranslate(1, 1, 1, ix * 0.8, iy * 0.8, 0),
            });
        }

        _doc.SetCamera(Camera());
        _doc.SetEnvironment(new EnvironmentMessage
        {
            Kind = EnvironmentKind.SunSky, Strength = 1f, SunDirection = Normalize(0.45, -0.55, 0.7), SunStrength = 3f, SunAngleDeg = 0.53f, GroundShadowCatcher = false,
        });
    }

    /// <summary>Snapshot fill callback for <see cref="SceneServer"/>.</summary>
    public void WriteSnapshot(SceneBatch batch)
    {
        lock (_lock) _doc.WriteTo(batch);
    }

    /// <summary>Advances the document one step and writes the change into the batch (if any). Returns a description.</summary>
    public string Step(int tick, SceneBatch? batch)
    {
        lock (_lock)
        {
            switch (tick % 3)
            {
                case 1:
                {
                    if (!_doc.Instances.TryGetValue(FirstBoxId, out var current) && !_hidden.TryGetValue(FirstBoxId, out current))
                        return "box missing";
                    var box = current.Clone();
                    double x = -20 + 6 * Math.Sin(tick * 0.5);
                    box.Transform = ScaleTranslate(8, 12, 9, x, 5, 4.5);
                    if (_hidden.ContainsKey(box.InstanceId))
                    {
                        _hidden[box.InstanceId] = box; // edited while hidden: no message until shown
                        return $"moved hidden box {box.InstanceId} to x={x:0.00}";
                    }
                    _doc.SetInstance(box);
                    batch?.DefineMesh(_cubeMeshId, _doc.Meshes[_cubeMeshId]);
                    batch?.UpsertInstance(box);
                    return $"moved box {box.InstanceId} to x={x:0.00}";
                }
                case 2:
                {
                    var l = _doc.Layers[LayerBuildings];
                    var nl = new LayerUpsert { LayerId = l.LayerId, FullPath = l.FullPath, Color = l.Color, Visible = !l.Visible };
                    _doc.SetLayer(nl);
                    batch?.UpsertLayer(nl);
                    int n = 0;
                    if (!nl.Visible)
                    {
                        foreach (var inst in _doc.Instances.Values.Where(i => i.LayerId == nl.LayerId).ToList())
                        {
                            _hidden[inst.InstanceId] = inst;
                            _doc.RemoveInstance(inst.InstanceId);
                            batch?.RemoveInstance(inst.InstanceId);
                            n++;
                        }
                    }
                    else
                    {
                        foreach (var inst in _hidden.Values.Where(i => i.LayerId == nl.LayerId).ToList())
                        {
                            _hidden.Remove(inst.InstanceId);
                            _doc.SetInstance(inst);
                            batch?.DefineMesh(inst.MeshId, _doc.Meshes[inst.MeshId]);
                            batch?.UpsertInstance(inst);
                            n++;
                        }
                    }
                    return $"layer '{nl.FullPath}' visible={nl.Visible} ({(nl.Visible ? "re-added" : "removed")} {n} instances)";
                }
                default:
                {
                    _cameraAngle += 0.25;
                    var cam = Camera();
                    _doc.SetCamera(cam);
                    batch?.SetCamera(cam);
                    return $"orbited camera to {cam.Eye}";
                }
            }
        }
    }

    private CameraMessage Camera()
    {
        var target = new Vector3d(16, 20, 0);
        double r = 45;
        return new CameraMessage
        {
            Projection = Projection.Perspective,
            Eye = new Vector3d(target.X + r * Math.Cos(_cameraAngle), target.Y + r * Math.Sin(_cameraAngle), 18),
            Target = target,
            Up = new Vector3d(0, 0, 1),
            FovYDeg = 40,
            NearClip = 0.1,
            FarClip = 1000,
            ViewportName = "Perspective",
            FrustumAspect = 16.0 / 9.0,
        };
    }

    private ulong Add(MeshData mesh)
    {
        ulong id = MeshHasher.Compute(mesh);
        _doc.SetMesh(id, mesh);
        return id;
    }

    private static MeshData Quad(float size)
    {
        float h = size / 2;
        return new MeshData(
            new[] { -h, -h, 0f, h, -h, 0, h, h, 0, -h, h, 0 },
            new uint[] { 0, 1, 2, 0, 2, 3 },
            new[] { 0f, 0, 1, 0, 0, 1, 0, 0, 1, 0, 0, 1 },
            new[] { 0f, 0, size, 0, size, size, 0, size });
    }

    private static double[] ScaleTranslate(double sx, double sy, double sz, double x, double y, double z) =>
        new[] { sx, 0, 0, x, 0, sy, 0, y, 0, 0, sz, z, 0, 0, 0, 1 };

    private static Vector3d Normalize(double x, double y, double z)
    {
        double l = Math.Sqrt(x * x + y * y + z * z);
        return new Vector3d(x / l, y / l, z / l);
    }
}

/// <summary>Builds simple meshes with per-face normals and uvs.</summary>
internal static class MeshBuilder
{
    /// <summary>Axis-aligned box from its centre (cx, cy, cz) and size.</summary>
    public static MeshData Box(float cx, float cy, float cz, float sx, float sy, float sz)
    {
        var b = new Accumulator();
        b.AddBox(cx, cy, cz, sx, sy, sz);
        return b.Build();
    }

    /// <summary>A chair-like mesh, origin at the floor centre: seat, four legs, backrest.</summary>
    public static MeshData Chair()
    {
        var b = new Accumulator();
        const float seatH = 0.45f, seat = 0.44f, t = 0.04f;
        b.AddBox(0, 0, seatH - t / 2, seat, seat, t);
        float o = seat / 2 - t / 2;
        foreach (var (x, y) in new[] { (-o, -o), (o, -o), (o, o), (-o, o) })
            b.AddBox(x, y, (seatH - t) / 2, t, t, seatH - t);
        b.AddBox(0, o, seatH + 0.22f, seat, t, 0.44f);
        return b.Build();
    }

    private sealed class Accumulator
    {
        private readonly List<float> _p = new(), _n = new(), _uv = new();
        private readonly List<uint> _i = new();

        public void AddBox(float cx, float cy, float cz, float sx, float sy, float sz)
        {
            float hx = sx / 2, hy = sy / 2, hz = sz / 2;
            // Each face: normal, then 4 corners counter-clockwise seen from outside.
            Face(1, 0, 0, (hx, -hy, -hz), (hx, hy, -hz), (hx, hy, hz), (hx, -hy, hz));
            Face(-1, 0, 0, (-hx, hy, -hz), (-hx, -hy, -hz), (-hx, -hy, hz), (-hx, hy, hz));
            Face(0, 1, 0, (hx, hy, -hz), (-hx, hy, -hz), (-hx, hy, hz), (hx, hy, hz));
            Face(0, -1, 0, (-hx, -hy, -hz), (hx, -hy, -hz), (hx, -hy, hz), (-hx, -hy, hz));
            Face(0, 0, 1, (-hx, -hy, hz), (hx, -hy, hz), (hx, hy, hz), (-hx, hy, hz));
            Face(0, 0, -1, (-hx, hy, -hz), (hx, hy, -hz), (hx, -hy, -hz), (-hx, -hy, -hz));

            void Face(float nx, float ny, float nz, params (float X, float Y, float Z)[] c)
            {
                uint b = (uint)(_p.Count / 3);
                var uvs = new[] { (0f, 0f), (1f, 0f), (1f, 1f), (0f, 1f) };
                for (int k = 0; k < 4; k++)
                {
                    _p.Add(cx + c[k].X); _p.Add(cy + c[k].Y); _p.Add(cz + c[k].Z);
                    _n.Add(nx); _n.Add(ny); _n.Add(nz);
                    _uv.Add(uvs[k].Item1); _uv.Add(uvs[k].Item2);
                }
                _i.AddRange(new[] { b, b + 1, b + 2, b, b + 2, b + 3 });
            }
        }

        public MeshData Build() => new(_p.ToArray(), _i.ToArray(), _n.ToArray(), _uv.ToArray());
    }
}
