using System.Collections.Generic;
using TerrariaFpsStub;
using Xunit;

namespace TerrariaFpsUnlocker.Tests;

public class NatureBatchPartitionerTests
{
    private readonly struct TestEntry
    {
        public readonly int Id;
        public readonly bool IsGlowMask;

        public TestEntry(int id, bool isGlowMask)
        {
            Id = id;
            IsGlowMask = isGlowMask;
        }
    }

    [Fact]
    public void Partition_NullOrEmptyOrSingle_ReturnsZero()
    {
        var p = new NatureEntryPartitioner<TestEntry>(e => e.IsGlowMask);

        Assert.Equal(0, p.Partition(null));
        Assert.Equal(0, p.Partition(new List<TestEntry>()));
        Assert.Equal(0, p.Partition(new List<TestEntry> { new(1, false) }));
        Assert.Equal(0, p.Partition(new List<TestEntry> { new(1, true) }));
    }

    [Fact]
    public void Partition_NoGlowMasks_LeavesListUntouched()
    {
        var p = new NatureEntryPartitioner<TestEntry>(e => e.IsGlowMask);
        var entries = new List<TestEntry>
        {
            new(1, false),
            new(2, false),
            new(3, false)
        };

        int moved = p.Partition(entries);

        Assert.Equal(0, moved);
        Assert.Equal(new[] { 1, 2, 3 }, entries.ConvertAll(e => e.Id));
    }

    [Fact]
    public void Partition_AlreadyPartitioned_ReturnsZeroAndPreservesOrder()
    {
        var p = new NatureEntryPartitioner<TestEntry>(e => e.IsGlowMask);
        var entries = new List<TestEntry>
        {
            new(1, false),
            new(2, false),
            new(10, true),
            new(11, true)
        };

        int moved = p.Partition(entries);

        Assert.Equal(0, moved);
        Assert.Equal(new[] { 1, 2, 10, 11 }, entries.ConvertAll(e => e.Id));
    }

    [Fact]
    public void Partition_AlternatingAshVines_GroupsBaseThenGlowPreservingRelativeOrder()
    {
        var p = new NatureEntryPartitioner<TestEntry>(e => e.IsGlowMask, initialCapacity: 2);
        var entries = new List<TestEntry>
        {
            new(1, false),
            new(101, true),
            new(2, false),
            new(102, true),
            new(3, false),
            new(103, true),
            new(4, false),
            new(104, true)
        };

        int moved = p.Partition(entries);

        Assert.Equal(4, moved);
        Assert.Equal(new[] { 1, 2, 3, 4, 101, 102, 103, 104 }, entries.ConvertAll(e => e.Id));
        for (int i = 0; i < 4; i++) Assert.False(entries[i].IsGlowMask);
        for (int i = 4; i < 8; i++) Assert.True(entries[i].IsGlowMask);
    }

    [Fact]
    public void Partition_LeadingGlowMaskAndReuseAcrossFrames_WorksWithoutCrossFrameLeak()
    {
        var p = new NatureEntryPartitioner<TestEntry>(e => e.IsGlowMask, initialCapacity: 4);

        var frame1 = new List<TestEntry>
        {
            new(90, true),
            new(1, false),
            new(91, true),
            new(2, false),
            new(3, false)
        };
        Assert.Equal(2, p.Partition(frame1));
        Assert.Equal(new[] { 1, 2, 3, 90, 91 }, frame1.ConvertAll(e => e.Id));

        var frame2 = new List<TestEntry>
        {
            new(10, false),
            new(200, true),
            new(11, false)
        };
        Assert.Equal(1, p.Partition(frame2));
        Assert.Equal(new[] { 10, 11, 200 }, frame2.ConvertAll(e => e.Id));
    }
}
