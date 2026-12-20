using DroidCast.Core.Debloat;
using Xunit;

namespace DroidCast.Tests.Debloat;

public sealed class DebloatSafetyGuardTests
{
    [Theory]
    [InlineData("android")]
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
    public void EvaluateUninstall_RejectsShellInjectionOrEmptyNames(string? packageName)
    {
        DebloatDecision decision = DebloatSafetyGuard.EvaluateUninstall(packageName);

        Assert.False(decision.Allowed);
        Assert.False(string.IsNullOrWhiteSpace(decision.Reason));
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
