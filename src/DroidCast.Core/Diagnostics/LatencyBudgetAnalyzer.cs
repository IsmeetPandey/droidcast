using DroidCast.Core.Contracts;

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
        Guard.Requires(double.IsFinite(snapshot.CaptureFps) && snapshot.CaptureFps >= 0, "CaptureFps must be finite and non-negative.");
        Guard.Requires(double.IsFinite(snapshot.RenderFps) && snapshot.RenderFps >= 0, "RenderFps must be finite and non-negative.");
        Guard.Requires(double.IsFinite(snapshot.SocketReadMs) && snapshot.SocketReadMs >= 0, "SocketReadMs must be finite and non-negative.");
        Guard.Requires(double.IsFinite(snapshot.DecodeMs) && snapshot.DecodeMs >= 0, "DecodeMs must be finite and non-negative.");
        Guard.Requires(double.IsFinite(snapshot.PresentMs) && snapshot.PresentMs >= 0, "PresentMs must be finite and non-negative.");
        Guard.Requires(snapshot.MailboxDrops >= 0, "MailboxDrops must be non-negative.");
        Guard.Requires(snapshot.DecodeErrors >= 0, "DecodeErrors must be non-negative.");

        if (snapshot.DecodeErrors > 0)
        {
            return BottleneckStage.WindowsD3D11Decode;
        }

        double totalHostMs = snapshot.SocketReadMs + snapshot.DecodeMs + snapshot.PresentMs;
        if (snapshot.CaptureFps > 0 && snapshot.CaptureFps < 50.0 && totalHostMs <= FrameBudgetMs && snapshot.MailboxDrops == 0)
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
