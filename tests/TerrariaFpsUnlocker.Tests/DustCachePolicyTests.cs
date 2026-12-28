using TerrariaFpsStub;
using Xunit;

namespace TerrariaFpsUnlocker.Tests;

public class DustCachePolicyTests
{
    [Fact]
    public void CanReplay_ReturnsTrue_OnSameTickWithSmallCameraMove()
    {
        bool ok = DustCachePolicy.CanReplay(
            cacheValid: true, isInMenu: false,
            cachedTick: 100u, currentTick: 100u,
            cachedWidth: 2560, cachedHeight: 1440,
            currentWidth: 2560, currentHeight: 1440,
            cachedGeneration: 1, currentGeneration: 1,
            cachedScreenX: 1000f, cachedScreenY: 500f,
            currentScreenX: 1012.5f, currentScreenY: 498.2f);

        Assert.True(ok);
    }

    [Fact]
    public void CanReplay_ReturnsFalse_WhenTickAdvancesOrCameraTeleportsOrContextChanges()
    {
        // Tick advanced
        Assert.False(DustCachePolicy.CanReplay(
            true, false, 100u, 101u, 2560, 1440, 2560, 1440, 1, 1, 1000f, 500f, 1000f, 500f));

        // Teleport / large camera jump > 96 px
        Assert.False(DustCachePolicy.CanReplay(
            true, false, 100u, 100u, 2560, 1440, 2560, 1440, 1, 1, 1000f, 500f, 1120f, 500f));

        // Resolution changed
        Assert.False(DustCachePolicy.CanReplay(
            true, false, 100u, 100u, 2560, 1440, 1920, 1080, 1, 1, 1000f, 500f, 1000f, 500f));

        // Graphics device generation changed
        Assert.False(DustCachePolicy.CanReplay(
            true, false, 100u, 100u, 2560, 1440, 2560, 1440, 1, 2, 1000f, 500f, 1000f, 500f));

        // In game menu
        Assert.False(DustCachePolicy.CanReplay(
            true, true, 100u, 100u, 2560, 1440, 2560, 1440, 1, 1, 1000f, 500f, 1000f, 500f));
    }

    [Fact]
    public void MaxCachedSprites_StaysAddressableBySigned16BitIndices()
    {
        Assert.InRange(DustCachePolicy.MaxCachedSprites * 4 - 1, 0, short.MaxValue);
    }
}
