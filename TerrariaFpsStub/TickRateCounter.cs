using System;

#nullable disable

namespace TerrariaFpsStub
{
    // Telemetry only: never changes the game's counter or interpolation cadence.
    internal sealed class TickRateCounter
    {
        private uint _last;
        private bool _hasBaseline, _hasContext, _menu, _splash;

        public void ObserveContext(bool menu, bool splash)
        {
            if (!_hasContext || menu != _menu || splash != _splash) _hasBaseline = false;
            _hasContext = true; _menu = menu; _splash = splash;
        }

        public void Reset() { _hasBaseline = false; _hasContext = false; }

        public double Sample(bool counterAvailable, uint count, double seconds)
        {
            if (!counterAvailable || !_hasContext || _menu || _splash || seconds <= 0 || double.IsNaN(seconds) || double.IsInfinity(seconds))
            { _hasBaseline = false; return 0; }
            if (!_hasBaseline || count < _last)
            { _last = count; _hasBaseline = true; return 0; }
            uint delta = count - _last;
            _last = count;
            return delta / seconds;
        }
    }
}
