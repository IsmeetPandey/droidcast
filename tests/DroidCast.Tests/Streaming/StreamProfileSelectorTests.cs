using DroidCast.Core.Streaming;
using Xunit;

namespace DroidCast.Tests.Streaming;

public sealed class StreamProfileSelectorTests
{
    [Fact]
    public void Select_AssignsCompact768Or864Profile_ForEntryBoardsLikeBengal()
    {
        var profile = StreamProfileSelector.Select(
            boardPlatform: "bengal",
            socModel: "SM4250",
            cpuCores: 8,
            isWireless: false);

        Assert.Equal(864, profile.MaxSize);
        Assert.Equal(90, profile.MaxFps);
        Assert.Equal(4_500_000, profile.BitRate);
        Assert.Equal("h265", profile.PreferredCodec);
    }

    [Fact]
    public void Select_AssignsHighDetail720pProfile_ForStrongerDevices()
    {
        var wired = StreamProfileSelector.Select(
            boardPlatform: "lahaina",
            socModel: "SM8350",
            cpuCores: 8,
            isWireless: false);

        Assert.Equal(1280, wired.MaxSize);
        Assert.Equal(90, wired.MaxFps);
        Assert.Equal(6_000_000, wired.BitRate);

        var wireless = StreamProfileSelector.Select(
            boardPlatform: "lahaina",
            socModel: "SM8350",
            cpuCores: 8,
            isWireless: true);

        Assert.Equal(1280, wireless.MaxSize);
        Assert.Equal(4_000_000, wireless.BitRate);
    }
}
