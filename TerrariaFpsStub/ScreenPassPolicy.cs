using System;

#nullable disable

namespace TerrariaFpsStub
{
    /// <summary>
    /// Pure, allocation-free decision logic for skipping redundant fullscreen RenderTarget2D
    /// and FilterManager passes in Terraria 1.4.6.2.
    /// </summary>
    internal sealed class ScreenPassPolicy
    {
        public const double DefaultSunVisibilityHz = 30.0;

        private readonly long _minSunUpdateIntervalTicks;
        private long _lastSunUpdateTimestamp;
        private bool _hasSunUpdate;

        public ScreenPassPolicy(long stopwatchFrequency, double sunVisibilityHz = DefaultSunVisibilityHz)
        {
            if (stopwatchFrequency <= 0) stopwatchFrequency = 10_000_000L;
            if (sunVisibilityHz <= 0.0) sunVisibilityHz = DefaultSunVisibilityHz;
            _minSunUpdateIntervalTicks = Math.Max(1L, (long)(stopwatchFrequency / sunVisibilityHz));
        }

        /// <summary>
        /// Determines whether Main.DoDraw needs to capture the scene into skyTarget/screenTarget
        /// solely for ForegroundSunlightEffects. Underground, Cavern, and Hell views never render
        /// the sky, sun, lens flare, or LitNatureShader, so capturing is pure overhead when no
        /// screen filters are active.
        /// </summary>
        public static bool ShouldCaptureForSunlight(
            bool foregroundSunlightEffects,
            bool gameMenu,
            bool shouldDrawSurfaceBackground)
        {
            if (!foregroundSunlightEffects) return false;
            return gameMenu || shouldDrawSurfaceBackground;
        }

        /// <summary>
        /// Determines whether FilterManager.EndCapture can composite skyTarget + screenTarget1
        /// directly onto the backbuffer in a single pass, bypassing the redundant screenTargetSwap
        /// RenderTarget switch, clear, and fullscreen blit.
        /// </summary>
        public static bool CanBypassSwapTarget(
            bool captureThisFrame,
            bool isBackbufferTarget,
            int activeFilterCount,
            float gravDir,
            int viewEffects,
            bool hasSkyTarget,
            bool hasScreenTarget)
        {
            return captureThisFrame
                && isBackbufferTarget
                && activeFilterCount == 0
                && gravDir > 0f
                && viewEffects == 0
                && hasSkyTarget
                && hasScreenTarget;
        }

        /// <summary>
        /// Determines whether HorizonHelper.UpdateSunVisibility should run on this frame.
        /// Always runs immediately when targets are missing/lost, stale, or debug mode is on;
        /// otherwise throttled to ~30 Hz to avoid redundant per-frame RenderTarget switches at
        /// 144-240+ FPS.
        /// </summary>
        public bool ShouldUpdateSunVisibility(
            long nowTimestamp,
            bool hasBigTarget,
            bool foregroundSunlightEffects,
            bool targetUpToDate,
            bool targetsValid,
            bool debugSunVisibility)
        {
            if (!hasBigTarget || !foregroundSunlightEffects || debugSunVisibility)
            {
                _hasSunUpdate = false;
                return true;
            }

            if (!targetUpToDate || !targetsValid)
            {
                _lastSunUpdateTimestamp = nowTimestamp;
                _hasSunUpdate = true;
                return true;
            }

            if (!_hasSunUpdate || (nowTimestamp - _lastSunUpdateTimestamp) >= _minSunUpdateIntervalTicks)
            {
                _lastSunUpdateTimestamp = nowTimestamp;
                _hasSunUpdate = true;
                return true;
            }

            return false;
        }

        public void Reset()
        {
            _hasSunUpdate = false;
            _lastSunUpdateTimestamp = 0;
        }
    }
}
