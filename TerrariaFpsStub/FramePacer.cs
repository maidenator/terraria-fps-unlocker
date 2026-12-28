#nullable disable
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace TerrariaFpsStub
{
    /// <summary>
    /// Frame pacer that waits on a high-resolution timer and spins only for the last fraction of a
    /// millisecond. Older Windows falls back to 1 ms Sleep plus a spin of up to 2 ms.
    /// </summary>
    internal sealed class FramePacer : IDisposable
    {
        [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
        private static extern uint TimeBeginPeriod(uint uPeriod);

        [DllImport("winmm.dll", EntryPoint = "timeEndPeriod")]
        private static extern uint TimeEndPeriod(uint uPeriod);

        private readonly double _ticksPerSecond;
        private readonly long _coarseSleepMarginTicks;
        private readonly long _preciseMarginTicks;
        private readonly Func<long> _getTimestamp;
        private readonly Action<int> _sleep;
        private readonly Action _yield;
        private readonly Action<int> _spinWait;
        private readonly HighResolutionTimer _timer;
        private Func<long, bool> _preciseWait; // Duration in 100 ns units; false drops to the Sleep path for good.
        private long _nextFrameTimestamp;
        private int _lastTargetFps;
        private bool _timerPeriodSet;

        public FramePacer()
        {
            _ticksPerSecond = Stopwatch.Frequency;
            _coarseSleepMarginTicks = (long)(_ticksPerSecond * 0.0010); // 1.0 ms spin margin (leaner CPU/power at high FPS)
            _preciseMarginTicks = PreciseMargin(_ticksPerSecond);
            _timer = HighResolutionTimer.TryCreate();
            if (_timer != null) _preciseWait = _timer.Wait;
            try
            {
                if (TimeBeginPeriod(1) == 0)
                {
                    _timerPeriodSet = true;
                }
            }
            catch
            {
                _timerPeriodSet = false;
            }
        }

        internal FramePacer(
            double ticksPerSecond,
            Func<long> getTimestamp,
            Action<int> sleep,
            Action yield,
            Action<int> spinWait,
            Func<long, bool> preciseWait = null)
        {
            _ticksPerSecond = ticksPerSecond > 0 ? ticksPerSecond : Stopwatch.Frequency;
            _coarseSleepMarginTicks = (long)(_ticksPerSecond * 0.0010);
            _preciseMarginTicks = PreciseMargin(_ticksPerSecond);
            _preciseWait = preciseWait;
            _getTimestamp = getTimestamp;
            _sleep = sleep;
            _yield = yield;
            _spinWait = spinWait;
        }

        internal bool UsesPreciseTimer => _preciseWait != null;

        // The timer wakes on roughly 0.5 ms boundaries, so stop that far short and spin the rest.
        private static long PreciseMargin(double ticksPerSecond) => (long)(ticksPerSecond * 0.0005);

        private long Now()
        {
            return _getTimestamp != null ? _getTimestamp() : Stopwatch.GetTimestamp();
        }

        public void Pace(int targetFps)
        {
            if (targetFps <= 0)
            {
                _nextFrameTimestamp = 0;
                _lastTargetFps = 0;
                return;
            }

            long frameDurationTicks = (long)Math.Round(_ticksPerSecond / targetFps);
            if (frameDurationTicks <= 0)
                frameDurationTicks = 1;

            long now = Now();

            // Never accumulate catch-up debt across late frames: if we are already at or past
            // the deadline, re-anchor from now so the following frame gets a full, even interval
            // instead of firing an unpaced micro-frame burst.
            if (_nextFrameTimestamp == 0 || now >= _nextFrameTimestamp)
            {
                _nextFrameTimestamp = now + frameDurationTicks;
                _lastTargetFps = targetFps;
                return;
            }

            long targetTimestamp = _nextFrameTimestamp;
            if (targetFps != _lastTargetFps && targetTimestamp - now > frameDurationTicks)
            {
                targetTimestamp = now + frameDurationTicks;
            }
            _lastTargetFps = targetFps;

            // Coarse wait using OS sleep while safely above spin margin
            int spins = 0;
            while (true)
            {
                now = Now();
                long remaining = targetTimestamp - now;
                if (remaining <= 0)
                    break;

                if (_preciseWait != null && remaining > _preciseMarginTicks)
                {
                    long hundredNs = (long)((remaining - _preciseMarginTicks) * 10_000_000.0 / _ticksPerSecond);
                    if (hundredNs > 0)
                    {
                        if (!_preciseWait(hundredNs)) _preciseWait = null;
                        continue;
                    }
                }

                if (_preciseWait == null && remaining > _coarseSleepMarginTicks)
                {
                    int sleepMs = (int)((remaining - _coarseSleepMarginTicks) * 1000.0 / _ticksPerSecond);
                    int duration = sleepMs >= 1 ? sleepMs : 0;
                    if (_sleep != null) _sleep(duration);
                    else Thread.Sleep(duration);
                }
                else
                {
                    // Short spin, occasionally yielding so the game's logic thread is not starved.
                    if ((spins++ & 0x3F) == 0)
                    {
                        if (_yield != null) _yield();
                        else Thread.Yield();
                    }
                    else
                    {
                        if (_spinWait != null) _spinWait(10);
                        else Thread.SpinWait(10);
                    }
                }
            }

            long next = targetTimestamp + frameDurationTicks;
            _nextFrameTimestamp = next <= now ? now + frameDurationTicks : next;
        }

        public void Dispose()
        {
            _preciseWait = null;
            _timer?.Dispose();
            if (_timerPeriodSet)
            {
                _timerPeriodSet = false;
                try
                {
                    TimeEndPeriod(1);
                }
                catch
                {
                }
            }
        }
    }
}
