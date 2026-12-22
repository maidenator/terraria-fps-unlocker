using unlockfps_terraria.Utility;
using Xunit;

namespace TerrariaFpsUnlocker.Tests;

public class GpuDetectorTests
{
    [Fact]
    public void IsNvidiaAdapterList_DetectsAttachedNvidiaGpu()
    {
        var adapters = new[]
        {
            ("NVIDIA GeForce RTX 3060", true, false),
            ("Microsoft Basic Display Driver", false, false)
        };
        Assert.True(GpuDetector.IsNvidiaAdapterList(adapters));
    }

    [Fact]
    public void IsNvidiaAdapterList_ReturnsFalseForAmdAndIntel()
    {
        var adapters = new[]
        {
            ("AMD Radeon RX 6700 XT", true, false),
            ("Intel(R) UHD Graphics 770", true, false)
        };
        Assert.False(GpuDetector.IsNvidiaAdapterList(adapters));
    }

    [Fact]
    public void IsNvidiaAdapterList_IgnoresMirrorDriversAndUnattachedWhenAttachedExists()
    {
        var adapters = new[]
        {
            ("AMD Radeon RX 7800 XT", true, false),
            ("NVIDIA Virtual Mirror Driver", true, true),
            ("NVIDIA GeForce GTX 1060", false, false)
        };
        Assert.False(GpuDetector.IsNvidiaAdapterList(adapters));
    }

    [Fact]
    public void IsNvidiaAdapterList_FallsBackToUnattachedWhenNoneAttached()
    {
        var adapters = new[]
        {
            ("NVIDIA GeForce RTX 4070", false, false)
        };
        Assert.True(GpuDetector.IsNvidiaAdapterList(adapters));
    }

    [Fact]
    public void IsNvidiaAdapterList_EmptyListReturnsFalse()
    {
        Assert.False(GpuDetector.IsNvidiaAdapterList(Array.Empty<(string, bool, bool)>()));
    }
}
