using TerrariaFpsStub;
using Xunit;

namespace TerrariaFpsUnlocker.Tests;

public class GpuLightingMathTests
{
    [Fact]
    public void ComputeLightTransform_MapsTargetPixelsToLightMapUVs()
    {
        // Target is 2944x1824 px (184x114 tiles), positioned at world px (1600, 800) = tile (100, 50).
        // LightMap covers area (90, 40) with size 204x134 tiles.
        GpuLightingMath.ComputeLightTransform(
            2944, 1824, 1600f, 800f,
            90, 40, 204, 134,
            out float sx, out float sy, out float ox, out float oy);

        // At target UV (0, 0) -> world tile (100, 50) -> light tile (10, 10) -> UV (10/204, 10/134)
        Assert.Equal(10f / 204f, ox, 5);
        Assert.Equal(10f / 134f, oy, 5);
        // At target UV (1, 1) -> world tile (284, 164) -> light tile (194, 124) -> UV (194/204, 124/134)
        Assert.Equal(194f / 204f, sx + ox, 5);
        Assert.Equal(124f / 134f, sy + oy, 5);
    }

    [Fact]
    public void PackRgb_ClampsAndPacksAbgrForXnaColor()
    {
        Assert.Equal(0xFF000000u, GpuLightingMath.PackRgb(0f, 0f, 0f, 1f));
        Assert.Equal(0xFFFFFFFFu, GpuLightingMath.PackRgb(1.5f, 2f, 1f, 1f));
        // R=255, G=0, B=0 -> 0xFF0000FF (Color.Red in XNA RGBA/ABGR uint32)
        Assert.Equal(0xFF0000FFu, GpuLightingMath.PackRgb(1f, 0f, 0f, 1f));
        // Half brightness
        uint half = GpuLightingMath.PackRgb(1f, 1f, 1f, 0.5f);
        Assert.Equal(127u, half & 0xFFu);
        Assert.Equal(127u, (half >> 8) & 0xFFu);
        Assert.Equal(127u, (half >> 16) & 0xFFu);
        Assert.Equal(0xFFu, (half >> 24) & 0xFFu);
    }

    [Fact]
    public void ComputeScrollCopyPlan_HorizontalScrollProducesValidBlitAndRightStrip()
    {
        // Moving right by +64 px (4 tiles) on a 2048x1280 target
        ScrollCopyPlan plan = GpuLightingMath.ComputeScrollCopyPlan(
            1600f, 800f, 1664f, 800f,
            2048, 1280,
            fullFirstX: 103, fullLastXExclusive: 234,
            fullFirstY: 49, fullLastYExclusive: 132,
            marginTiles: 2, seamOverlapTiles: 0);

        Assert.True(plan.Valid);
        Assert.Equal(64, plan.SrcX);
        Assert.Equal(0, plan.DstX);
        Assert.Equal(0, plan.SrcY);
        Assert.Equal(0, plan.DstY);
        Assert.True(plan.CopyW > 1800 && plan.CopyW < 2048);
        Assert.Equal(1280, plan.CopyH);
        Assert.True(plan.HasStrip1);
        Assert.False(plan.HasStrip2);
        // Strip1 covers the newly exposed right edge up to fullLastXExclusive
        Assert.Equal(234, plan.Strip1X1);
        Assert.True(plan.Strip1X1 - plan.Strip1X0 <= 10);
    }

    [Fact]
    public void ComputeScrollCopyPlan_LargeJumpFallsBackToFullRebuild()
    {
        ScrollCopyPlan plan = GpuLightingMath.ComputeScrollCopyPlan(
            1600f, 800f, 5000f, 800f,
            2048, 1280,
            312, 442, 49, 132,
            marginTiles: 2, seamOverlapTiles: 0);

        Assert.False(plan.Valid);
    }

    [Fact]
    public void MergeMinRgb_BoostsChannelsPreservingAlphaAndHigherValues()
    {
        // Dark pixel with alpha 0xFF: (R=10, G=20, B=30, A=255)
        uint dark = 0xFF000000u | 10u | (20u << 8) | (30u << 16);

        // Spelunker floor (200, 170, 0) boosts R and G, keeps B=30 and A=255
        uint spel = GpuLightingMath.MergeMinRgb(dark, 200u, 170u, 0u);
        Assert.Equal(200u, spel & 0xFFu);
        Assert.Equal(170u, (spel >> 8) & 0xFFu);
        Assert.Equal(30u, (spel >> 16) & 0xFFu);
        Assert.Equal(0xFFu, (spel >> 24) & 0xFFu);

        // DangerSense floor (255, 50, 50) on top of Spelunker keeps G=170, boosts R=255 and B=50
        uint combo = GpuLightingMath.MergeMinRgb(spel, 255u, 50u, 50u);
        Assert.Equal(255u, combo & 0xFFu);
        Assert.Equal(170u, (combo >> 8) & 0xFFu);
        Assert.Equal(50u, (combo >> 16) & 0xFFu);
        Assert.Equal(0xFFu, (combo >> 24) & 0xFFu);

        // Values > 255 clamp cleanly without overflowing into adjacent channels
        uint clamped = GpuLightingMath.MergeMinRgb(0xAA000000u, 300u, 400u, 500u);
        Assert.Equal(0xAAFFFFFFu, clamped);
    }
}
