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

        Assert.Equal(1280, profile.MaxSize);
        Assert.Equal(60, profile.MaxFps);
        Assert.Equal(5_000_000, profile.BitRate);
        Assert.Equal("h264", profile.PreferredCodec);
    }

    [Fact]
    public void Select_AssignsHighDetail720pProfile_ForStrongerDevices()
    {
        var wired = StreamProfileSelector.Select(
            boardPlatform: "lahaina",
            socModel: "SM8350",
            cpuCores: 8,
            isWireless: false);

        Assert.Equal(1920, wired.MaxSize);
        Assert.Equal(60, wired.MaxFps);
        Assert.Equal(8_000_000, wired.BitRate);
        Assert.Equal("h264", wired.PreferredCodec);

        var wireless = StreamProfileSelector.Select(
            boardPlatform: "lahaina",
            socModel: "SM8350",
            cpuCores: 8,
            isWireless: true);

        Assert.Equal(1920, wireless.MaxSize);
        Assert.Equal(5_000_000, wireless.BitRate);
    }
}
