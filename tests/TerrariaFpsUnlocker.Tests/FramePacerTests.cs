using TerrariaFpsStub;
using Xunit;

namespace TerrariaFpsUnlocker.Tests;

public class FramePacerTests
{
    private const double TicksPerSecond = 10_000_000.0; // 10,000 ticks = 1 ms
    private const long TicksPerMs = 10_000;

    private static (FramePacer pacer, Func<long> getNow, Action<long> advance, List<int> sleeps) CreateFakePacer(long startTicks = 0)
    {
        long now = startTicks;
        var sleeps = new List<int>();
        var pacer = new FramePacer(
            TicksPerSecond,
            () => now,
            ms =>
            {
                sleeps.Add(ms);
                now += Math.Max(ms, 1) * TicksPerMs;
            },
            () => now += 100,
            _ => now += 100);

        return (pacer, () => now, dt => now += dt, sleeps);
    }

    [Fact]
    public void SteadyFastFrames_HoldExactTargetCadenceWithoutDrift()
    {
        var (pacer, getNow, advance, _) = CreateFakePacer();
        long frameDuration = (long)Math.Round(TicksPerSecond / 177.0);

        pacer.Pace(177);
        Assert.Equal(0, getNow());

        for (int i = 1; i <= 10; i++)
        {
            advance(2 * TicksPerMs);
            pacer.Pace(177);
            long expected = i * frameDuration;
            Assert.InRange(getNow(), expected, expected + 200);
        }
    }

    [Fact]
    public void MildLateFrame_ReanchorsAndDoesNotFireCatchUpBurst()
    {
        var (pacer, getNow, advance, _) = CreateFakePacer();
        long frameDuration = (long)Math.Round(TicksPerSecond / 177.0);

        pacer.Pace(177);

        // 9 ms frame (1.6x target) previously stayed under the 2x reset threshold and caused a catch-up burst.
        advance(9 * TicksPerMs);
        long afterSpike = getNow();
        pacer.Pace(177);
        Assert.Equal(afterSpike, getNow());

        advance(2 * TicksPerMs);
        pacer.Pace(177);
        long interval = getNow() - afterSpike;
        Assert.InRange(interval, frameDuration, frameDuration + 200);
    }

    [Fact]
    public void SleepOvershootPastNextFrame_ReanchorsWithoutDebt()
    {
        long now = 0;
        long frameDuration = (long)Math.Round(TicksPerSecond / 177.0);
        bool firstSleep = true;

        var pacer = new FramePacer(
            TicksPerSecond,
            () => now,
            ms =>
            {
                if (firstSleep)
                {
                    firstSleep = false;
                    now += 15 * TicksPerMs;
                }
                else
                {
                    now += Math.Max(ms, 1) * TicksPerMs;
                }
            },
            () => now += 100,
            _ => now += 100);

        pacer.Pace(177);
        now += 2 * TicksPerMs;
        pacer.Pace(177);
        long afterOvershoot = now;

        now += 2 * TicksPerMs;
        pacer.Pace(177);
        long nextInterval = now - afterOvershoot;
        Assert.InRange(nextInterval, frameDuration, frameDuration + 200);
    }

    [Fact]
    public void TargetFpsIncrease_ClampsRemainingWaitImmediately()
    {
        var (pacer, getNow, advance, _) = CreateFakePacer();
        long fastDuration = (long)Math.Round(TicksPerSecond / 177.0);

        pacer.Pace(30);
        advance(2 * TicksPerMs);

        long beforeSwitch = getNow();
        pacer.Pace(177);
        long waited = getNow() - beforeSwitch;
        Assert.InRange(waited, fastDuration, fastDuration + 200);
    }

    [Fact]
    public void UncappedTarget_ResetsDeadlineAndNeverWaits()
    {
        var (pacer, getNow, advance, sleeps) = CreateFakePacer();
        pacer.Pace(177);
        advance(1 * TicksPerMs);
        pacer.Pace(0);
        Assert.Equal(1 * TicksPerMs, getNow());
        Assert.Empty(sleeps);

        advance(1 * TicksPerMs);
        pacer.Pace(177);
        Assert.Equal(2 * TicksPerMs, getNow());
        Assert.Empty(sleeps);
    }
}
