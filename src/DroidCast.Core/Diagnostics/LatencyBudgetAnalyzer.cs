namespace DroidCast.Core.Diagnostics;

public enum BottleneckStage
{
    None,
    PhoneEncoder,
    AdbSocket,
    WindowsD3D11Decode,
    WindowsDxgiPresent
}

public readonly record struct FrameTimingSnapshot(
    double CaptureFps,
    double RenderFps,
    double SocketReadMs,
    double DecodeMs,
    double PresentMs,
    long MailboxDrops,
    long DecodeErrors);

/// <summary>
/// Classifies which pipeline stage is saturating the 60 FPS (16.67 ms) frame budget.
/// </summary>
public static class LatencyBudgetAnalyzer
{
    private const double FrameBudgetMs = 16.67;

    /// <summary>
    /// Identifies the dominant bottleneck stage from a <see cref="FrameTimingSnapshot"/>.
    /// </summary>
    public static BottleneckStage ClassifyBottleneck(in FrameTimingSnapshot snapshot)
    {
        double totalHostMs = snapshot.SocketReadMs + snapshot.DecodeMs + snapshot.PresentMs;
        if (snapshot.CaptureFps > 0 && snapshot.CaptureFps < 50.0 && totalHostMs < FrameBudgetMs)
        {
            return BottleneckStage.PhoneEncoder;
        }

        if (totalHostMs <= FrameBudgetMs && snapshot.MailboxDrops == 0)
        {
            return BottleneckStage.None;
        }

        if (snapshot.SocketReadMs >= snapshot.DecodeMs && snapshot.SocketReadMs >= snapshot.PresentMs)
        {
            return BottleneckStage.AdbSocket;
        }

        if (snapshot.DecodeMs >= snapshot.PresentMs)
        {
            return BottleneckStage.WindowsD3D11Decode;
        }

        return BottleneckStage.WindowsDxgiPresent;
    }
}
