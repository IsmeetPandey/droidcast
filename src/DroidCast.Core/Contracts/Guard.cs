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
    /// Ensures <paramref name="value"/> lies within the inclusive interval [<paramref name="min"/>, <paramref name="max"/>].
    /// </summary>
    public static T InRange<T>(
        T value,
        T min,
        T max,
        [CallerArgumentExpression(nameof(value))] string? paramName = null)
        where T : IComparable<T>
    {
        if (min.CompareTo(max) > 0)
        {
            throw new ContractViolationException(
                $"Invalid range for '{paramName ?? "value"}': min ({min}) must not exceed max ({max}).");
        }

        if (value.CompareTo(min) < 0 || value.CompareTo(max) > 0)
        {
            throw new ContractViolationException(
                $"Value '{paramName ?? "value"}' ({value}) must be in range [{min}, {max}].");
        }

        return value;
    }
}
