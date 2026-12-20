using DroidCast.Core.Contracts;
using FsCheck;
using FsCheck.Xunit;
using Xunit;

namespace DroidCast.Tests.Contracts;

public sealed class GuardTests
{
    [Fact]
    public void AgainstNull_ThrowsContractViolationException_WhenNull()
    {
        string? value = null;

        var ex = Assert.Throws<ContractViolationException>(() => Guard.AgainstNull(value));

        Assert.Contains(nameof(value), ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AgainstNull_ReturnsValue_WhenNonNull()
    {
        const string expected = "droidcast";

        string actual = Guard.AgainstNull(expected);

        Assert.Same(expected, actual);
    }

    [Fact]
    public void Requires_DoesNotThrow_WhenTrue()
    {
        var ex = Record.Exception(() => Guard.Requires(true, "should not throw"));

        Assert.Null(ex);
    }

    [Fact]
    public void Requires_ThrowsContractViolationException_WhenFalse()
    {
        var ex = Assert.Throws<ContractViolationException>(() =>
            Guard.Requires(false, "condition must hold"));

        Assert.Contains("condition must hold", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Requires_UsesCallerArgumentExpression_WhenMessageOmitted()
    {
        bool isHealthy = false;

        var ex = Assert.Throws<ContractViolationException>(() => Guard.Requires(isHealthy));

        Assert.Contains(nameof(isHealthy), ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(10, 10, 20, true)]
    [InlineData(20, 10, 20, true)]
    [InlineData(9, 10, 20, false)]
    [InlineData(21, 10, 20, false)]
    public void InRange_EnforcesInclusiveBoundaries(int value, int min, int max, bool shouldSucceed)
    {
        if (shouldSucceed)
        {
            int actual = Guard.InRange(value, min, max);
            Assert.Equal(value, actual);
        }
        else
        {
            Assert.Throws<ContractViolationException>(() => Guard.InRange(value, min, max));
        }
    }

    [Fact]
    public void InRange_ThrowsContractViolationException_WhenMinExceedsMax()
    {
        Assert.Throws<ContractViolationException>(() => Guard.InRange(5, 10, 1));
    }

    [Fact]
    public void InRange_ThrowsContractViolationException_WhenStringArgumentIsNull()
    {
        Assert.Throws<ContractViolationException>(() => Guard.InRange<string>(null!, "a", "z"));
        Assert.Throws<ContractViolationException>(() => Guard.InRange("m", null!, "z"));
        Assert.Throws<ContractViolationException>(() => Guard.InRange("m", "a", null!));
    }

    [Theory]
    [InlineData(double.NaN, 0.0, 1.0)]
    [InlineData(0.5, double.NaN, 1.0)]
    [InlineData(0.5, 0.0, double.NaN)]
    public void InRange_ThrowsContractViolationException_WhenDoubleIsNaN(double value, double min, double max)
    {
        Assert.Throws<ContractViolationException>(() => Guard.InRange(value, min, max));
    }

    [Theory]
    [InlineData(float.NaN, 0.0f, 1.0f)]
    [InlineData(0.5f, float.NaN, 1.0f)]
    [InlineData(0.5f, 0.0f, float.NaN)]
    public void InRange_ThrowsContractViolationException_WhenFloatIsNaN(float value, float min, float max)
    {
        Assert.Throws<ContractViolationException>(() => Guard.InRange(value, min, max));
    }

    [Property(MaxTest = 200)]
    public Property InRange_MatchesIntervalComparison(int value, int a, int b)
    {
        int min = Math.Min(a, b);
        int max = Math.Max(a, b);
        bool expectedInRange = value >= min && value <= max;

        bool threw = false;
        int returned = 0;
        try
        {
            returned = Guard.InRange(value, min, max);
        }
        catch (ContractViolationException)
        {
            threw = true;
        }

        bool matches = expectedInRange
            ? !threw && returned == value
            : threw;

        return matches.ToProperty();
    }
}
