using Wait.Cli.Context;
using Xunit;

namespace Wait.Tests.Context;

public sealed class CacheAwareGateTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_000_000);

    [Fact]
    public void ShouldRunAuto_RequestWithinTtlBelowLimit_IsHot()
    {
        var gate = new CacheAwareGate();
        var input = new CacheGateInput(
            Now,
            LastModelRequestAt: Now.AddMinutes(-1),
            ModelOrSystemChanged: false,
            CurrentTokens: 10_000,
            ContextWindow: 200_000,
            LastReductionAt: null);

        Assert.False(gate.ShouldRunAuto(input));
    }

    [Fact]
    public void ShouldRunAuto_RequestOlderThanTtl_IsCold()
    {
        var gate = new CacheAwareGate();
        var input = new CacheGateInput(
            Now,
            LastModelRequestAt: Now.AddMinutes(-6),
            ModelOrSystemChanged: false,
            CurrentTokens: 10_000,
            ContextWindow: 200_000,
            LastReductionAt: null);

        Assert.True(gate.ShouldRunAuto(input));
    }

    [Fact]
    public void ShouldRunAuto_ModelOrSystemChanged_ForcesCold()
    {
        var gate = new CacheAwareGate();
        var input = new CacheGateInput(
            Now,
            LastModelRequestAt: Now.AddSeconds(-30),
            ModelOrSystemChanged: true,
            CurrentTokens: 10_000,
            ContextWindow: 200_000,
            LastReductionAt: null);

        Assert.True(gate.ShouldRunAuto(input));
    }

    [Fact]
    public void ShouldRunAuto_AtOrNearLimit_ForcesCold()
    {
        var gate = new CacheAwareGate();
        var atLimit = new CacheGateInput(
            Now,
            LastModelRequestAt: Now.AddSeconds(-30),
            ModelOrSystemChanged: false,
            CurrentTokens: 170_000,
            ContextWindow: 200_000,
            LastReductionAt: null);
        var aboveLimit = atLimit with { CurrentTokens = 180_000 };

        Assert.True(gate.ShouldRunAuto(atLimit));
        Assert.True(gate.ShouldRunAuto(aboveLimit));
    }

    [Fact]
    public void ShouldRunAuto_ReductionWithinTtl_StaysHot()
    {
        var gate = new CacheAwareGate();
        var input = new CacheGateInput(
            Now,
            LastModelRequestAt: Now.AddMinutes(-1),
            ModelOrSystemChanged: false,
            CurrentTokens: 10_000,
            ContextWindow: 200_000,
            LastReductionAt: Now.AddSeconds(-10));

        Assert.False(gate.ShouldRunAuto(input));
    }

    [Fact]
    public void ShouldRunAuto_ReductionOlderThanTtl_DoesNotBlock()
    {
        var gate = new CacheAwareGate();
        var expiredCache = new CacheGateInput(
            Now,
            LastModelRequestAt: Now.AddMinutes(-6),
            ModelOrSystemChanged: false,
            CurrentTokens: 10_000,
            ContextWindow: 200_000,
            LastReductionAt: Now.AddMinutes(-6));

        Assert.True(gate.ShouldRunAuto(expiredCache));
    }

    [Fact]
    public void ShouldRunAuto_NoModelRequestYet_IsCold()
    {
        var gate = new CacheAwareGate();
        var input = new CacheGateInput(
            Now,
            LastModelRequestAt: null,
            ModelOrSystemChanged: false,
            CurrentTokens: 0,
            ContextWindow: 200_000,
            LastReductionAt: null);

        Assert.True(gate.ShouldRunAuto(input));
    }

    [Fact]
    public void ShouldRunAuto_CustomTtl_IsRespected()
    {
        var gate = new CacheAwareGate(TimeSpan.FromSeconds(30));
        var within = new CacheGateInput(
            Now,
            LastModelRequestAt: Now.AddSeconds(-20),
            ModelOrSystemChanged: false,
            CurrentTokens: 100,
            ContextWindow: 200_000,
            LastReductionAt: null);
        var beyond = within with { LastModelRequestAt = Now.AddSeconds(-40) };

        Assert.False(gate.ShouldRunAuto(within));
        Assert.True(gate.ShouldRunAuto(beyond));
    }

    [Fact]
    public void MinReductionSavingTokens_Is8000()
    {
        Assert.Equal(8000, CacheAwareGate.MinReductionSavingTokens);
    }

    [Fact]
    public void ConstructorOptions_TtlAndMinSaving_OverrideDefaults()
    {
        var gate = new CacheAwareGate(TimeSpan.FromSeconds(30), minSavingTokens: 500);
        var input = new CacheGateInput(
            Now,
            LastModelRequestAt: null,
            ModelOrSystemChanged: true,
            CurrentTokens: 180_000,
            ContextWindow: 200_000,
            LastReductionAt: null,
            PlannedSavingsTokens: 600);
        Assert.True(gate.ShouldRunAuto(input));
        Assert.False(gate.ShouldRunAuto(input with { PlannedSavingsTokens = 499 }));

        var hot = new CacheGateInput(
            Now,
            LastModelRequestAt: Now.AddSeconds(-20),
            ModelOrSystemChanged: false,
            CurrentTokens: 100,
            ContextWindow: 200_000,
            LastReductionAt: null);
        Assert.False(gate.ShouldRunAuto(hot));
        Assert.True(gate.ShouldRunAuto(hot with { LastModelRequestAt = Now.AddSeconds(-40) }));
    }

    [Fact]
    public void ShouldRunAuto_PlannedSavingsBelowMinimum_SkipsEvenWhenCold()
    {
        var gate = new CacheAwareGate();
        var input = new CacheGateInput(
            Now,
            LastModelRequestAt: null,
            ModelOrSystemChanged: true,
            CurrentTokens: 180_000,
            ContextWindow: 200_000,
            LastReductionAt: null,
            PlannedSavingsTokens: CacheAwareGate.MinReductionSavingTokens - 1);

        Assert.False(gate.ShouldRunAuto(input));
        Assert.True(gate.ShouldRunAuto(input with { PlannedSavingsTokens = CacheAwareGate.MinReductionSavingTokens }));
    }

    [Fact]
    public void ShouldRunAuto_LowYieldGuard_ExpiresAfterTtl()
    {
        var gate = new CacheAwareGate();
        var withinTtl = new CacheGateInput(
            Now,
            LastModelRequestAt: Now.AddMinutes(-1),
            ModelOrSystemChanged: false,
            CurrentTokens: 10_000,
            ContextWindow: 200_000,
            LastReductionAt: Now.AddSeconds(-10),
            LastReductionSavedTokens: CacheAwareGate.MinReductionSavingTokens - 1);
        Assert.False(gate.ShouldRunAuto(withinTtl));

        var expired = withinTtl with
        {
            LastModelRequestAt = Now.AddMinutes(-10),
            LastReductionAt = Now.AddMinutes(-10),
        };
        Assert.True(gate.ShouldRunAuto(expired));
    }

    [Fact]
    public void CacheAwareGate_SmallPriorSavings_DoesNotLockOutModelSwitchOrNearLimit()
    {
        var gate = new CacheAwareGate();
        var baseInput = new CacheGateInput(
            Now,
            LastModelRequestAt: Now.AddSeconds(-10),
            ModelOrSystemChanged: false,
            CurrentTokens: 10_000,
            ContextWindow: 200_000,
            LastReductionAt: Now.AddSeconds(-10),
            LastReductionSavedTokens: 100);

        Assert.True(gate.ShouldRunAuto(baseInput with { ModelOrSystemChanged = true }));
        Assert.True(gate.ShouldRunAuto(baseInput with { CurrentTokens = 180_000 }));
    }
}
