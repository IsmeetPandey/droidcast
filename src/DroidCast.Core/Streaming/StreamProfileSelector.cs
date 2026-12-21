using System.Collections.Frozen;

namespace DroidCast.Core.Streaming;

public readonly record struct StreamProfile(int MaxSize, int MaxFps, int BitRate, string PreferredCodec);

/// <summary>
/// Selects an optimal 60 FPS encoding profile based on the connected Android device's SoC tier and transport.
/// </summary>
public static class StreamProfileSelector
{
    private static readonly FrozenSet<string> EntryBoardsAndSocs = new[]
    {
        "bengal", "trinket", "msm8937", "msm8953", "sdm450", "qm215",
        "mt6761", "mt6762", "mt6765", "mt6768", "mt6739",
        "SM4250", "SM6115", "SC9863A"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public static StreamProfile Select(string? boardPlatform, string? socModel, int cpuCores, bool isWireless)
    {
        bool isEntry = cpuCores < 8 ||
                       (!string.IsNullOrWhiteSpace(boardPlatform) && EntryBoardsAndSocs.Contains(boardPlatform.Trim())) ||
                       (!string.IsNullOrWhiteSpace(socModel) && EntryBoardsAndSocs.Contains(socModel.Trim()));

        if (isEntry)
        {
            return new StreamProfile(
                MaxSize: 1280,
                MaxFps: 60,
                BitRate: isWireless ? 3_500_000 : 5_000_000,
                PreferredCodec: "h264");
        }

        return new StreamProfile(
            MaxSize: 1920,
            MaxFps: 60,
            BitRate: isWireless ? 5_000_000 : 8_000_000,
            PreferredCodec: "h264");
    }
}
