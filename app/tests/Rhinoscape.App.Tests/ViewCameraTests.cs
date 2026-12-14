using Avalonia.Media;
using Rhinoscape.App.Look;
using Rhinoscape.App.Interop;
using Rhinoscape.App.Rendering;
using Rhinoscape.App.Scene;
using Rhinoscape.App.ViewModels;

namespace Rhinoscape.App.Tests;

public class ViewCameraTests
{
    private static readonly CameraData Start = new(new(0, 0, 2), new(0, 4, 5), Vec3.UnitZ,
        LensShiftX: .1, NearClip: .005, FarClip: 700);

    [Fact]
    public void Parallel_and_perspective_keep_target_scale_and_cursor_position()
    {
        var parallel = ViewCamera.ChangeProjection(Start, Projection.Parallel);
        Assert.Equal(ViewCamera.Span(Start), parallel.OrthoHeight, 8);
        var restored = ViewCamera.ChangeProjection(parallel, Projection.Perspective);
        Assert.True((Start.Eye - restored.Eye).Length < 1e-8);
        Assert.Equal(40, ViewCamera.ChangeProjection(parallel with { FovYDeg = 0 }, Projection.Perspective).FovYDeg);
        foreach (var view in new[] { Start, parallel })
        {
            Vec3 Anchor(CameraData c) => c.Target + ViewCamera.ScreenOffset(c, .32, -.1) * ViewCamera.Span(c);
            var zoom = ViewCamera.Zoom(view, 2, .32, -.1);
            Assert.True((Anchor(view) - Anchor(zoom)).Length < 1e-8);
        }
    }

    [Fact]
    public void Two_point_is_level_and_keeps_the_shifted_Rhino_frustum()
    {
        var camera = Sync.ProtocolSceneSink.Map(new Protocol.CameraMessage
        {
            Eye = new(0, -4, 2), Target = new(0, 0, 2), Up = new(0, 0, 1), FovYDeg = 55,
            Projection = Protocol.Projection.TwoPoint, LensShiftY = .35,
        });
        Assert.Equal(Projection.TwoPoint, camera.Projection);
        Assert.Equal(RsProjection.Perspective, CoreSceneSink.ToNative(camera).projection);
        Assert.Equal(.35, camera.LensShiftY);
        var turned = ViewCamera.Turn(camera, .6, 12);
        Assert.Equal(0, ViewCamera.Pitch(turned));
        Assert.True(turned.LensShiftY > camera.LensShiftY);
        Assert.Equal(0, ViewCamera.Pitch(ViewCamera.ChangeProjection(Start, Projection.TwoPoint)), 7);
    }

    [Theory]
    [InlineData(Projection.Perspective, .4)]
    [InlineData(Projection.Parallel, 2)]
    [InlineData(Projection.TwoPoint, 1.3)]
    public void Extents_fit_every_corner(Projection projection, double aspect)
    {
        var bounds = new Bounds3(new(-5, -13, -2), new(9, 4, 7));
        var fit = ViewCamera.Fit(ViewCamera.ChangeProjection(Start, projection), bounds, aspect);
        Assert.Equal(bounds.Centre, fit.Target);
        for (int i = 0; i < 8; i++)
        {
            var v = bounds.Corner(i) - fit.Eye;
            double z = v.Dot(ViewCamera.Forward(fit));
            Assert.True(z > 0);
            double span = projection == Projection.Parallel ? fit.OrthoHeight : 2 * z * Math.Tan(fit.FovYDeg * Math.PI / 360);
            Assert.True(Math.Abs(v.Dot(ViewCamera.Right(fit))) < .5 * span * aspect);
            Assert.True(Math.Abs(v.Dot(ViewCamera.Up(fit))) < .5 * span);
        }
    }

    [Fact]
    public void Ground_uses_nearest_visible_triangle_below_eye_in_world_space()
    {
        var cache = new NavigationCache();
        cache.Mesh(1, new MeshData([0,0,0, 1,0,0, 0,1,1], [0,1,2]));
        void Floor(ulong id, double z, bool visible = true) =>
            cache.Instance(id, new(1, Scene.Transforms.ScaleTranslate(2, 2, 2, 10, 10, z), 1, 0, 1, visible));
        Floor(1, -3);
        Floor(2, 2);
        Floor(3, 4, false);
        Floor(4, 8);
        cache.Commit();
        Assert.Equal(2.5, cache.Current.GroundHeight(new(10.5, 10.5, 6)));
        Assert.Equal(-2.5, cache.Current.GroundHeight(new(10.5, 10.5, 1)));
        Assert.Null(cache.Current.GroundHeight(new(11.5, 11.5, 6)));
    }

    [Theory]
    [InlineData(Projection.Parallel)]
    [InlineData(Projection.Perspective)]
    public void Picking_and_preview_agree_on_frontmost_visible_geometry_after_edits(Projection projection)
    {
        var cache = new NavigationCache();
        cache.Mesh(1, MeshFactory.Box());
        cache.Material(1, new(new Rgb(1, 0, 0)));
        cache.Material(2, new(new Rgb(0, 0, 1)));
        void Box(ulong id, double x, double y, uint obj, bool visible = true) =>
            cache.Instance(id, new(1, Scene.Transforms.ScaleTranslate(1, 1, 1, x, y, 0), obj, 0, obj, visible));
        Box(1, 0, 0, 1);
        Box(2, 0, 2, 2);
        Box(3, 2, 1, 1);
        Box(4, 0, -2, 2, false);
        cache.Commit();
        var c = new CameraData(new(0, -5, .5), new(0, 0, .5), Vec3.UnitZ, projection, 45, 4, .25);
        var shader = new ShadedPreview();
        int Pixel() => shader.Draw(cache.Current, c, 200, 100)[50 * 200 + 75];
        Assert.Equal(2.5, cache.Current.Pick(c, -.25, 0)!.Value.Max.X);
        Assert.Null(cache.Current.Pick(c, .45, 0));
        Assert.True((Pixel() & 255) > 180);
        cache.RemoveInstance(1);
        cache.Commit();
        Assert.Equal(2, cache.Current.Pick(c, -.25, 0)!.Value.Centre.Y);
        Assert.True((Pixel() & 255) < 50);
        cache.Clear();
        cache.Commit();
        Assert.Null(cache.Current.Extents);
    }

    [Fact]
    public void Dense_shading_preserves_the_source_for_picking_and_rejects_offscreen_instances()
    {
        var cache = new NavigationCache();
        var sphere = MeshFactory.Icosphere(4);
        cache.Mesh(1, sphere);
        cache.Material(1, new(new Rgb(1, 0, 0)));
        for (uint i = 0; i < 100; ++i)
            cache.Instance(i, new(1, Scene.Transforms.ScaleTranslate(1, 1, 1, 10 * i, 0, 0), 1, 1, i));
        cache.Commit();
        Assert.True(cache.Current.TriangleCount > 500_000);
        var c = new CameraData(new(0, -5, .5), new(0, 0, .5), Vec3.UnitZ, Projection.Parallel, 45, 4);
        var raster = new ShadedPreview();
        var pixels = raster.Draw(cache.Current, c, 100, 100);
        Assert.True((pixels[5050] & 255) > 170);
        Assert.True(((pixels[5050] >> 8) & 255) < 40);
        Assert.Same(sphere, cache.Current.Items[0].Mesh);
        Assert.Equal(0, cache.Current.Pick(c, 0, 0)!.Value.Centre.X);
    }

    [Fact]
    public void Synced_view_reports_projection_changes_and_detaches_only_for_a_camera_action()
    {
        var host = new MainViewModelTests.FakeHost();
        var vm = new MainViewModel(host, SyncStatus.Connected);
        vm.SnapshotReceived();
        host.PublishFrame();
        var changes = new List<string?>();
        vm.PropertyChanged += (_, e) => changes.Add(e.PropertyName);
        host.SetLocalCamera(ViewCamera.Orient(host.Camera!, Vec3.UnitZ));
        host.PublishFrame();
        Assert.Contains(nameof(vm.ProjectionLabel), changes);
        Assert.Equal("Parallel", vm.ProjectionLabel);
        Assert.False(vm.FrameObject(0, 0));
        Assert.True(vm.FollowRhino);
        Assert.Equal("Synced to Rhino", vm.CameraNote);
        vm.CameraLocked = true;
        vm.ZoomAt(1, 0, 0);
        vm.SetProjection(Projection.Perspective);
        Assert.True(vm.FollowRhino);
        Assert.Equal(Projection.Parallel, host.Camera!.Projection);
        vm.CameraLocked = false;
        vm.SetProjection(Projection.Perspective);
        Assert.False(vm.FollowRhino);
        Assert.Equal(Projection.Perspective, host.Camera.Projection);
    }

    [Fact]
    public void Walk_stays_level_and_flight_tracks_pitch()
    {
        var walk = ViewCamera.Move(Start, 1, 2, 0, true);
        Assert.Equal(new Vec3(2, 1, 2), walk.Eye);
        Assert.Equal(new Vec3(2, 5, 5), walk.Target);
        var fly = ViewCamera.Move(Start, 5, 0, 0, false);
        Assert.Equal(Start.Target, fly.Eye);
        Assert.Equal(Start.Eye.Z + 1, ViewCamera.Move(Start, 0, 0, 1, true).Eye.Z);
        Assert.Equal(Start.LensShiftX, fly.LensShiftX);
        Assert.Equal(Start.NearClip, fly.NearClip);
        Assert.Equal(Start.FarClip, fly.FarClip);
    }

    [Fact]
    public void Turn_anchors_eye_and_avoids_vertical_singularities_even_from_plan()
    {
        var plan = Start with { Target = new(0, 0, 0), Up = new(0, 1, 0), Projection = Projection.Parallel };
        var turned = ViewCamera.Turn(plan, Math.PI / 2, 0);
        Assert.Equal(plan.Eye, turned.Eye);
        Assert.Equal(2, turned.Target.X, 8);
        Assert.Equal(0, ViewCamera.Pitch(turned), 8);
        Assert.Equal(89.9, ViewCamera.Pitch(ViewCamera.Turn(turned, 0, 120)), 6);
        Assert.True(ViewCamera.Zoom(plan, 1).OrthoHeight < plan.OrthoHeight);
        Assert.Equal(plan.Target, ViewCamera.Turn(plan, 0, -30, true).Target);
    }

    [Fact]
    public void Free_view_respects_lock_export_and_disconnect_and_leaves_line_weight_in_the_look()
    {
        var host = new MainViewModelTests.FakeHost();
        var vm = new MainViewModel(host, SyncStatus.Connected);
        vm.SnapshotReceived();
        vm.Frame = new DrawingImage();
        Assert.False(vm.CanNavigate);
        vm.FollowRhino = false;
        Assert.True(vm.CanNavigate);
        Assert.True(host.CameraLocks.Last());
        vm.Pitch = 20;
        vm.FieldOfView = 75;
        Assert.Equal(20, vm.Pitch, 7);
        Assert.Equal(75, host.Camera!.FovYDeg);
        var before = host.Camera;
        vm.CameraLocked = true;
        vm.Move(1, 0, 0, 1);
        Assert.Equal(before, host.Camera);
        vm.CameraLocked = false;
        Assert.True(host.CameraLocks.Last());
        vm.IsExporting = true;
        Assert.False(vm.CanChangeSync);
        vm.FieldOfView = 45;
        Assert.Equal(before, host.Camera);
        vm.IsExporting = false;
        vm.Move(1, 1, 0, 1);
        Assert.Equal(vm.MoveSpeed, (before.Eye - host.Camera.Eye).Length, 7);
        vm.SelectedMode = ViewMode.Line;
        host.Reset();
        vm.LineWeight = 2.5;
        Assert.Equal(2.5f, Assert.Single(host.Looks).ToNative().line_weight);
        Assert.Empty(host.Options);
        vm.SetSync(SyncStatus.Disconnected);
        Assert.False(vm.CanNavigate);
    }
}
