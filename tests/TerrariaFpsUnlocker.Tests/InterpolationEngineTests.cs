using TerrariaFpsStub;
using Xunit;

namespace TerrariaFpsUnlocker.Tests;

public class InterpolationEngineTests
{
    [Theory]
    [InlineData(0f, 0f)]
    [InlineData(0.5f, 0.5f)]
    [InlineData(-0.5f, -0.5f)]
    [InlineData(1f, 1f)]
    [InlineData(-1f, -1f)]
    [InlineData(1.5f, -0.5f)] // 3π/2 wraps to -π/2
    [InlineData(-1.5f, 0.5f)] // -3π/2 wraps to π/2
    [InlineData(2.5f, 0.5f)] // 5π/2 wraps to π/2
    [InlineData(-2.5f, -0.5f)] // -5π/2 wraps to -π/2
    [InlineData(1.9f, -0.1f)] // just past π wraps to a small negative angle
    [InlineData(-1.9f, 0.1f)] // just past -π wraps to a small positive angle
    public void WrapAngle_NormalizesToPrincipalRange(float input, float expected)
    {
        float actual = InterpolationEngine.WrapAngle(input * MathF.PI);

        Assert.InRange(actual, -MathF.PI - 1e-4f, MathF.PI + 1e-4f);
        Assert.Equal(expected * MathF.PI, actual, 4);
    }

    [Fact]
    public void WrapAngle_KeepsBoundaryAngles()
    {
        Assert.Equal(MathF.PI, InterpolationEngine.WrapAngle(MathF.PI), 4);
        Assert.Equal(-MathF.PI, InterpolationEngine.WrapAngle(-MathF.PI), 4);
    }
}
