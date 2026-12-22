using System;
using System.Runtime;

#nullable disable

namespace TerrariaFpsStub
{
    /// <summary>
    /// Switches GCSettings.LatencyMode to SustainedLowLatency during active in-world
    /// gameplay to suppress blocking Gen2 pauses, and restores the original mode on
    /// menu, splash, or unfocus so memory can be compacted cleanly.
    /// Zero per-frame allocations: only transitions when desired state changes.
    /// </summary>
    internal sealed class GcLatencyController
    {
        private readonly Func<GCLatencyMode> _getMode;
        private readonly Action<GCLatencyMode> _setMode;
        private bool _isLowLatency;
        private GCLatencyMode _savedMode;
        private bool _disabled;

        public bool IsLowLatencyActive => _isLowLatency;

        public GcLatencyController()
            : this(() => GCSettings.LatencyMode, m => GCSettings.LatencyMode = m)
        {
        }

        internal GcLatencyController(Func<GCLatencyMode> getMode, Action<GCLatencyMode> setMode)
        {
            _getMode = getMode ?? throw new ArgumentNullException(nameof(getMode));
            _setMode = setMode ?? throw new ArgumentNullException(nameof(setMode));
        }

        public void Update(bool inWorld, bool isFocused, bool inSplash)
        {
            if (_disabled) return;
            bool wantLowLatency = inWorld && isFocused && !inSplash;
            if (wantLowLatency == _isLowLatency) return;

            try
            {
                if (wantLowLatency)
                {
                    _savedMode = _getMode();
                    if (_savedMode != GCLatencyMode.SustainedLowLatency)
                    {
                        _setMode(GCLatencyMode.SustainedLowLatency);
                    }
                    _isLowLatency = true;
                }
                else
                {
                    _setMode(_savedMode);
                    _isLowLatency = false;
                }
            }
            catch
            {
                _isLowLatency = false;
                _disabled = true;
            }
        }

        public void Restore()
        {
            if (!_isLowLatency || _disabled) return;
            try { _setMode(_savedMode); } catch { }
            _isLowLatency = false;
        }
    }
}
