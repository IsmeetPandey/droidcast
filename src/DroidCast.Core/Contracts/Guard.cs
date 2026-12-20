using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace DroidCast.Core.Contracts;

/// <summary>
/// Exception thrown when a core contract precondition or invariant is violated.
/// </summary>
public sealed class ContractViolationException : InvalidOperationException
{
    public ContractViolationException(string message)
        : base(message)
    {
    }

    public ContractViolationException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Runtime contract assertions used across DroidCast boundaries.
/// </summary>
public static class Guard
{
    /// <summary>
    /// Ensures <paramref name="value"/> is not <see langword="null"/> and returns the non-null value.
    /// </summary>
    public static T AgainstNull<T>(
        [NotNull] T? value,
        [CallerArgumentExpression(nameof(value))] string? paramName = null)
        where T : class
    {
        if (value is null)
        {
            throw new ContractViolationException($"Value '{paramName ?? "argument"}' cannot be null.");
        }

        return value;
    }

    /// <summary>
    /// Ensures a boolean precondition holds, throwing <see cref="ContractViolationException"/> otherwise.
    /// </summary>
    public static void Requires(
        [DoesNotReturnIf(false)] bool condition,
        string? message = null,
        [CallerArgumentExpression(nameof(condition))] string? conditionExpression = null)
    {
        if (!condition)
        {
            throw new ContractViolationException(
                message ?? $"Precondition failed: {conditionExpression ?? "condition"}.");
        }
    }

    /// <summary>
    /// Ensures <paramref name="value"/> lies within the inclusive interval [<paramref name="minInclusive"/>, <paramref name="maxInclusive"/>].
    /// </summary>
    public static T InRange<T>(
        T value,
        T minInclusive,
        T maxInclusive,
        [CallerArgumentExpression(nameof(value))] string? paramName = null)
        where T : IComparable<T>
    {
        string targetName = paramName ?? "value";

        if (value is null)
        {
            throw new ContractViolationException($"Value '{targetName}' cannot be null.");
        }

        if (minInclusive is null)
        {
            throw new ContractViolationException($"Minimum bound for '{targetName}' cannot be null.");
        }

        if (maxInclusive is null)
        {
            throw new ContractViolationException($"Maximum bound for '{targetName}' cannot be null.");
        }

        if (IsNaN(value) || IsNaN(minInclusive) || IsNaN(maxInclusive))
        {
            throw new ContractViolationException($"Value and bounds for '{targetName}' cannot be NaN.");
        }

        if (minInclusive.CompareTo(maxInclusive) > 0)
        {
            throw new ContractViolationException(
                $"Invalid range for '{targetName}': min ({minInclusive}) must not exceed max ({maxInclusive}).");
        }

        if (value.CompareTo(minInclusive) < 0 || value.CompareTo(maxInclusive) > 0)
        {
            throw new ContractViolationException(
                $"Value '{targetName}' ({value}) must be in range [{minInclusive}, {maxInclusive}].");
        }

        return value;
    }

    private static bool IsNaN<T>(T candidate) =>
        (candidate is double doubleValue && double.IsNaN(doubleValue)) ||
        (candidate is float floatValue && float.IsNaN(floatValue));
}
