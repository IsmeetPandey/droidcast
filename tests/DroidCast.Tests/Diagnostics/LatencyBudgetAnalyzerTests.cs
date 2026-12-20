using DroidCast.Core.Diagnostics;
using Xunit;

namespace DroidCast.Tests.Diagnostics;

public sealed class LatencyBudgetAnalyzerTests
{
    [Fact]
    public void ClassifyBottleneck_ReturnsNone_WhenWithin16MsBudget()
    {
        var snap = new FrameTimingSnapshot(60.0, 60.0, 1.8, 2.4, 0.9, 0, 0);

        Assert.Equal(BottleneckStage.None, LatencyBudgetAnalyzer.ClassifyBottleneck(in snap));
    }

    [Theory]
    [InlineData(2.0, 18.5, 1.2, BottleneckStage.WindowsD3D11Decode)]
    [InlineData(19.2, 2.1, 1.0, BottleneckStage.AdbSocket)]
    [InlineData(1.5, 2.0, 18.4, BottleneckStage.WindowsDxgiPresent)]
    public void ClassifyBottleneck_IdentifiesDominantSlowStage(
        double socketReadMs,
        double decodeMs,
        double presentMs,
        BottleneckStage expectedStage)
    {
        var snap = new FrameTimingSnapshot(60.0, 42.0, socketReadMs, decodeMs, presentMs, 2, 0);

        Assert.Equal(expectedStage, LatencyBudgetAnalyzer.ClassifyBottleneck(in snap));
    }

    [Fact]
    public void ClassifyBottleneck_IdentifiesPhoneEncoder_WhenCaptureFpsDrops()
    {
        var snap = new FrameTimingSnapshot(38.0, 38.0, 1.5, 2.1, 0.8, 0, 0);

        Assert.Equal(BottleneckStage.PhoneEncoder, LatencyBudgetAnalyzer.ClassifyBottleneck(in snap));
    }
}
