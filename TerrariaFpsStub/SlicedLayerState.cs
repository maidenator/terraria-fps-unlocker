using System;

#nullable disable

namespace TerrariaFpsStub
{
    /// <summary>
    /// Tracks world edits against a layer redraw that can span several frames. The flag is cleared
    /// when a redraw starts, so an edit made while it runs survives the commit and causes another redraw.
    /// </summary>
    internal sealed class LayerDirtyFlag
    {
        private volatile bool _dirty = true;

        public bool IsDirty => _dirty;
        public void Mark() => _dirty = true;
        public void BeginRedraw() => _dirty = false;
    }

    /// <summary>Double-buffered target plus the progress of the sliced redraw writing to it.</summary>
    internal sealed class SlicedLayerState
    {
        private readonly LayerDirtyFlag _dirty;

        public object BufferA;
        public object BufferB;
        public object OriginalTarget;
        public int Width;
        public int Height;

        public bool Active;
        public bool IsAlbedoJob;
        public int SliceIndex;
        public int SliceCount;
        public float AnchorScreenX = 0f;
        public float AnchorScreenY = 0f;
        public float AnchorTargetX = 0f;
        public float AnchorTargetY = 0f;
        public object StagingTarget;

        public SlicedLayerState(LayerDirtyFlag dirty = null)
        {
            _dirty = dirty;
        }

        public void BeginJob(object currentTarget, bool isAlbedo, int sliceCount)
        {
            StagingTarget = ReferenceEquals(currentTarget, BufferA) ? BufferB : BufferA;
            Active = true;
            IsAlbedoJob = isAlbedo;
            SliceIndex = 0;
            SliceCount = sliceCount;
            _dirty?.BeginRedraw();
        }

        /// <summary>Ends a job whose staging target was committed.</summary>
        public void CompleteJob() => ClearJob();

        /// <summary>Drops any unfinished job. Edits it had picked up were never shown, so the layer is dirty again.</summary>
        public void ResetJob()
        {
            if (Active) _dirty?.Mark();
            ClearJob();
        }

        private void ClearJob()
        {
            Active = false;
            IsAlbedoJob = false;
            SliceIndex = 0;
            SliceCount = 0;
            StagingTarget = null;
        }

        public void DisposeBuffers(object keepTarget)
        {
            ResetJob();
            TryDisposeIfNot(BufferA, keepTarget);
            TryDisposeIfNot(BufferB, keepTarget);
            BufferA = null;
            BufferB = null;
            OriginalTarget = null;
            Width = 0;
            Height = 0;
        }

        private static void TryDisposeIfNot(object rt, object keep)
        {
            if (rt == null || ReferenceEquals(rt, keep)) return;
            try { if (rt is IDisposable d) d.Dispose(); } catch { }
        }
    }
}
