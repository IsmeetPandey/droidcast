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
}
