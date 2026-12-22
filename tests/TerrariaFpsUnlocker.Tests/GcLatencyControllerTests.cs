using System.Runtime;
using TerrariaFpsStub;
using Xunit;

namespace TerrariaFpsUnlocker.Tests;

public class GcLatencyControllerTests
{
    [Fact]
    public void Update_SwitchesToSustainedLowLatencyInWorldAndRestoresOnMenuOrUnfocus()
    {
        GCLatencyMode mode = GCLatencyMode.Interactive;
        int writes = 0;
        var ctrl = new GcLatencyController(() => mode, m => { mode = m; writes++; });

        // Title / splash: stays Interactive, no writes
        ctrl.Update(inWorld: false, isFocused: true, inSplash: true);
        Assert.Equal(GCLatencyMode.Interactive, mode);
        Assert.False(ctrl.IsLowLatencyActive);
        Assert.Equal(0, writes);

        // Enter world while focused -> SustainedLowLatency
        ctrl.Update(inWorld: true, isFocused: true, inSplash: false);
        Assert.Equal(GCLatencyMode.SustainedLowLatency, mode);
        Assert.True(ctrl.IsLowLatencyActive);
        Assert.Equal(1, writes);

        // Steady-state calls do not re-write GCSettings
        ctrl.Update(inWorld: true, isFocused: true, inSplash: false);
        Assert.Equal(1, writes);

        // Alt-tab -> restores Interactive
        ctrl.Update(inWorld: true, isFocused: false, inSplash: false);
        Assert.Equal(GCLatencyMode.Interactive, mode);
        Assert.False(ctrl.IsLowLatencyActive);
        Assert.Equal(2, writes);

        // Refocus -> SustainedLowLatency again
        ctrl.Update(inWorld: true, isFocused: true, inSplash: false);
        Assert.Equal(GCLatencyMode.SustainedLowLatency, mode);
        Assert.True(ctrl.IsLowLatencyActive);

        // Return to menu -> restores Interactive
        ctrl.Update(inWorld: false, isFocused: true, inSplash: false);
        Assert.Equal(GCLatencyMode.Interactive, mode);
        Assert.False(ctrl.IsLowLatencyActive);
    }

    [Fact]
    public void Update_DisablesCleanlyIfSetterThrows()
    {
        var ctrl = new GcLatencyController(
            () => GCLatencyMode.Interactive,
            _ => throw new System.InvalidOperationException("unsupported"));

        ctrl.Update(inWorld: true, isFocused: true, inSplash: false);
        Assert.False(ctrl.IsLowLatencyActive);
        // Subsequent calls remain no-ops
        ctrl.Update(inWorld: true, isFocused: true, inSplash: false);
        Assert.False(ctrl.IsLowLatencyActive);
    }
}
