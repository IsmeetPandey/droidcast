using System.Collections.Frozen;

namespace DroidCast.Core.Debloat;

/// <summary>
/// Risk classification for uninstalling an Android package.
/// </summary>
public enum DebloatRiskLevel
{
    Safe,
    Caution,
    CriticalBootloop
}

/// <summary>
/// Outcome of evaluating whether an Android package may be safely uninstalled.
/// </summary>
public readonly record struct DebloatDecision(bool Allowed, string Reason, DebloatRiskLevel Risk);

/// <summary>
/// Validates Android package identifiers and prevents bootloop-critical uninstalls or shell injection.
/// </summary>
public static class DebloatSafetyGuard
{
    private const int MaxPackageNameLength = 256;

    private static readonly FrozenSet<string> BootloopCriticalPackages = FrozenSet.ToFrozenSet(
        [
            "android",
            "com.android.systemui",
            "com.android.settings",
            "com.android.phone",
            "com.android.providers.telephony",
            "com.android.providers.settings",
            "com.android.carrierconfig",
            "com.oplus.deepthinker",
            "com.oplus.athena",
            "com.oplus.powermonitor",
            "com.oplus.smartengine",
            "com.oplus.safecenter",
            "com.qualcomm.qti.ims",
            "org.codeaurora.ims"
        ],
        StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Validates that <paramref name="packageName"/> follows Android PackageParser segment rules:
    /// at least two dot-separated segments, each starting with ASCII <c>[A-Za-z]</c> and containing only <c>[A-Za-z0-9_]</c>.
    /// </summary>
    public static bool IsValidPackageName(string? packageName)
    {
        if (string.IsNullOrEmpty(packageName) || packageName.Length > MaxPackageNameLength)
        {
            return false;
        }

        int segmentCount = 0;
        int segmentLength = 0;

        foreach (char c in packageName)
        {
            if (c == '.')
            {
                if (segmentLength == 0)
                {
                    return false;
                }

                segmentLength = 0;
                continue;
            }

            if (segmentLength == 0)
            {
                if (!IsAsciiLetter(c))
                {
                    return false;
                }

                segmentCount++;
            }
            else if (!IsAsciiLetterOrDigitOrUnderscore(c))
            {
                return false;
            }

            segmentLength++;
        }

        return segmentLength > 0 && segmentCount >= 2;
    }

    /// <summary>
    /// Evaluates whether <paramref name="packageName"/> is safe and valid to uninstall via ADB.
    /// </summary>
    public static DebloatDecision EvaluateUninstall(string? packageName)
    {
        if (string.IsNullOrWhiteSpace(packageName))
        {
            return new DebloatDecision(
                Allowed: false,
                Reason: "Package name cannot be empty or whitespace.",
                Risk: DebloatRiskLevel.Caution);
        }

        string trimmed = packageName.Trim();
        if (BootloopCriticalPackages.Contains(trimmed))
        {
            return new DebloatDecision(
                Allowed: false,
                Reason: $"Blocked: '{trimmed}' is critical for system boot and device stability.",
                Risk: DebloatRiskLevel.CriticalBootloop);
        }

        if (!IsValidPackageName(packageName))
        {
            return new DebloatDecision(
                Allowed: false,
                Reason: "Rejected: invalid or unsafe Android package identifier.",
                Risk: DebloatRiskLevel.Caution);
        }

        return new DebloatDecision(
            Allowed: true,
            Reason: $"Package '{packageName}' is valid and not in the bootloop-critical blocklist.",
            Risk: DebloatRiskLevel.Safe);
    }

    private static bool IsAsciiLetter(char c) =>
        (c >= 'A' && c <= 'Z') ||
        (c >= 'a' && c <= 'z');

    private static bool IsAsciiLetterOrDigitOrUnderscore(char c) =>
        IsAsciiLetter(c) ||
        (c >= '0' && c <= '9') ||
        c == '_';
}
