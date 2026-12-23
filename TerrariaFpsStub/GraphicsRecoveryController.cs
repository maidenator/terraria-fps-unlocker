#nullable disable
using System.Threading;

namespace TerrariaFpsStub
{
    // Device callbacks only invalidate work. All resource changes happen on the draw thread.
    internal sealed class GraphicsRecoveryController
    {
        private int _generation, _accepted, _healthy, _failures;
        private volatile bool _resetting;
        private object _layer;
        public bool Rebuilding { get; private set; }
        public bool Validating { get; private set; }
        public bool Disabled { get; private set; }
        public bool Stale => Volatile.Read(ref _generation) != _accepted;
        public bool Resetting => _resetting;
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
