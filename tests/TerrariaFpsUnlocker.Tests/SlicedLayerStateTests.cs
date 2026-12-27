using TerrariaFpsStub;
using Xunit;

namespace TerrariaFpsUnlocker.Tests;

public class SlicedLayerStateTests
{
    private static (LayerDirtyFlag dirty, SlicedLayerState state) CreateLayer()
    {
        var dirty = new LayerDirtyFlag();
        var state = new SlicedLayerState(dirty) { BufferA = new object(), BufferB = new object() };
        return (dirty, state);
    }

    [Fact]
    public void EditDuringSlicedRedraw_StillDirtyAfterCommit()
    {
        var (dirty, state) = CreateLayer();

        state.BeginJob(state.BufferA, isAlbedo: true, sliceCount: 3);
        state.SliceIndex = 1;
        dirty.Mark(); // Block placed in rows the first slice already drew.
        state.SliceIndex = 3;
        state.CompleteJob();

        Assert.True(dirty.IsDirty);

        // The follow-up redraw picks the edit up and leaves the layer clean.
        state.BeginJob(state.BufferB, isAlbedo: true, sliceCount: 3);
        state.CompleteJob();
        Assert.False(dirty.IsDirty);
    }

    [Fact]
    public void EditBeforeRedraw_IsConsumedByCommit()
    {
        var (dirty, state) = CreateLayer();
        dirty.Mark();
        state.BeginJob(state.BufferA, isAlbedo: true, sliceCount: 2);
        Assert.False(dirty.IsDirty);
        state.CompleteJob();
        Assert.False(dirty.IsDirty);
    }

    [Fact]
    public void AbortedRedraw_RestoresDirtyFlag()
    {
        var (dirty, state) = CreateLayer();
        state.BeginJob(state.BufferA, isAlbedo: true, sliceCount: 3);
        state.ResetJob();
        Assert.True(dirty.IsDirty);
        Assert.False(state.Active);

        state.BeginJob(state.BufferA, isAlbedo: true, sliceCount: 3);
        state.DisposeBuffers(keepTarget: null); // Resize / device loss mid-job.
        Assert.True(dirty.IsDirty);
    }

    [Fact]
    public void ResetWithoutActiveJob_LeavesCleanLayerClean()
    {
        var (dirty, state) = CreateLayer();
        state.BeginJob(state.BufferA, isAlbedo: true, sliceCount: 2);
        state.CompleteJob();
        state.ResetJob();
        Assert.False(dirty.IsDirty);
    }

    [Fact]
    public void BeginJob_StagesIntoTheBufferNotOnScreen()
    {
        var (_, state) = CreateLayer();
        state.BeginJob(state.BufferA, isAlbedo: false, sliceCount: 2);
        Assert.Same(state.BufferB, state.StagingTarget);
        state.CompleteJob();
        state.BeginJob(state.BufferB, isAlbedo: false, sliceCount: 2);
        Assert.Same(state.BufferA, state.StagingTarget);
    }
}
