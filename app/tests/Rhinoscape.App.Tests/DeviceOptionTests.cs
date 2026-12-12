using Rhinoscape.App.Interop;

namespace Rhinoscape.App.Tests;

public class DeviceOptionTests
{
    [Theory]
    [InlineData("auto", RsDeviceKind.Auto)]
    [InlineData("CPU", RsDeviceKind.Cpu)]
    [InlineData("hip", RsDeviceKind.Hip)]
    [InlineData("hiprt", RsDeviceKind.HipRt)]
    [InlineData("cuda", RsDeviceKind.Cuda)]
    [InlineData("OptiX", RsDeviceKind.Optix)]
    [InlineData("oneapi", RsDeviceKind.OneApi)]
    [InlineData("metal", RsDeviceKind.Metal)]
    public void DeviceNamesParse(string name, RsDeviceKind expected) =>
        Assert.Equal(expected, AppOptions.Parse(["--device", name]).Device);

    [Theory]
    [InlineData("42")]
    [InlineData("3")]
    [InlineData("cpu,hip")]
    [InlineData("vulkan")]
    [InlineData("")]
    public void NumbersAndUnknownNamesAreRejected(string name) =>
        Assert.Throws<ArgumentException>(() => AppOptions.Parse(["--device", name]));
}
