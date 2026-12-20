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
    /// Validates that <paramref name="packageName"/> is a syntactically safe dotted Android package identifier.
    /// </summary>
    public static bool IsValidPackageName(string? packageName)
    {
        if (string.IsNullOrEmpty(packageName) || packageName.Length > MaxPackageNameLength)
        {
            return false;
        }

        if (packageName[0] == '.' || packageName[^1] == '.')
        {
            return false;
        }

        bool hasDot = false;
        bool previousWasDot = false;

        foreach (char c in packageName)
        {
            if (c == '.')
            {
                if (previousWasDot)
                {
                    return false;
                }

                hasDot = true;
                previousWasDot = true;
                continue;
            }

            previousWasDot = false;
            if (!IsAllowedPackageChar(c))
            {
                return false;
            }
        }

        return hasDot;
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

        if (BootloopCriticalPackages.Contains(packageName))
        {
            return new DebloatDecision(
                Allowed: false,
                Reason: $"Blocked: '{packageName}' is critical for system boot and device stability.",
                Risk: DebloatRiskLevel.CriticalBootloop);
        }

        if (!IsValidPackageName(packageName))
        {
            return new DebloatDecision(
                Allowed: false,
                Reason: $"Rejected invalid or unsafe package identifier '{packageName}'.",
                Risk: DebloatRiskLevel.Caution);
        }

        return new DebloatDecision(
            Allowed: true,
            Reason: $"Package '{packageName}' is valid and not in the bootloop-critical blocklist.",
            Risk: DebloatRiskLevel.Safe);
    }

    private static bool IsAllowedPackageChar(char c) =>
        (c >= 'A' && c <= 'Z') ||
        (c >= 'a' && c <= 'z') ||
        (c >= '0' && c <= '9') ||
        c == '_' ||
        c == '-';
}
