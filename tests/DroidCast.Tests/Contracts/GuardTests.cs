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
    public void Requires_ThrowsContractViolationException_WhenFalse()
    {
        var ex = Assert.Throws<ContractViolationException>(() =>
            Guard.Requires(false, "condition must hold"));

        Assert.Contains("condition must hold", ex.Message, StringComparison.Ordinal);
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
