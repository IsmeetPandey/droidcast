using DroidCast.Core.Debloat;
using Xunit;

namespace DroidCast.Tests.Debloat;

public sealed class DebloatSafetyGuardTests
{
    [Theory]
    [InlineData("android")]
    [InlineData(" com.android.systemui ")]
    [InlineData("COM.ANDROID.SYSTEMUI")]
    [InlineData("com.android.systemui")]
    [InlineData("com.android.settings")]
    [InlineData("com.android.phone")]
    [InlineData("com.android.providers.telephony")]
    [InlineData("com.android.providers.settings")]
    [InlineData("com.android.carrierconfig")]
    [InlineData("com.oplus.deepthinker")]
    [InlineData("com.oplus.athena")]
    [InlineData("com.oplus.powermonitor")]
    [InlineData("com.oplus.smartengine")]
    [InlineData("com.oplus.safecenter")]
    [InlineData("com.qualcomm.qti.ims")]
    [InlineData("org.codeaurora.ims")]
    public void EvaluateUninstall_BlocksBootloopCriticalPackages(string packageName)
    {
        DebloatDecision decision = DebloatSafetyGuard.EvaluateUninstall(packageName);

        Assert.False(decision.Allowed);
        Assert.Equal(DebloatRiskLevel.CriticalBootloop, decision.Risk);
        Assert.False(string.IsNullOrWhiteSpace(decision.Reason));
    }

    [Theory]
    [InlineData("com.heytap.market; rm -rf /")]
    [InlineData("com.app | cat")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("..")]
    [InlineData(null)]
    [InlineData("com..app")]
    [InlineData(".com.app")]
    [InlineData("com.app.")]
    [InlineData("com.app\nid")]
    [InlineData("singleword")]
    [InlineData("--user.0")]
    [InlineData("-rf.foo")]
    [InlineData("0.1")]
    [InlineData("_._")]
    [InlineData("com.\u0430ndroid.systemui")]
    public void EvaluateUninstall_RejectsShellInjectionOrEmptyNames(string? packageName)
    {
        DebloatDecision decision = DebloatSafetyGuard.EvaluateUninstall(packageName);

        Assert.False(decision.Allowed);
        Assert.False(string.IsNullOrWhiteSpace(decision.Reason));
        if (!string.IsNullOrWhiteSpace(packageName))
        {
            Assert.DoesNotContain(packageName, decision.Reason, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void EvaluateUninstall_RejectsOverlongPackageName()
    {
        string overlong = "com." + new string('a', 253);

        DebloatDecision decision = DebloatSafetyGuard.EvaluateUninstall(overlong);

        Assert.False(decision.Allowed);
        Assert.Equal(DebloatRiskLevel.Caution, decision.Risk);
        Assert.DoesNotContain(overlong, decision.Reason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("com.heytap.browser", true)]
    [InlineData("com.example.app_v2", true)]
    [InlineData("android", false)]
    [InlineData("--user.0", false)]
    [InlineData("-rf.foo", false)]
    [InlineData("0.1", false)]
    [InlineData("_._", false)]
    [InlineData("com.my-app.test", false)]
    [InlineData("com.\u0430ndroid.systemui", false)]
    [InlineData("com..app", false)]
    public void IsValidPackageName_EnforcesAndroidSegmentRules(string? packageName, bool expectedValid)
    {
        Assert.Equal(expectedValid, DebloatSafetyGuard.IsValidPackageName(packageName));
    }

    [Fact]
    public void EvaluateUninstall_AllowsSafeBloatwarePackage()
    {
        DebloatDecision decision = DebloatSafetyGuard.EvaluateUninstall("com.heytap.browser");

        Assert.True(decision.Allowed);
        Assert.Equal(DebloatRiskLevel.Safe, decision.Risk);
        Assert.False(string.IsNullOrWhiteSpace(decision.Reason));
    }
}
