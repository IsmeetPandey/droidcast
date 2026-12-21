using DroidCast.Core.Contracts;

namespace DroidCast.Core.Diagnostics;

/// <summary>
/// Predicts upcoming frame arrival timestamps using EWMA interval and RFC-3550-style jitter tracking,
/// enabling proactive stall prediction when expected periodic frames stop arriving.
/// </summary>
public sealed class FramePacingPredictor
{
    private const double IntervalAlpha = 0.2;
    private const double JitterAlpha = 0.125;

    private double _lastArrivalMs = -1.0;
    private double _estimatedIntervalMs = 16.67;
    private double _estimatedJitterMs;

    public double EstimatedIntervalMs => _estimatedIntervalMs;
    public double EstimatedJitterMs => _estimatedJitterMs;
    public double LastArrivalMs => _lastArrivalMs;

    public void ObserveArrival(double arrivalTimestampMs)
    {
        Guard.Requires(
            double.IsFinite(arrivalTimestampMs) && arrivalTimestampMs >= 0.0,
            "Arrival timestamp must be finite and non-negative.");

        if (_lastArrivalMs >= 0.0 && arrivalTimestampMs >= _lastArrivalMs)
        {
            double delta = arrivalTimestampMs - _lastArrivalMs;
            if (delta > 0.0 && delta < 500.0)
            {
                double error = Math.Abs(delta - _estimatedIntervalMs);
                _estimatedJitterMs += JitterAlpha * (error - _estimatedJitterMs);
                _estimatedIntervalMs += IntervalAlpha * (delta - _estimatedIntervalMs);
            }
        }

        _lastArrivalMs = arrivalTimestampMs;
    }

    public double PredictNextArrivalMs() =>
        _lastArrivalMs < 0.0 ? 0.0 : _lastArrivalMs + _estimatedIntervalMs;

    public bool IsSignalStalled(double nowTimestampMs, double stallThresholdMs = 1500.0)
    {
        Guard.Requires(
            double.IsFinite(nowTimestampMs) && nowTimestampMs >= 0.0,
            "Current timestamp must be finite and non-negative.");
        Guard.Requires(
            double.IsFinite(stallThresholdMs) && stallThresholdMs > 0.0,
            "Stall threshold must be positive.");

        if (_lastArrivalMs < 0.0)
        {
            return false;
        }

        return (nowTimestampMs - _lastArrivalMs) > stallThresholdMs;
    }
}
