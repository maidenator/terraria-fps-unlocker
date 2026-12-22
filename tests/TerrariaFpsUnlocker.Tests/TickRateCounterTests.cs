using TerrariaFpsStub;
using Xunit;

namespace TerrariaFpsUnlocker.Tests;

public class TickRateCounterTests
{
    [Fact]
    public void NormalTicks_ResetAndUnsignedWrapNeverProduceHugeRates()
    {
        var counter = new TickRateCounter(); counter.ObserveContext(false,false);
        Assert.Equal(0,counter.Sample(true,100,.25));
        Assert.Equal(60,counter.Sample(true,115,.25));
        Assert.Equal(0,counter.Sample(true,0,.25));
        Assert.Equal(60,counter.Sample(true,15,.25));
        counter.Reset(); counter.ObserveContext(false,false);
        Assert.Equal(0,counter.Sample(true,uint.MaxValue-1,.25));
        Assert.Equal(0,counter.Sample(true,1,.25));
        Assert.Equal(60,counter.Sample(true,16,.25));
    }

    [Fact]
    public void FailedRead_DropsBaselineAndDoesNotCountTheRecoveryGap()
    {
        var counter = new TickRateCounter(); counter.ObserveContext(false,false);
        counter.Sample(true,100,.25);
        Assert.Equal(0,counter.Sample(false,0,.25));
        Assert.Equal(0,counter.Sample(true,130,.25));
        Assert.Equal(60,counter.Sample(true,145,.25));
    }

    [Fact]
    public void MenuRoundTripAndSplash_InvalidateEvenBetweenReports()
    {
        var counter = new TickRateCounter(); counter.ObserveContext(false,false);
        counter.Sample(true,100,.25);
        counter.ObserveContext(true,false); counter.ObserveContext(false,false);
        Assert.Equal(0,counter.Sample(true,1000,.25));
        Assert.Equal(60,counter.Sample(true,1015,.25));
        counter.ObserveContext(false,true);
        Assert.Equal(0,counter.Sample(true,1020,.25));
        counter.ObserveContext(false,false);
        Assert.Equal(0,counter.Sample(true,1040,.25));
        counter.ObserveContext(true,false);
        Assert.Equal(0,counter.Sample(true,1050,.25));
    }

    [Theory]
    [InlineData(0)] [InlineData(-1)] [InlineData(double.NaN)] [InlineData(double.PositiveInfinity)]
    public void InvalidElapsed_DropsBaseline(double elapsed)
    {
        var counter = new TickRateCounter(); counter.ObserveContext(false,false);
        counter.Sample(true,100,.25);
        Assert.Equal(0,counter.Sample(true,115,elapsed));
        Assert.Equal(0,counter.Sample(true,130,.25));
    }
}
