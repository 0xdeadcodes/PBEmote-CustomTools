using System.IO;
using System.Numerics;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using PBEmoteStudio.Core;
using NumQuat = System.Numerics.Quaternion;

namespace PBEmoteStudio.Rendering;

/// <summary>
/// Hardware-accelerated WPF Viewport3D controller for Point Blank 3.123 Emotes:
///  - Real-time Linear Blend Skinning on actual SWAT_Male.I3S / SWAT_Female.I3S 3D character meshes
///  - Glowing 43-bone / 63-bone 3D Skeleton overlay (bone shafts + joint spheres)
///  - Live 3D Emote Props (textured sunburst electric guitar synced 601 frames) & Concert Stage VFX
///    (glowing floor rings, twin sweeping lime/gold lasers, pulsing orbs, RGB musical notes, star sparkles)
///  - Tactical studio floor grid + XYZ axis gizmo
///  - Smooth Orbit (LMB), Pan (RMB/MMB), Zoom (Wheel) camera in native Z-Up space
/// </summary>
public sealed class EmoteViewportController
{
    private readonly Viewport3D _viewport;
    private readonly PerspectiveCamera _camera;
    private readonly Model3DGroup _sceneGroup = new();
    private readonly Model3DGroup _meshGroup = new();
    private readonly Model3DGroup _skeletonGroup = new();
    private readonly Model3DGroup _gridGroup = new();
    private readonly Model3DGroup _propGroup = new();
    private readonly Model3DGroup _fxGroup = new();

    private CharacterRigData? _rig;
    private readonly List<MeshGeometry3D> _runtimeMeshes = new();
    private MeshGeometry3D? _skeletonShaftMesh;
    private MeshGeometry3D? _skeletonJointMesh;

    // Animated Prop & Concert VFX state
    private sealed class PropFrame
    {
        public float Time;
        public Vector3 Pos;
        public NumQuat Quat;
    }

    private sealed class AnimatedPropData
    {
        public List<PropFrame> Frames { get; } = new();
        public MatrixTransform3D Transform { get; } = new();
        public GeometryModel3D Model { get; set; } = null!;
    }

    private AnimatedPropData? _guitarProp;
    private bool _isGuitarSoloActive;
    private bool _isFemaleRig;

    // Live Concert VFX dynamic handles
    private bool _fxBuilt;
    private I3EffectScene? _loadedEffectScene;
    private readonly List<GeometryModel3D> _effectHeartModels = new();
    private ScaleTransform3D _ringScale = new(1, 1, 1);
    private AxisAngleRotation3D _ringRot = new(new Vector3D(0, 0, 1), 0);
    private AxisAngleRotation3D _laserLeftRot = new(new Vector3D(0, 1, 0), 0);
    private AxisAngleRotation3D _laserRightRot = new(new Vector3D(0, 1, 0), 0);
    private ScaleTransform3D _orbScale = new(1, 1, 1);
    private readonly MeshGeometry3D[] _noteMeshes = new MeshGeometry3D[4];   // Pink, Cyan, Green, Gold
    private readonly MeshGeometry3D[] _sparkMeshes = new MeshGeometry3D[2];  // Cyan, White-Gold

    // Camera spherical coordinates around target (Z-Up: +X Right, +Y Forward, +Z Up)
    private double _yaw = Math.PI * 0.5;   // Facing character front (+Y looking toward origin)
    private double _pitch = 0.18;
    private double _distance = 2.85;
    private Point3D _target = new(0, 0, 0.92);

    private Point _lastMouse;
    private bool _orbiting;
    private bool _panning;

    public bool ShowMesh { get; set; } = true;
    public bool ShowSkeleton { get; set; } = true;
    public bool ShowAll63Bones { get; set; } = false;
    public bool ShowGrid { get; set; } = true;
    public bool XRayMesh { get; set; } = false;
    public bool ShowPropsFx { get; set; } = true;

    private readonly List<DiffuseMaterial> _meshMaterials = new();

    public EmoteViewportController(Viewport3D viewport)
    {
        _viewport = viewport;
        _camera = new PerspectiveCamera
        {
            FieldOfView = 42,
            NearPlaneDistance = 0.05,
            FarPlaneDistance = 100.0,
            UpDirection = new Vector3D(0, 0, 1)
        };
        _viewport.Camera = _camera;

        SetupLights();
        BuildStudioGrid();

        _sceneGroup.Children.Add(_gridGroup);
        _sceneGroup.Children.Add(_meshGroup);
        _sceneGroup.Children.Add(_propGroup);
        _sceneGroup.Children.Add(_fxGroup);
        _sceneGroup.Children.Add(_skeletonGroup);

        _viewport.Children.Clear();
        _viewport.Children.Add(new ModelVisual3D { Content = _sceneGroup });

        UpdateCamera();
    }

    public void AttachInputHandlers(UIElement surface)
    {
        surface.MouseDown += (s, e) =>
        {
            _lastMouse = e.GetPosition(surface);
            if (e.LeftButton == MouseButtonState.Pressed) { _orbiting = true; surface.CaptureMouse(); }
            else if (e.RightButton == MouseButtonState.Pressed || e.MiddleButton == MouseButtonState.Pressed) { _panning = true; surface.CaptureMouse(); }
        };
        surface.MouseUp += (s, e) =>
        {
            if (_orbiting || _panning) { _orbiting = false; _panning = false; surface.ReleaseMouseCapture(); }
        };
        surface.MouseMove += (s, e) =>
        {
            if (!_orbiting && !_panning) return;
            var cur = e.GetPosition(surface);
            double dx = cur.X - _lastMouse.X;
            double dy = cur.Y - _lastMouse.Y;
            _lastMouse = cur;

            if (_orbiting)
            {
                _yaw -= dx * 0.008;
                _pitch = Math.Clamp(_pitch + dy * 0.008, -1.35, 1.35);
            }
            else if (_panning)
            {
                double scale = _distance * 0.0018;
                var forward = new Vector3D(-Math.Cos(_yaw) * Math.Cos(_pitch), -Math.Sin(_yaw) * Math.Cos(_pitch), -Math.Sin(_pitch));
                var right = Vector3D.CrossProduct(forward, new Vector3D(0, 0, 1));
                if (right.LengthSquared > 1e-8) right.Normalize();
                var up = Vector3D.CrossProduct(right, forward);
                if (up.LengthSquared > 1e-8) up.Normalize();
                _target -= right * (dx * scale);
                _target += up * (dy * scale);
            }
            UpdateCamera();
        };
        surface.MouseWheel += (s, e) =>
        {
            double factor = e.Delta > 0 ? 0.90 : 1.11;
            _distance = Math.Clamp(_distance * factor, 0.65, 12.0);
            UpdateCamera();
        };
    }

    public void ResetCamera()
    {
        _yaw = Math.PI * 0.5;
        _pitch = 0.18;
        _distance = 2.85;
        _target = new Point3D(0, 0, 0.92);
        UpdateCamera();
    }

    public void UpdateCamera()
    {
        double cx = _target.X + _distance * Math.Cos(_pitch) * Math.Cos(_yaw);
        double cy = _target.Y + _distance * Math.Cos(_pitch) * Math.Sin(_yaw);
        double cz = _target.Z + _distance * Math.Sin(_pitch);
        _camera.Position = new Point3D(cx, cy, cz);
        _camera.LookDirection = new Vector3D(_target.X - cx, _target.Y - cy, _target.Z - cz);
        _camera.UpDirection = new Vector3D(0, 0, 1);
    }

    private void SetupLights()
    {
        _sceneGroup.Children.Add(new AmbientLight(Color.FromRgb(64, 72, 88)));
        // Key light (warm studio front-right)
        _sceneGroup.Children.Add(new DirectionalLight(Color.FromRgb(235, 240, 250), new Vector3D(-0.55, -0.75, -0.65)));
        // Rim light (cool cyan back-left)
        _sceneGroup.Children.Add(new DirectionalLight(Color.FromRgb(80, 195, 240), new Vector3D(0.70, 0.65, -0.25)));
        // Fill light (subtle bottom bounce)
        _sceneGroup.Children.Add(new DirectionalLight(Color.FromRgb(55, 70, 95), new Vector3D(0.25, -0.30, 0.85)));
    }

    private void BuildStudioGrid()
    {
        _gridGroup.Children.Clear();
        var gridMesh = new MeshGeometry3D();
        const int half = 5;
        const double step = 0.5;
        const double w = 0.004;

        for (int i = -half; i <= half; i++)
        {
            double c = i * step;
            AddQuad(gridMesh, new Point3D(-half * step, c - w, 0), new Point3D(half * step, c - w, 0),
                              new Point3D(half * step, c + w, 0), new Point3D(-half * step, c + w, 0));
            AddQuad(gridMesh, new Point3D(c - w, -half * step, 0), new Point3D(c + w, -half * step, 0),
                              new Point3D(c + w, half * step, 0), new Point3D(c - w, half * step, 0));
        }

        var gridMat = new EmissiveMaterial(new SolidColorBrush(Color.FromArgb(140, 56, 72, 96)));
        _gridGroup.Children.Add(new GeometryModel3D(gridMesh, gridMat) { BackMaterial = gridMat });

        // Origin pedestal disc
        var discMesh = new MeshGeometry3D();
        const int segs = 36;
        const double r = 0.55;
        discMesh.Positions.Add(new Point3D(0, 0, -0.002));
        for (int i = 0; i <= segs; i++)
        {
            double a = i * 2.0 * Math.PI / segs;
            discMesh.Positions.Add(new Point3D(r * Math.Cos(a), r * Math.Sin(a), -0.002));
        }
        for (int i = 1; i <= segs; i++)
        {
            discMesh.TriangleIndices.Add(0);
            discMesh.TriangleIndices.Add(i);
            discMesh.TriangleIndices.Add(i + 1);
        }
        var discMat = new DiffuseMaterial(new SolidColorBrush(Color.FromArgb(120, 24, 34, 48)));
        _gridGroup.Children.Add(new GeometryModel3D(discMesh, discMat) { BackMaterial = discMat });

        // XYZ axis gizmo (X=Red, Y=Green Forward, Z=Blue Up)
        AddAxisBar(_gridGroup, new Point3D(0, 0, 0.003), new Point3D(0.45, 0, 0.003), 0.008, Color.FromRgb(239, 68, 68));
        AddAxisBar(_gridGroup, new Point3D(0, 0, 0.003), new Point3D(0, 0.45, 0.003), 0.008, Color.FromRgb(34, 197, 94));
        AddAxisBar(_gridGroup, new Point3D(0, 0, 0.003), new Point3D(0, 0, 0.45), 0.008, Color.FromRgb(59, 130, 246));
    }

    public void SetActiveEmote(string? emoteName, string gameDir, bool isFemale)
    {
        _isFemaleRig = isFemale;
        string norm = (emoteName ?? "").Replace("_", "").Trim();
        _isGuitarSoloActive = norm.Equals("GuitarSolo", StringComparison.OrdinalIgnoreCase);

        _propGroup.Children.Clear();
        _fxGroup.Children.Clear();

        if (_isGuitarSoloActive)
        {
            EnsureGuitarPropLoaded(gameDir);
            if (_guitarProp != null)
                _propGroup.Children.Add(_guitarProp.Model);

            EnsureGuitarConcertFxBuilt();
            PopulateGuitarConcertFxGroup();
        }

        ApplyVisibility();
    }

    private void EnsureGuitarPropLoaded(string gameDir)
    {
        if (_guitarProp != null) return;

        string workDir = Path.Combine(gameDir, "_work", "emote_guitar_poc");
        string meshJsonPath = Path.Combine(workDir, "Guitar_Solo_Prop_Mesh.json");
        string texPngPath = Path.Combine(workDir, "Guitar_Solo_Prop_D.png");
        if (!File.Exists(meshJsonPath)) return;

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(meshJsonPath));
            var root = doc.RootElement;

            var geo = new MeshGeometry3D();
            var pos = new Point3DCollection();
            var nrm = new Vector3DCollection();
            var uvs = new PointCollection();

            foreach (var v in root.GetProperty("vertices").EnumerateArray())
            {
                pos.Add(new Point3D(v[0].GetDouble(), v[1].GetDouble(), v[2].GetDouble()));
                nrm.Add(new Vector3D(v[3].GetDouble(), v[4].GetDouble(), v[5].GetDouble()));
                uvs.Add(new Point(v[6].GetDouble(), v[7].GetDouble()));
            }
            var idxs = new Int32Collection();
            foreach (var idx in root.GetProperty("indices").EnumerateArray())
                idxs.Add(idx.GetInt32());

            geo.Positions = pos;
            geo.Normals = nrm;
            geo.TextureCoordinates = uvs;
            geo.TriangleIndices = idxs;

            var matGroup = new MaterialGroup();
            if (File.Exists(texPngPath))
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.UriSource = new Uri(texPngPath, UriKind.Absolute);
                bmp.EndInit();
                bmp.Freeze();

                var brush = new ImageBrush(bmp)
                {
                    ViewportUnits = BrushMappingMode.Absolute,
                    TileMode = TileMode.None,
                    Stretch = Stretch.Fill
                };
                matGroup.Children.Add(new DiffuseMaterial(brush));
            }
            else
            {
                matGroup.Children.Add(new DiffuseMaterial(new SolidColorBrush(Color.FromRgb(178, 56, 22))));
            }
            matGroup.Children.Add(new SpecularMaterial(new SolidColorBrush(Color.FromArgb(140, 255, 240, 220)), 42.0));
            matGroup.Children.Add(new EmissiveMaterial(new SolidColorBrush(Color.FromArgb(40, 90, 35, 12))));

            var data = new AnimatedPropData();
            foreach (var fr in root.GetProperty("frames").EnumerateArray())
            {
                var p = fr.GetProperty("pos");
                var q = fr.GetProperty("quat_xyzw");
                data.Frames.Add(new PropFrame
                {
                    Time = (float)fr.GetProperty("t").GetDouble(),
                    Pos = new Vector3((float)p[0].GetDouble(), (float)p[1].GetDouble(), (float)p[2].GetDouble()),
                    Quat = new NumQuat((float)q[0].GetDouble(), (float)q[1].GetDouble(), (float)q[2].GetDouble(), (float)q[3].GetDouble())
                });
            }

            data.Model = new GeometryModel3D(geo, matGroup)
            {
                BackMaterial = matGroup,
                Transform = data.Transform
            };
            _guitarProp = data;
        }
        catch
        {
            _guitarProp = null;
        }
    }

    private readonly List<Model3D> _concertFxModels = new();

    private void EnsureGuitarConcertFxBuilt()
    {
        if (_fxBuilt) return;
        _fxBuilt = true;
        _concertFxModels.Clear();

        // 1. Glowing Dual Floor Rings (cyan-lime outer + warm yellow-green inner)
        var ringTransform = new Transform3DGroup();
        ringTransform.Children.Add(_ringScale);
        ringTransform.Children.Add(new RotateTransform3D(_ringRot));

        var outerRing = BuildAnnulusMesh(0.96, 1.12, 0.018, 48);
        var outerRingMat = new EmissiveMaterial(new SolidColorBrush(Color.FromArgb(185, 90, 255, 195)));
        _concertFxModels.Add(new GeometryModel3D(outerRing, outerRingMat) { BackMaterial = outerRingMat, Transform = ringTransform });

        var innerRing = BuildAnnulusMesh(0.68, 0.78, 0.024, 48);
        var innerRingMat = new EmissiveMaterial(new SolidColorBrush(Color.FromArgb(155, 220, 255, 95)));
        _concertFxModels.Add(new GeometryModel3D(innerRing, innerRingMat) { BackMaterial = innerRingMat, Transform = ringTransform });

        // 2. Left Sweeping Lime-Green Stage Laser Fan
        var leftLaserMesh = BuildLaserFanMesh(new[] { -22.0, -7.0, 9.0 }, 3.1, 0.065);
        var leftLaserMat = new EmissiveMaterial(new SolidColorBrush(Color.FromArgb(105, 105, 255, 80)));
        var leftLaserTf = new Transform3DGroup();
        leftLaserTf.Children.Add(new RotateTransform3D(_laserLeftRot));
        leftLaserTf.Children.Add(new TranslateTransform3D(-0.65, -0.58, 0.04));
        _concertFxModels.Add(new GeometryModel3D(leftLaserMesh, leftLaserMat) { BackMaterial = leftLaserMat, Transform = leftLaserTf });

        // 3. Right Sweeping Golden-Yellow Stage Laser Fan
        var rightLaserMesh = BuildLaserFanMesh(new[] { -9.0, 7.0, 22.0 }, 3.1, 0.065);
        var rightLaserMat = new EmissiveMaterial(new SolidColorBrush(Color.FromArgb(105, 255, 235, 70)));
        var rightLaserTf = new Transform3DGroup();
        rightLaserTf.Children.Add(new RotateTransform3D(_laserRightRot));
        rightLaserTf.Children.Add(new TranslateTransform3D(0.65, -0.58, 0.04));
        _concertFxModels.Add(new GeometryModel3D(rightLaserMesh, rightLaserMat) { BackMaterial = rightLaserMat, Transform = rightLaserTf });

        // 4. 3 Pulsing Golden Stage Floor Orbs
        var orbPos = new Point3DCollection();
        var orbIdx = new Int32Collection();
        AddOctahedron(orbPos, orbIdx, new Point3D(0.76, -0.25, 0.22), 0.13);
        AddOctahedron(orbPos, orbIdx, new Point3D(0.56, -0.52, 0.15), 0.095);
        AddOctahedron(orbPos, orbIdx, new Point3D(-0.70, -0.45, 0.18), 0.11);
        var orbMesh = new MeshGeometry3D { Positions = orbPos, TriangleIndices = orbIdx };
        var orbMat = new EmissiveMaterial(new SolidColorBrush(Color.FromArgb(195, 255, 224, 70)));
        _concertFxModels.Add(new GeometryModel3D(orbMesh, orbMat) { BackMaterial = orbMat, Transform = _orbScale });

        // 5. 4 RGB Musical Note Particle Meshes (Pink, Cyan, Green, Gold)
        Color[] noteColors =
        {
            Color.FromArgb(230, 255,  60, 215),
            Color.FromArgb(230,  70, 200, 255),
            Color.FromArgb(230,  85, 255, 115),
            Color.FromArgb(230, 255, 215,  45)
        };
        for (int i = 0; i < 4; i++)
        {
            _noteMeshes[i] = new MeshGeometry3D();
            var m = new EmissiveMaterial(new SolidColorBrush(noteColors[i]));
            _concertFxModels.Add(new GeometryModel3D(_noteMeshes[i], m) { BackMaterial = m });
        }

        // 6. 2 Twinkling Star Sparkle Meshes (Cyan & White-Gold)
        Color[] sparkColors =
        {
            Color.FromArgb(220, 120, 235, 255),
            Color.FromArgb(220, 255, 245, 175)
        };
        for (int i = 0; i < 2; i++)
        {
            _sparkMeshes[i] = new MeshGeometry3D();
            var m = new EmissiveMaterial(new SolidColorBrush(sparkColors[i]));
            _concertFxModels.Add(new GeometryModel3D(_sparkMeshes[i], m) { BackMaterial = m });
        }
    }

    private void PopulateGuitarConcertFxGroup()
    {
        _fxGroup.Children.Clear();
        foreach (var m in _concertFxModels)
            _fxGroup.Children.Add(m);
    }

    private static MeshGeometry3D BuildAnnulusMesh(double rInner, double rOuter, double z, int segs)
    {
        var mesh = new MeshGeometry3D();
        for (int i = 0; i <= segs; i++)
        {
            double a = i * 2.0 * Math.PI / segs;
            double c = Math.Cos(a), s = Math.Sin(a);
            mesh.Positions.Add(new Point3D(rInner * c, rInner * s, z));
            mesh.Positions.Add(new Point3D(rOuter * c, rOuter * s, z));
        }
        for (int i = 0; i < segs; i++)
        {
            int b = i * 2;
            mesh.TriangleIndices.Add(b); mesh.TriangleIndices.Add(b + 1); mesh.TriangleIndices.Add(b + 3);
            mesh.TriangleIndices.Add(b); mesh.TriangleIndices.Add(b + 3); mesh.TriangleIndices.Add(b + 2);
        }
        return mesh;
    }

    private static MeshGeometry3D BuildLaserFanMesh(double[] anglesDeg, double len, double halfW)
    {
        var mesh = new MeshGeometry3D();
        foreach (double ang in anglesDeg)
        {
            double rad = ang * Math.PI / 180.0;
            double dx = Math.Sin(rad) * len;
            double dz = Math.Cos(rad) * len;
            // Crossed volumetric ribbons
            AddQuad(mesh,
                new Point3D(-halfW * 0.4, 0, 0), new Point3D(halfW * 0.4, 0, 0),
                new Point3D(dx + halfW * 1.5, 0, dz), new Point3D(dx - halfW * 1.5, 0, dz));
            AddQuad(mesh,
                new Point3D(0, -halfW * 0.4, 0), new Point3D(0, halfW * 0.4, 0),
                new Point3D(dx, halfW * 1.5, dz), new Point3D(dx, -halfW * 1.5, dz));
        }
        return mesh;
    }

    private void UpdateGuitarPropAndFx(float timeSec)
    {
        if (!_isGuitarSoloActive || !ShowPropsFx) return;

        // 1. Update 601-frame Sunburst Guitar transform
        if (_guitarProp != null && _guitarProp.Frames.Count > 0)
        {
            float fIdx = timeSec * 30f;
            int i0 = Math.Clamp((int)MathF.Floor(fIdx), 0, _guitarProp.Frames.Count - 1);
            int i1 = Math.Clamp(i0 + 1, 0, _guitarProp.Frames.Count - 1);
            float alpha = Math.Clamp(fIdx - i0, 0f, 1f);

            var a = _guitarProp.Frames[i0];
            var b = _guitarProp.Frames[i1];
            Vector3 pos = Vector3.Lerp(a.Pos, b.Pos, alpha);
            NumQuat q = NumQuat.Slerp(a.Quat, b.Quat, alpha);

            if (_isFemaleRig)
                pos.Z += (0.9904f - 0.9447f); // Match Female Root Z retarget offset

            Matrix4x4 m = I3SkeletonAndMeshLoader.BuildRowMajorFromQuatAndTrans(q, pos);
            _guitarProp.Transform.Matrix = new Matrix3D(
                m.M11, m.M12, m.M13, m.M14,
                m.M21, m.M22, m.M23, m.M24,
                m.M31, m.M32, m.M33, m.M34,
                m.M41, m.M42, m.M43, m.M44);
        }

        // 2. Update Concert Stage Lights & Floating RGB Musical Notes + Sparkles
        if (!_fxBuilt) return;

        double t = timeSec;
        double beatWave = Math.Sin(t * 2.0 * Math.PI * (136.0 / 60.0));
        double ringPulse = 0.96 + 0.06 * beatWave;
        _ringScale.ScaleX = ringPulse;
        _ringScale.ScaleY = ringPulse;
        _ringRot.Angle = (t * 36.0) % 360.0;

        _laserLeftRot.Angle = 14.0 * Math.Sin(t * 1.55);
        _laserRightRot.Angle = -14.0 * Math.Sin(t * 1.55 + 0.9);

        double orbPulse = 0.90 + 0.16 * (0.5 + 0.5 * beatWave);
        _orbScale.ScaleX = orbPulse;
        _orbScale.ScaleY = orbPulse;
        _orbScale.ScaleZ = orbPulse;

        // Floating RGB Musical Notes (5 particles per color = 20 live animated notes!)
        for (int c = 0; c < 4; c++)
        {
            var pos = new Point3DCollection();
            var idx = new Int32Collection();
            double baseAngle = c * (Math.PI * 0.5) + 0.35;
            for (int p = 0; p < 5; p++)
            {
                double period = 2.4;
                double phase = (t + p * (period / 5.0) + c * 0.37) % period;
                double u = phase / period; // 0..1 lifetime
                double scale = Math.Sin(u * Math.PI);
                if (scale < 0.08) continue;

                double ang = baseAngle + p * 1.15 + u * 1.45;
                double rad = 0.52 + 0.28 * Math.Sin(p * 2.3 + c) + 0.16 * u;
                double x = Math.Cos(ang) * rad;
                double y = Math.Sin(ang) * rad;
                double z = 0.55 + u * 1.38 + 0.06 * Math.Sin(u * 9.0 + p);

                AddMusicalNoteShape(pos, idx, new Point3D(x, y, z), 0.068 * scale, ang);
            }
            _noteMeshes[c].Positions = pos;
            _noteMeshes[c].TriangleIndices = idx;
        }

        // Twinkling 4-Point Star Sparkles (7 per color = 14 live stars!)
        for (int c = 0; c < 2; c++)
        {
            var pos = new Point3DCollection();
            var idx = new Int32Collection();
            for (int p = 0; p < 7; p++)
            {
                double period = 1.6 + 0.2 * c;
                double phase = (t + p * (period / 7.0) + c * 0.45) % period;
                double u = phase / period;
                double twinkle = Math.Sin(u * Math.PI) * (0.55 + 0.45 * Math.Abs(Math.Sin(u * Math.PI * 3.0)));
                if (twinkle < 0.10) continue;

                double ang = p * 2.13 + c * 1.7 + t * 0.35;
                double rad = 0.45 + ((p * 37 + c * 19) % 10) * 0.065;
                double x = Math.Cos(ang) * rad;
                double y = Math.Sin(ang) * rad;
                double z = 0.30 + ((p * 29 + c * 13) % 11) * 0.145 + u * 0.22;

                AddStarSparkle(pos, idx, new Point3D(x, y, z), 0.055 * twinkle);
            }
            _sparkMeshes[c].Positions = pos;
            _sparkMeshes[c].TriangleIndices = idx;
        }
    }

    private static void AddMusicalNoteShape(Point3DCollection pos, Int32Collection idx, Point3D center, double s, double yawRad)
    {
        // Stylized 3D eighth-note: diamond note-head + tall vertical stem + flag facing outward
        double ca = Math.Cos(yawRad + Math.PI * 0.5);
        double sa = Math.Sin(yawRad + Math.PI * 0.5);
        var right = new Vector3D(ca, sa, 0);
        var up = new Vector3D(0, 0, 1);

        // Note head (octahedron)
        AddOctahedron(pos, idx, center, s * 0.52);

        // Vertical stem + flag quad
        Point3D stemBot = center + right * (s * 0.36);
        Point3D stemTop = stemBot + up * (s * 1.75);
        AddBonePrism(pos, idx, stemBot, stemTop, s * 0.12);

        Point3D flagEnd = stemTop + right * (s * 0.78) - up * (s * 0.45);
        AddBonePrism(pos, idx, stemTop, flagEnd, s * 0.14);
    }

    private static void AddStarSparkle(Point3DCollection pos, Int32Collection idx, Point3D c, double r)
    {
        // 3 crossed needles forming a crisp glowing 3D 6-point sparkle
        double t = r * 0.22;
        AddBonePrism(pos, idx, new Point3D(c.X, c.Y, c.Z - r), new Point3D(c.X, c.Y, c.Z + r), t);
        AddBonePrism(pos, idx, new Point3D(c.X - r * 0.85, c.Y, c.Z), new Point3D(c.X + r * 0.85, c.Y, c.Z), t);
        AddBonePrism(pos, idx, new Point3D(c.X, c.Y - r * 0.85, c.Z), new Point3D(c.X, c.Y + r * 0.85, c.Z), t);
    }

    public void SetRig(CharacterRigData rig)
    {
        _rig = rig;
        _isFemaleRig = rig.Name.Contains("Female", StringComparison.OrdinalIgnoreCase);
        _meshGroup.Children.Clear();
        _runtimeMeshes.Clear();
        _meshMaterials.Clear();

        Color[] palette =
        {
            Color.FromRgb(94, 118, 146),
            Color.FromRgb(74, 92, 116),
            Color.FromRgb(118, 138, 162),
            Color.FromRgb(84, 104, 128),
            Color.FromRgb(186, 152, 128),
            Color.FromRgb(64, 78, 98),
            Color.FromRgb(102, 124, 148)
        };

        for (int m = 0; m < rig.SubMeshes.Count; m++)
        {
            var sm = rig.SubMeshes[m];
            var geo = new MeshGeometry3D();
            var pts = new Point3DCollection(sm.BindPositions.Length);
            var nrms = new Vector3DCollection(sm.BindNormals.Length);
            for (int i = 0; i < sm.BindPositions.Length; i++)
            {
                var p = sm.BindPositions[i];
                var n = sm.BindNormals[i];
                pts.Add(new Point3D(p.X, p.Y, p.Z));
                nrms.Add(new Vector3D(n.X, n.Y, n.Z));
            }
            var idxs = new Int32Collection(sm.TriangleIndices);
            geo.Positions = pts;
            geo.Normals = nrms;
            geo.TriangleIndices = idxs;

            double avgZ = sm.BindPositions.Length > 0 ? sm.BindPositions.Average(v => v.Z) : 0;
            Color col = avgZ > 1.52 ? Color.FromRgb(185, 165, 148) : palette[m % palette.Length];

            var matGroup = new MaterialGroup();
            var diff = new DiffuseMaterial(new SolidColorBrush(col));
            matGroup.Children.Add(diff);
            matGroup.Children.Add(new SpecularMaterial(new SolidColorBrush(Color.FromArgb(90, 210, 230, 255)), 28.0));

            _meshMaterials.Add(diff);
            _runtimeMeshes.Add(geo);
            _meshGroup.Children.Add(new GeometryModel3D(geo, matGroup) { BackMaterial = matGroup });
        }

        _skeletonGroup.Children.Clear();
        _skeletonShaftMesh = new MeshGeometry3D();
        _skeletonJointMesh = new MeshGeometry3D();

        var shaftMat = new MaterialGroup();
        shaftMat.Children.Add(new DiffuseMaterial(new SolidColorBrush(Color.FromRgb(56, 189, 248))));
        shaftMat.Children.Add(new EmissiveMaterial(new SolidColorBrush(Color.FromRgb(22, 118, 168))));

        var jointMat = new MaterialGroup();
        jointMat.Children.Add(new DiffuseMaterial(new SolidColorBrush(Color.FromRgb(52, 211, 153))));
        jointMat.Children.Add(new EmissiveMaterial(new SolidColorBrush(Color.FromRgb(16, 140, 100))));

        _skeletonGroup.Children.Add(new GeometryModel3D(_skeletonShaftMesh, shaftMat) { BackMaterial = shaftMat });
        _skeletonGroup.Children.Add(new GeometryModel3D(_skeletonJointMesh, jointMat) { BackMaterial = jointMat });

        ApplyVisibility();
        UpdatePose(null, null, 0f);
    }

    public void ApplyVisibility()
    {
        _sceneGroup.Children.Remove(_gridGroup);
        _sceneGroup.Children.Remove(_meshGroup);
        _sceneGroup.Children.Remove(_propGroup);
        _sceneGroup.Children.Remove(_fxGroup);
        _sceneGroup.Children.Remove(_skeletonGroup);

        if (ShowGrid) _sceneGroup.Children.Add(_gridGroup);
        if (ShowMesh) _sceneGroup.Children.Add(_meshGroup);
        if (ShowPropsFx && _isGuitarSoloActive)
            _sceneGroup.Children.Add(_propGroup);
        if (ShowPropsFx && (_isGuitarSoloActive || _effectInstances.Count > 0))
            _sceneGroup.Children.Add(_fxGroup);
        if (ShowSkeleton) _sceneGroup.Children.Add(_skeletonGroup);

        byte alpha = XRayMesh ? (byte)85 : (byte)255;
        foreach (var dm in _meshMaterials)
        {
            if (dm.Brush is SolidColorBrush scb)
            {
                var c = scb.Color;
                dm.Brush = new SolidColorBrush(Color.FromArgb(alpha, c.R, c.G, c.B));
            }
        }
    }

    public Matrix4x4[]? UpdatePose(Apf3File? apf, Apf3Animation? anim, float timeSec)
    {
        if (_rig == null) return null;

        Matrix4x4[] world = I3SkeletonAndMeshLoader.EvaluateWorldPose(_rig, apf, anim, timeSec);

        // 1. Update skinned 3D character mesh via Linear Blend Skinning
        if (ShowMesh && _runtimeMeshes.Count == _rig.SubMeshes.Count)
        {
            var skin = new Matrix4x4[_rig.Bones.Count];
            for (int b = 0; b < _rig.Bones.Count; b++)
                skin[b] = _rig.Bones[b].InvBindMatrix * world[b];

            for (int m = 0; m < _rig.SubMeshes.Count; m++)
            {
                var sm = _rig.SubMeshes[m];
                var geo = _runtimeMeshes[m];
                int n = sm.BindPositions.Length;
                var newPts = new Point3DCollection(n);
                var newNrm = new Vector3DCollection(n);

                for (int i = 0; i < n; i++)
                {
                    Vector3 bp = sm.BindPositions[i];
                    Vector3 bn = sm.BindNormals[i];

                    float w0 = sm.Weight0[i], w1 = sm.Weight1[i], w2 = sm.Weight2[i];
                    Matrix4x4 m0 = skin[sm.BoneIdx0[i]];
                    Vector3 p = Vector3.Transform(bp, m0) * w0;
                    Vector3 rn = Vector3.TransformNormal(bn, m0) * w0;

                    if (w1 > 1e-5f)
                    {
                        Matrix4x4 m1 = skin[sm.BoneIdx1[i]];
                        p += Vector3.Transform(bp, m1) * w1;
                        rn += Vector3.TransformNormal(bn, m1) * w1;
                    }
                    if (w2 > 1e-5f)
                    {
                        Matrix4x4 m2 = skin[sm.BoneIdx2[i]];
                        p += Vector3.Transform(bp, m2) * w2;
                        rn += Vector3.TransformNormal(bn, m2) * w2;
                    }

                    newPts.Add(new Point3D(p.X, p.Y, p.Z));
                    newNrm.Add(new Vector3D(rn.X, rn.Y, rn.Z));
                }
                geo.Positions = newPts;
                geo.Normals = newNrm;
            }
        }

        // 2. Update 3D Skeleton overlay
        if (ShowSkeleton && _skeletonShaftMesh != null && _skeletonJointMesh != null)
        {
            var sPos = new Point3DCollection();
            var sIdx = new Int32Collection();
            var jPos = new Point3DCollection();
            var jIdx = new Int32Collection();

            for (int i = 0; i < _rig.Bones.Count; i++)
            {
                var b = _rig.Bones[i];
                if (!ShowAll63Bones && !b.UsedByEmote) continue;

                var p = new Point3D(world[i].M41, world[i].M42, world[i].M43);
                double jr = b.Name.Contains("Thumb") || b.Name.Contains("Index") || b.Name.Contains("Middle") || b.Name.Contains("Ring") || b.Name.Contains("Little")
                    ? 0.008 : 0.017;
                AddOctahedron(jPos, jIdx, p, jr);

                if (b.Parent >= 0 && b.Name != "Pivot")
                {
                    var pp = new Point3D(world[b.Parent].M41, world[b.Parent].M42, world[b.Parent].M43);
                    double radius = jr * 0.65;
                    AddBonePrism(sPos, sIdx, pp, p, radius);
                }
            }

            _skeletonShaftMesh.Positions = sPos;
            _skeletonShaftMesh.TriangleIndices = sIdx;
            _skeletonJointMesh.Positions = jPos;
            _skeletonJointMesh.TriangleIndices = jIdx;
        }

        // 3. Update animated 3D Prop (Sunburst Guitar) & Concert Stage VFX
        UpdateGuitarPropAndFx(timeSec);
        UpdateLoadedEffectHearts(timeSec);

        return world;
    }

    private sealed class EffectParticleInstance
    {
        public I3EffectEmitter Emitter = null!;
        public GeometryModel3D Model = null!;
        public Vector3 OffsetLocal;
        public float SpawnDelay;
        public float PhaseSeed;
        public bool IsArrow;
        public bool IsRingMember;
        public double RingAngle;
    }

    private readonly List<EffectParticleInstance> _effectInstances = new();

    public void SetLoadedEffectScene(I3EffectScene? scene)
    {
        _loadedEffectScene = scene;
        foreach (var m in _effectHeartModels)
            _fxGroup.Children.Remove(m);
        _effectHeartModels.Clear();
        _effectInstances.Clear();

        if (scene == null || !scene.HasValidSgi1Header)
            return;

        var heartMesh = BuildHeartMesh3D(0.16);
        var starMesh  = BuildStarMesh3D(0.12);
        var arrowMesh = BuildArrowMesh3D(0.32);

        var rng = new Random(20261229);
        foreach (var em in scene.Emitters)
        {
            string tex = (em.TexturePath ?? "").ToLowerInvariant();
            bool isArrow = tex.Contains("arrow");
            bool isStar  = tex.Contains("star") || tex.Contains("flare") || tex.Contains("spark");
            bool isRing  = tex.Contains("heartsaround") || em.Name.Contains("Ring", StringComparison.OrdinalIgnoreCase);

            var baseMesh = isArrow ? arrowMesh : (isStar ? starMesh : heartMesh);
            var color = Color.FromArgb(245, em.ColorR, em.ColorG, em.ColorB);
            var grp = new MaterialGroup();
            grp.Children.Add(new DiffuseMaterial(new SolidColorBrush(color)));
            grp.Children.Add(new EmissiveMaterial(new SolidColorBrush(Color.FromArgb(165, em.ColorR, em.ColorG, em.ColorB))));

            int count = isRing ? Math.Max(6, (int)em.MaxCount) : (int)Math.Clamp(em.MaxCount, 1u, 6u);
            for (int k = 0; k < count; k++)
            {
                double ox = (rng.NextDouble() * 2.0 - 1.0) * Math.Max(0.03, em.EmitVol.X);
                double oy = (rng.NextDouble() * 2.0 - 1.0) * Math.Max(0.03, em.EmitVol.Z);
                double oz = (rng.NextDouble() * 2.0 - 1.0) * Math.Max(0.02, em.EmitVol.Y);
                double ang = (2.0 * Math.PI * k) / Math.Max(1, count);
                if (isRing)
                {
                    ox = Math.Cos(ang) * Math.Max(0.55, em.EmitVol.X);
                    oy = Math.Sin(ang) * Math.Max(0.55, em.EmitVol.Z);
                    oz = (k % 2 == 0 ? 0.05 : -0.05);
                }
                float delay = em.EmitInterval > 0.01f
                    ? k * Math.Min(em.EmitInterval, 0.22f)
                    : (isRing ? 0f : k * 0.04f);

                var model = new GeometryModel3D(baseMesh, grp)
                {
                    BackMaterial = grp,
                    Transform = new ScaleTransform3D(0, 0, 0)
                };
                _fxGroup.Children.Add(model);
                _effectHeartModels.Add(model);
                _effectInstances.Add(new EffectParticleInstance
                {
                    Emitter = em,
                    Model = model,
                    OffsetLocal = new Vector3((float)ox, (float)oy, (float)oz),
                    SpawnDelay = delay,
                    PhaseSeed = (float)(rng.NextDouble() * Math.PI * 2.0),
                    IsArrow = isArrow,
                    IsRingMember = isRing,
                    RingAngle = ang
                });
            }
        }
        ApplyVisibility();
    }

    private void UpdateLoadedEffectHearts(float timeSec)
    {
        if (_loadedEffectScene == null || _effectInstances.Count == 0)
            return;

        foreach (var inst in _effectInstances)
        {
            if (!ShowPropsFx)
            {
                inst.Model.Transform = new ScaleTransform3D(0, 0, 0);
                continue;
            }

            var em = inst.Emitter;
            float t0 = em.StartTime + inst.SpawnDelay;
            float life = Math.Max(0.35f, em.Life);
            float tEnd = t0 + life;
            if (timeSec < t0 || timeSec > tEnd)
            {
                inst.Model.Transform = new ScaleTransform3D(0, 0, 0);
                continue;
            }

            float u = Math.Clamp((timeSec - t0) / life, 0f, 1f);
            float scPeak = em.ScaleCurve.Length > 0 ? em.ScaleCurve.Max() : 2.0f;
            int si = Math.Min(em.ScaleCurve.Length - 1, (int)(u * Math.Max(0, em.ScaleCurve.Length - 1)));
            float scVal = em.ScaleCurve.Length > 0 ? em.ScaleCurve[si] : 2.0f;
            double worldScale = Math.Max(0.05, (scVal * Math.Max(0.08f, em.BaseSize)) / 0.16);
            if (inst.IsArrow) worldScale *= 0.80;
            else worldScale = Math.Clamp(worldScale * 0.42, 0.25, 2.20);

            // Fade shrink cleanly at birth & death
            double env = Math.Sin(u * Math.PI);
            double scale = worldScale * (0.35 + 0.75 * Math.Min(1.0, env * 1.45));

            // PB Y-Up -> Viewport Z-Up (X right, Y forward, Z up)
            double bx = em.EmitPosPbYUp.X + inst.OffsetLocal.X;
            double by = em.EmitPosPbYUp.Z + inst.OffsetLocal.Y;
            double bz = em.EmitPosPbYUp.Y + inst.OffsetLocal.Z;

            if (inst.IsArrow)
            {
                bx += u * 0.55;
                by += u * 0.30;
                bz += u * 0.18;
            }
            else if (inst.IsRingMember)
            {
                double spinAng = inst.RingAngle + u * 1.2;
                bx = em.EmitPosPbYUp.X + Math.Cos(spinAng) * Math.Max(0.55, em.EmitVol.X);
                by = em.EmitPosPbYUp.Z + Math.Sin(spinAng) * Math.Max(0.55, em.EmitVol.Z);
                bz += u * 0.28;
            }
            else
            {
                bx += Math.Sin(u * Math.PI * 2.0 + inst.PhaseSeed) * 0.05;
                bz += u * Math.Max(0.22, em.VelMag * life * 0.85);
            }

            var tg = new Transform3DGroup();
            tg.Children.Add(new ScaleTransform3D(scale, scale, scale));
            if (inst.IsArrow)
                tg.Children.Add(new RotateTransform3D(new AxisAngleRotation3D(new Vector3D(0, 0, 1), 28.0)));
            else
                tg.Children.Add(new RotateTransform3D(new AxisAngleRotation3D(new Vector3D(0, 0, 1), Math.Sin(u * Math.PI * 2.0 + inst.PhaseSeed) * 18.0)));
            tg.Children.Add(new TranslateTransform3D(bx, by, bz));
            inst.Model.Transform = tg;
        }
    }

    private static MeshGeometry3D BuildStarMesh3D(double size)
    {
        var pos = new Point3DCollection();
        var idx = new Int32Collection();
        int spikes = 8;
        Point3D cF = new(0, 0.03 * size, 0);
        Point3D cB = new(0, -0.03 * size, 0);
        pos.Add(cF); pos.Add(cB);
        for (int i = 0; i < spikes; i++)
        {
            double a = 2.0 * Math.PI * i / spikes;
            double r = (i % 2 == 0) ? size : size * 0.34;
            pos.Add(new Point3D(Math.Cos(a) * r, 0, Math.Sin(a) * r));
        }
        for (int i = 0; i < spikes; i++)
        {
            int a = 2 + i;
            int b = 2 + ((i + 1) % spikes);
            idx.Add(0); idx.Add(a); idx.Add(b);
            idx.Add(1); idx.Add(b); idx.Add(a);
        }
        return new MeshGeometry3D { Positions = pos, TriangleIndices = idx };
    }

    private static MeshGeometry3D BuildArrowMesh3D(double len)
    {
        var pos = new Point3DCollection();
        var idx = new Int32Collection();
        // Shaft pointing along +X
        AddBonePrism(pos, idx, new Point3D(-len * 0.5, 0, 0), new Point3D(len * 0.35, 0, 0), len * 0.045);
        // Arrowhead
        AddBonePrism(pos, idx, new Point3D(len * 0.28, 0, 0), new Point3D(len * 0.58, 0, 0), len * 0.14);
        // Fletching tail
        AddBonePrism(pos, idx, new Point3D(-len * 0.58, 0, 0), new Point3D(-len * 0.34, 0, 0), len * 0.10);
        return new MeshGeometry3D { Positions = pos, TriangleIndices = idx };
    }

    private static MeshGeometry3D BuildHeartMesh3D(double size)
    {
        var pos = new Point3DCollection();
        var idx = new Int32Collection();
        int segs = 24;
        var pts = new List<Point3D>(segs);
        for (int i = 0; i < segs; i++)
        {
            double t = 2.0 * Math.PI * i / segs;
            double hx = 16.0 * Math.Pow(Math.Sin(t), 3) / 16.0;
            double hz = (13.0 * Math.Cos(t) - 5.0 * Math.Cos(2 * t) - 2.0 * Math.Cos(3 * t) - Math.Cos(4 * t)) / 16.0;
            pts.Add(new Point3D(hx * size, 0, hz * size));
        }

        Point3D frontC = new(0, 0.025 * size, 0.1 * size);
        Point3D backC  = new(0, -0.025 * size, 0.1 * size);
        int fi = pos.Count; pos.Add(frontC);
        int bi = pos.Count; pos.Add(backC);
        int pStart = pos.Count;
        foreach (var p in pts) pos.Add(p);

        for (int i = 0; i < segs; i++)
        {
            int a = pStart + i;
            int b = pStart + ((i + 1) % segs);
            idx.Add(fi); idx.Add(a); idx.Add(b);
            idx.Add(bi); idx.Add(b); idx.Add(a);
        }

        return new MeshGeometry3D { Positions = pos, TriangleIndices = idx };
    }

    private static void AddQuad(MeshGeometry3D m, Point3D a, Point3D b, Point3D c, Point3D d)
    {
        int i0 = m.Positions.Count;
        m.Positions.Add(a); m.Positions.Add(b); m.Positions.Add(c); m.Positions.Add(d);
        m.TriangleIndices.Add(i0); m.TriangleIndices.Add(i0 + 1); m.TriangleIndices.Add(i0 + 2);
        m.TriangleIndices.Add(i0); m.TriangleIndices.Add(i0 + 2); m.TriangleIndices.Add(i0 + 3);
    }

    private static void AddAxisBar(Model3DGroup group, Point3D a, Point3D b, double r, Color color)
    {
        var pos = new Point3DCollection();
        var idx = new Int32Collection();
        AddBonePrism(pos, idx, a, b, r);
        var mesh = new MeshGeometry3D { Positions = pos, TriangleIndices = idx };
        var mat = new EmissiveMaterial(new SolidColorBrush(color));
        group.Children.Add(new GeometryModel3D(mesh, mat) { BackMaterial = mat });
    }

    private static void AddOctahedron(Point3DCollection pos, Int32Collection idx, Point3D c, double r)
    {
        int b = pos.Count;
        pos.Add(new Point3D(c.X, c.Y, c.Z + r));
        pos.Add(new Point3D(c.X + r, c.Y, c.Z));
        pos.Add(new Point3D(c.X, c.Y + r, c.Z));
        pos.Add(new Point3D(c.X - r, c.Y, c.Z));
        pos.Add(new Point3D(c.X, c.Y - r, c.Z));
        pos.Add(new Point3D(c.X, c.Y, c.Z - r));

        int[] tris =
        {
            0,1,2, 0,2,3, 0,3,4, 0,4,1,
            5,2,1, 5,3,2, 5,4,3, 5,1,4
        };
        foreach (int t in tris) idx.Add(b + t);
    }

    private static void AddBonePrism(Point3DCollection pos, Int32Collection idx, Point3D a, Point3D b, double r)
    {
        var dir = b - a;
        double len = dir.Length;
        if (len < 0.004) return;
        dir /= len;

        var refAxis = Math.Abs(dir.Z) < 0.9 ? new Vector3D(0, 0, 1) : new Vector3D(1, 0, 0);
        var u = Vector3D.CrossProduct(dir, refAxis); u.Normalize();
        var v = Vector3D.CrossProduct(dir, u); v.Normalize();

        var mid = a + dir * (len * 0.22);
        int baseIdx = pos.Count;
        pos.Add(a);
        pos.Add(mid + u * r);
        pos.Add(mid + v * r);
        pos.Add(mid - u * r);
        pos.Add(mid - v * r);
        pos.Add(b);

        int[] tris =
        {
            0,1,2, 0,2,3, 0,3,4, 0,4,1,
            5,2,1, 5,3,2, 5,4,3, 5,1,4
        };
        foreach (int t in tris) idx.Add(baseIdx + t);
    }
}
