using TerrariaFpsStub;
using Xunit;

namespace TerrariaFpsUnlocker.Tests;

public class TextLayoutCacheTests
{
    [Fact]
    public void MeasureCache_MissThenHit_TracksCountersAndValues()
    {
        var cache = new TextLayoutCache(512);

        Assert.False(cache.TryGetMeasure(0, "HP: 500/500", out float w, out float h));
        Assert.Equal(0, cache.MeasureHits);
        Assert.Equal(1, cache.MeasureMisses);

        cache.StoreMeasure(0, "HP: 500/500", 84.5f, 22f);

        Assert.True(cache.TryGetMeasure(0, "HP: 500/500", out w, out h));
        Assert.Equal(84.5f, w);
        Assert.Equal(22f, h);
        Assert.Equal(1, cache.MeasureHits);
        Assert.Equal(1, cache.MeasureMisses);
    }

    [Fact]
    public void MeasureCache_DifferentiatesByFontIdAndExactOrdinalString()
    {
        var cache = new TextLayoutCache(512);

        cache.StoreMeasure(0, "Terraria", 60f, 20f);
        cache.StoreMeasure(1, "Terraria", 120f, 40f);
        cache.StoreMeasure(0, "terraria", 58f, 20f);

        Assert.True(cache.TryGetMeasure(0, "Terraria", out float w0, out float h0));
        Assert.Equal(60f, w0);
        Assert.Equal(20f, h0);

        Assert.True(cache.TryGetMeasure(1, "Terraria", out float w1, out float h1));
        Assert.Equal(120f, w1);
        Assert.Equal(40f, h1);

        Assert.True(cache.TryGetMeasure(0, "terraria", out float w2, out float h2));
        Assert.Equal(58f, w2);
        Assert.Equal(20f, h2);

        // Distinct string instance with identical content still hits
        string freshCopy = new string("Terraria".ToCharArray());
        Assert.True(cache.TryGetMeasure(0, freshCopy, out float wCopy, out float hCopy));
        Assert.Equal(60f, wCopy);
        Assert.Equal(20f, hCopy);
    }

    [Fact]
    public void MeasureCache_EvictsLeastRecentlyUsedInSmallTable()
    {
        // 4 entries = 2 sets x 2 ways -> inserting 20 distinct strings forces eviction without corruption
        var cache = new TextLayoutCache(4);

        for (int i = 0; i < 20; i++)
        {
            cache.StoreMeasure(0, "Line_" + i, i * 10f, 20f);
        }

        // Every surviving hit must return the exact stored width for that key (no collision mismatch)
        int hits = 0;
        for (int i = 0; i < 20; i++)
        {
            if (cache.TryGetMeasure(0, "Line_" + i, out float w, out float h))
            {
                Assert.Equal(i * 10f, w);
                Assert.Equal(20f, h);
                hits++;
            }
        }

        Assert.InRange(hits, 1, 4);
    }

    [Fact]
    public void MeasureCache_IgnoresInvalidOrOversizedInputs()
    {
        var cache = new TextLayoutCache(64);
        string huge = new string('x', TextLayoutCache.MaxCachedTextLength + 1);

        cache.StoreMeasure(-1, "abc", 10f, 10f);
        cache.StoreMeasure(0, "", 10f, 10f);
        cache.StoreMeasure(0, null, 10f, 10f);
        cache.StoreMeasure(0, huge, 10f, 10f);

        Assert.False(cache.TryGetMeasure(-1, "abc", out _, out _));
        Assert.False(cache.TryGetMeasure(0, "", out _, out _));
        Assert.False(cache.TryGetMeasure(0, null, out _, out _));
        Assert.False(cache.TryGetMeasure(0, huge, out _, out _));
        Assert.Equal(0, cache.MeasureHits);
        Assert.Equal(0, cache.MeasureMisses);
    }

    [Fact]
    public void StringSizeCache_DifferentiatesFontScaleMaxWidthAndColorTags()
    {
        var cache = new TextLayoutCache(512);
        const string text = "[c/FF0000:Legendary] Zenith";

        Assert.False(cache.TryGetStringSize(0, text, 1f, 1f, -1f, out _, out _));
        Assert.Equal(1, cache.SizeMisses);

        cache.StoreStringSize(0, text, 1f, 1f, -1f, 140f, 24f);
        cache.StoreStringSize(0, text, 1.25f, 1.25f, -1f, 175f, 30f);
        cache.StoreStringSize(0, text, 1f, 1f, 100f, 96f, 48f);
        cache.StoreStringSize(1, text, 1f, 1f, -1f, 210f, 36f);

        Assert.True(cache.TryGetStringSize(0, text, 1f, 1f, -1f, out float w0, out float h0));
        Assert.Equal(140f, w0);
        Assert.Equal(24f, h0);

        Assert.True(cache.TryGetStringSize(0, text, 1.25f, 1.25f, -1f, out float w1, out float h1));
        Assert.Equal(175f, w1);
        Assert.Equal(30f, h1);

        Assert.True(cache.TryGetStringSize(0, text, 1f, 1f, 100f, out float w2, out float h2));
        Assert.Equal(96f, w2);
        Assert.Equal(48f, h2);

        Assert.True(cache.TryGetStringSize(1, text, 1f, 1f, -1f, out float w3, out float h3));
        Assert.Equal(210f, w3);
        Assert.Equal(36f, h3);

        // Different maxWidth or NaN misses cleanly
        Assert.False(cache.TryGetStringSize(0, text, 1f, 1f, 200f, out _, out _));
        Assert.False(cache.TryGetStringSize(0, text, float.NaN, 1f, -1f, out _, out _));
    }

    [Theory]
    [InlineData("Plain HUD text 123", true)]
    [InlineData("[Shift] Quick Trash", true)]
    [InlineData("[c/FF0000:Boss] defeated!", true)]
    [InlineData("[C/00FF00:Green] and [n:Guide]", true)]
    [InlineData("[color/FF0000:Red]", true)]
    [InlineData("Press [g:0] to open", false)]
    [InlineData("Loot: [i:4956] Zenith", false)]
    [InlineData("Unlocked [a:TIMBER]", false)]
    [InlineData("Mixed [c/FF0000:Red] [g:1]", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsCacheableSizeText_AllowsPlainAndStaticTagsRejectsDynamicTags(string? text, bool expected)
    {
        Assert.Equal(expected, TextLayoutCache.IsCacheableSizeText(text));
    }

    [Fact]
    public void ClearAndResetStats_WorkIndependently()
    {
        var cache = new TextLayoutCache(64);
        cache.StoreMeasure(0, "Buff", 32f, 18f);
        cache.StoreStringSize(0, "Buff", 1f, 1f, -1f, 32f, 18f);

        Assert.True(cache.TryGetMeasure(0, "Buff", out _, out _));
        Assert.True(cache.TryGetStringSize(0, "Buff", 1f, 1f, -1f, out _, out _));
        Assert.Equal(1, cache.MeasureHits);
        Assert.Equal(1, cache.SizeHits);

        // ResetStats zeroes counters but preserves entries
        cache.ResetStats();
        Assert.Equal(0, cache.MeasureHits);
        Assert.Equal(0, cache.MeasureMisses);
        Assert.Equal(0, cache.SizeHits);
        Assert.Equal(0, cache.SizeMisses);
        Assert.True(cache.TryGetMeasure(0, "Buff", out _, out _));
        Assert.True(cache.TryGetStringSize(0, "Buff", 1f, 1f, -1f, out _, out _));

        // Clear removes entries
        cache.Clear();
        Assert.False(cache.TryGetMeasure(0, "Buff", out _, out _));
        Assert.False(cache.TryGetStringSize(0, "Buff", 1f, 1f, -1f, out _, out _));
    }
}
