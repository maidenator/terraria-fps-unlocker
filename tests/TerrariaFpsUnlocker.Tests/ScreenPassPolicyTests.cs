using TerrariaFpsStub;
using Xunit;

namespace TerrariaFpsUnlocker.Tests;

public class ScreenPassPolicyTests
{
    [Theory]
    [InlineData(false, false, false, false)]
    [InlineData(false, true, true, false)]
    [InlineData(true, false, false, false)] // Underground / Cavern / Hell -> skip capture
    [InlineData(true, true, false, true)]   // Menu -> allow capture
    [InlineData(true, false, true, true)]   // Surface -> allow capture
    public void ShouldCaptureForSunlight_GatesUndergroundAndHell(
        bool fgSun, bool gameMenu, bool surfaceBg, bool expected)
    {
        Assert.Equal(expected, ScreenPassPolicy.ShouldCaptureForSunlight(fgSun, gameMenu, surfaceBg));
    }

    [Fact]
    public void CanBypassSwapTarget_OnlyTrueForCleanBackbufferZeroFilterFrame()
    {
        Assert.True(ScreenPassPolicy.CanBypassSwapTarget(
            captureThisFrame: true,
            isBackbufferTarget: true,
            activeFilterCount: 0,
            gravDir: 1f,
            viewEffects: 0,
            hasSkyTarget: true,
            hasScreenTarget: true));

        // Any active filter -> must use vanilla FilterManager pipeline
        Assert.False(ScreenPassPolicy.CanBypassSwapTarget(true, true, 1, 1f, 0, true, true));
        // Off-screen capture (CaptureManager) -> must use vanilla
        Assert.False(ScreenPassPolicy.CanBypassSwapTarget(true, false, 0, 1f, 0, true, true));
        // Inverted gravity -> must use vanilla
        Assert.False(ScreenPassPolicy.CanBypassSwapTarget(true, true, 0, -1f, 0, true, true));
        // Non-zero SpriteEffects -> must use vanilla
        Assert.False(ScreenPassPolicy.CanBypassSwapTarget(true, true, 0, 1f, 2, true, true));
        // Not capturing / missing targets -> must use vanilla
        Assert.False(ScreenPassPolicy.CanBypassSwapTarget(false, true, 0, 1f, 0, true, true));
        Assert.False(ScreenPassPolicy.CanBypassSwapTarget(true, true, 0, 1f, 0, false, true));
        Assert.False(ScreenPassPolicy.CanBypassSwapTarget(true, true, 0, 1f, 0, true, false));
    }

    [Fact]
    public void ShouldUpdateSunVisibility_ThrottlesTo30HzWhenValidAndUpToDate()
    {
        const long freq = 10_000_000L; // 10 MHz (1 ms = 10,000 ticks)
        var policy = new ScreenPassPolicy(freq, sunVisibilityHz: 30.0);

        // First call always runs
        Assert.True(policy.ShouldUpdateSunVisibility(1_000_000, true, true, true, true, false));

        // 10 ms later (< 33.3 ms) -> skipped
        Assert.False(policy.ShouldUpdateSunVisibility(1_100_000, true, true, true, true, false));

        // 25 ms later (< 33.3 ms) -> still skipped
        Assert.False(policy.ShouldUpdateSunVisibility(1_250_000, true, true, true, true, false));

        // 34 ms later (>= 33.3 ms) -> runs
        Assert.True(policy.ShouldUpdateSunVisibility(1_340_000, true, true, true, true, false));

        // Immediately after, if targets are lost or stale -> runs immediately
        Assert.True(policy.ShouldUpdateSunVisibility(1_350_000, true, true, targetUpToDate: false, targetsValid: true, false));
        Assert.True(policy.ShouldUpdateSunVisibility(1_360_000, true, true, targetUpToDate: true, targetsValid: false, false));

        // Null bigTarget (underground) -> lets vanilla run immediately and resets throttle
        Assert.True(policy.ShouldUpdateSunVisibility(1_370_000, hasBigTarget: false, true, true, true, false));
        Assert.True(policy.ShouldUpdateSunVisibility(1_380_000, hasBigTarget: true, true, true, true, false));
    }
}
