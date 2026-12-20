using DroidCast.Core.Contracts;
using DroidCast.Core.Debloat;
using DroidCast.Engine.Adb;
using DroidCast.Engine.Storage;

namespace DroidCast.Engine.Debloat;

/// <summary>
/// Result of a debloat uninstall or restore operation.
/// </summary>
public sealed record DebloatActionResult(
    bool Succeeded,
    string Message,
    DebloatDecision? Decision = null,
    AdbCommandResult? AdbResult = null);

/// <summary>
/// Executes user-0 package inspection, safety-guarded debloat with mandatory backup, and restore operations.
/// </summary>
public sealed class DebloatService
{
    private readonly IAdbClient _adbClient;
    private readonly DebloatHistoryStore _historyStore;

    public DebloatService(IAdbClient adbClient, DebloatHistoryStore historyStore)
    {
        _adbClient = Guard.AgainstNull(adbClient);
        _historyStore = Guard.AgainstNull(historyStore);
    }

    /// <summary>
    /// Lists packages installed for Android user 0 on <paramref name="serial"/>.
    /// </summary>
    public async Task<IReadOnlyList<string>> ListUserZeroPackagesAsync(
        string serial,
        CancellationToken cancellationToken = default)
    {
        Guard.Requires(!string.IsNullOrWhiteSpace(serial), "Device serial cannot be empty.");

        AdbCommandResult result = await _adbClient
            .ShellAsync(serial, "pm list packages --user 0", cancellationToken)
            .ConfigureAwait(false);

        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"Failed to list user-0 packages on '{serial}' (exit {result.ExitCode}): {result.StdErr.Trim()}");
        }

        var packages = new List<string>();
        foreach (ReadOnlySpan<char> rawLine in result.StdOut.AsSpan().EnumerateLines())
        {
            ReadOnlySpan<char> line = rawLine.Trim();
            if (line.IsEmpty)
            {
                continue;
            }

            if (line.StartsWith("package:", StringComparison.Ordinal))
            {
                line = line["package:".Length..].Trim();
            }

            if (!line.IsEmpty)
            {
                packages.Add(line.ToString());
            }
        }

        packages.Sort(StringComparer.Ordinal);
        return packages;
    }

    /// <summary>
    /// Evaluates <see cref="DebloatSafetyGuard"/>, writes an atomic backup entry first, and then runs
    /// <c>pm uninstall --user 0 &lt;packageName&gt;</c>.
    /// </summary>
    public async Task<DebloatActionResult> SafeUninstallAsync(
        string serial,
        string packageName,
        CancellationToken cancellationToken = default)
    {
        Guard.Requires(!string.IsNullOrWhiteSpace(serial), "Device serial cannot be empty.");

        DebloatDecision decision = DebloatSafetyGuard.EvaluateUninstall(packageName);
        if (!decision.Allowed)
        {
            return new DebloatActionResult(
                Succeeded: false,
                Message: decision.Reason,
                Decision: decision);
        }

        await _historyStore
            .AppendAsync(new DebloatHistoryEntry(serial, packageName, DateTimeOffset.UtcNow), cancellationToken)
            .ConfigureAwait(false);

        AdbCommandResult adbResult = await _adbClient
            .ShellAsync(serial, $"pm uninstall --user 0 {packageName}", cancellationToken)
            .ConfigureAwait(false);

        bool succeeded = IsAdbPackageCommandSucceeded(adbResult);
        string message = succeeded
            ? $"Uninstalled '{packageName}' for user 0."
            : $"Failed to uninstall '{packageName}': {FormatAdbError(adbResult)}";

        return new DebloatActionResult(succeeded, message, decision, adbResult);
    }

    /// <summary>
    /// Validates <paramref name="packageName"/> and restores it for user 0 via
    /// <c>cmd package install-existing --user 0 &lt;packageName&gt;</c>.
    /// </summary>
    public async Task<DebloatActionResult> RestoreAsync(
        string serial,
        string packageName,
        CancellationToken cancellationToken = default)
    {
        Guard.Requires(!string.IsNullOrWhiteSpace(serial), "Device serial cannot be empty.");

        if (!DebloatSafetyGuard.IsValidPackageName(packageName))
        {
            return new DebloatActionResult(
                Succeeded: false,
                Message: "Rejected: invalid or unsafe Android package identifier.");
        }

        AdbCommandResult adbResult = await _adbClient
            .ShellAsync(serial, $"cmd package install-existing --user 0 {packageName}", cancellationToken)
            .ConfigureAwait(false);

        bool succeeded = IsAdbPackageCommandSucceeded(adbResult);
        string message = succeeded
            ? $"Restored '{packageName}' for user 0."
            : $"Failed to restore '{packageName}': {FormatAdbError(adbResult)}";

        return new DebloatActionResult(succeeded, message, Decision: null, AdbResult: adbResult);
    }

    private static bool IsAdbPackageCommandSucceeded(AdbCommandResult result) =>
        result.ExitCode == 0 &&
        !result.StdOut.Contains("Failure", StringComparison.OrdinalIgnoreCase);

    private static string FormatAdbError(AdbCommandResult result) =>
        string.IsNullOrWhiteSpace(result.StdErr) ? result.StdOut.Trim() : result.StdErr.Trim();
}
