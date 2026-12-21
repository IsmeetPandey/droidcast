using DroidCast.Engine.Video;
using Xunit;

namespace DroidCast.Tests.Engine;

public sealed class D3D11GeometryTests
{
    [Fact]
    public void ComputeAspectFitRect_PreservesFullUncroppedFrameWithinTarget()
    {
        var fit = D3D11VideoPipeline.ComputeAspectFitRect(1280, 576, 1920, 1080);

        Assert.Equal(0, fit.Left);
        Assert.Equal(1920, fit.Right);
        Assert.Equal(108, fit.Top);
        Assert.Equal(972, fit.Bottom);
    }

    [Fact]
    public void ComputeSmartFullscreenDestRect_CapsStretchAt8PercentWithoutCropping()
    {
        var smart = D3D11VideoPipeline.ComputeSmartFullscreenDestRect(1280, 576, 1920, 1080);

        Assert.Equal(0, smart.Left);
        Assert.Equal(1920, smart.Right);
        Assert.Equal(933, smart.Bottom - smart.Top); // 864 * 1.08 = 933px (no overstretching)
    }
}
