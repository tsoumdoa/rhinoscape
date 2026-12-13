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

    [Theory]
    [InlineData(RsDeviceKind.Cpu, 320, 180)]
    [InlineData(RsDeviceKind.Hip, 480, 270)]
    public void Moving_preview_has_a_pixel_budget_and_restores_full_detail(RsDeviceKind device, int w, int h)
    {
        Assert.Equal(((uint)w, (uint)h), RenderController.PreviewSize(3840, 2400, 1, 16d/9, true, device));
        Assert.Equal(((uint)h, (uint)w), RenderController.PreviewSize(2400, 3840, 1, 9d/16, true, device));
        Assert.Equal((3840u, 2160u), RenderController.PreviewSize(3840, 2400, 1, 16d/9, false, device));
        Assert.Equal((160u, 90u), RenderController.PreviewSize(640, 360, .25, null, true, device));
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
