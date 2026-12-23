#nullable disable
using System;
using System.Runtime.ExceptionServices;
using System.Threading;

namespace TerrariaFpsStub
{
    // WorldSceneLayerTarget.UpdateContent restores targets, zoom and screen geometry
    // AFTER calling its delegate, not in a finally. Let it unwind normally before
    // reporting the original exception. One cached callback on the draw thread.
    internal sealed class LayerDraw
    {
        private readonly Action _callback;
        private Action _draw;
        private ExceptionDispatchInfo _failure;

        internal LayerDraw() { _callback = Draw; }

        internal void Run(Action<object, Action> update, object layer, Action draw)
        {
            if (_draw != null) throw new InvalidOperationException("Nested world layer update.");
            _draw = draw;
            try
            {
                update(layer, _callback);
                _failure?.Throw();
            }
            finally { _draw = null; _failure = null; }
        }

        private void Draw()
        {
            try { _draw(); }
            catch (Exception ex) { _failure = ExceptionDispatchInfo.Capture(ex); }
        }
    }

    // Device callbacks only invalidate work. All resource changes happen on the draw thread.
    internal sealed class GraphicsRecoveryController
    {
        private int _generation, _accepted, _healthy, _failures;
        private volatile bool _resetting;
        private object _layer;
        public bool Rebuilding { get; private set; }
        public bool Validating { get; private set; }
        public bool Disabled { get; private set; }
        internal int Generation => Volatile.Read(ref _generation);
        public bool Stale => Generation != _accepted;
        public bool Resetting => _resetting;
        public bool IsRecovering => _resetting || Rebuilding || Validating;
        public void Invalidate() => Interlocked.Increment(ref _generation);

        public void DeviceChanged(bool resetting)
        {
            _resetting = resetting;
            Invalidate();
        }

        public void ObserveLayer(object layer)
        {
            // Main.InitTargets replaces all world layers together, even for same-size resets.
            if (_layer != null && !ReferenceEquals(_layer, layer)) Invalidate();
            _layer = layer;
        }

        public bool BeginRecovery()
        {
            int generation = Volatile.Read(ref _generation);
            if (_resetting || generation == _accepted) return false;
            _accepted = generation;
            _healthy = 0;
            Validating = false;
            Rebuilding = true;
            return true;
        }

        public void Rebuilt()
        {
            Rebuilding = false;
            Validating = true;
        }

        public bool CompleteFrame()
        {
            if (!Validating || Stale || _resetting || ++_healthy < 2) return false;
            Validating = false;
            _failures = 0;
            return true;
        }

        public void Failed()
        {
            if (++_failures >= 2) Disabled = true;
            // Never loop on a failed recovery draw. Let the game manage its own targets
            // next frame rather than trying the same rebuild indefinitely.
            if (Disabled && Rebuilding)
            {
                Rebuilding = false;
                return;
            }
            Invalidate();
        }
    }
}
