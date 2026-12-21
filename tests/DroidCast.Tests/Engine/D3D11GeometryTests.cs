using DroidCast.Engine.Video;
using Xunit;

namespace DroidCast.Tests.Engine;

public sealed class D3D11GeometryTests
{
    [Fact]
    public void ComputeAspectFillSourceRect_CropsWiderPhoneLandscapeToExact16By9()
    {
        // 20:9 phone landscape (1280x576) displayed on 16:9 laptop (1920x1080)
        var crop = D3D11VideoPipeline.ComputeAspectFillSourceRect(1280, 576, 1920, 1080);

        Assert.Equal(128, crop.Left);
        Assert.Equal(0, crop.Top);
        Assert.Equal(1152, crop.Right); // width = 1024 -> 1024 / 576 = 16:9 exact
        Assert.Equal(576, crop.Bottom);
    }
}
