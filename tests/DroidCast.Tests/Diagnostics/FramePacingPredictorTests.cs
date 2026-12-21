using DroidCast.Core.Contracts;
using DroidCast.Core.Diagnostics;
using Xunit;

namespace DroidCast.Tests.Diagnostics;

public sealed class FramePacingPredictorTests
{
    [Fact]
    public void ObserveArrival_ConvergesOn60FpsInterval_WithLowJitter()
    {
        var predictor = new FramePacingPredictor();
        double t = 1000.0;
        for (int i = 0; i < 30; i++)
        {
            predictor.ObserveArrival(t);
            t += 16.67;
        }

        Assert.InRange(predictor.EstimatedIntervalMs, 15.5, 17.5);
        Assert.InRange(predictor.EstimatedJitterMs, 0.0, 0.5);
        double predictedNext = predictor.PredictNextArrivalMs();
        Assert.InRange(predictedNext, t - 1.5, t + 1.5);
    }

    [Fact]
    public void ObserveArrival_DetectsJitterSpike_AndRejectsInvalidTimestamps()
    {
        var predictor = new FramePacingPredictor();
        predictor.ObserveArrival(100.0);
        predictor.ObserveArrival(116.7);
        predictor.ObserveArrival(155.0);

        Assert.True(predictor.EstimatedJitterMs > 1.0);
        Assert.Throws<ContractViolationException>(() => predictor.ObserveArrival(double.NaN));
        Assert.Throws<ContractViolationException>(() => predictor.ObserveArrival(-1.0));
    }

    [Fact]
    public void IsSignalStalled_DetectsMissingExpectedSignalPastThreshold()
    {
        var predictor = new FramePacingPredictor();
        Assert.False(predictor.IsSignalStalled(5000.0, stallThresholdMs: 1500.0));

        predictor.ObserveArrival(1000.0);
        Assert.False(predictor.IsSignalStalled(2000.0, stallThresholdMs: 1500.0));
        Assert.True(predictor.IsSignalStalled(2600.0, stallThresholdMs: 1500.0));
    }
}
