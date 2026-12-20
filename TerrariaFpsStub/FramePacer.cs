using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace TerrariaFpsStub
{
    /// <summary>
    /// High-precision hybrid Sleep + SpinWait frame pacer with 1ms Windows multimedia timer resolution.
    /// </summary>
    internal sealed class FramePacer : IDisposable
    {
        [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
        private static extern uint TimeBeginPeriod(uint uPeriod);

        [DllImport("winmm.dll", EntryPoint = "timeEndPeriod")]
        private static extern uint TimeEndPeriod(uint uPeriod);

        private readonly double _ticksPerSecond = Stopwatch.Frequency;
        private readonly long _coarseSleepMarginTicks;
        private long _nextFrameTimestamp;
        private bool _timerPeriodSet;

        public FramePacer()
        {
            _coarseSleepMarginTicks = (long)(_ticksPerSecond * 0.0010); // 1.0 ms spin margin (leaner CPU/power at high FPS)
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

        public void Pace(int targetFps)
        {
            if (targetFps <= 0)
            {
                _nextFrameTimestamp = 0;
                return;
            }

            long frameDurationTicks = (long)Math.Round(_ticksPerSecond / targetFps);
            long now = Stopwatch.GetTimestamp();

            if (_nextFrameTimestamp == 0 || now - _nextFrameTimestamp > frameDurationTicks * 2)
            {
                _nextFrameTimestamp = now + frameDurationTicks;
                return;
            }

            long targetTimestamp = _nextFrameTimestamp;

            // Coarse wait using OS sleep while safely above spin margin
            int spins = 0;
            while (true)
            {
                now = Stopwatch.GetTimestamp();
                long remaining = targetTimestamp - now;
                if (remaining <= 0)
                    break;

                if (remaining > _coarseSleepMarginTicks)
                {
                    int sleepMs = (int)((remaining - _coarseSleepMarginTicks) * 1000.0 / _ticksPerSecond);
                    if (sleepMs >= 1)
                    {
                        Thread.Sleep(sleepMs);
                    }
                    else
                    {
                        Thread.Sleep(0);
                    }
                }
                else
                {
                    // Short spin, occasionally yielding so the game's logic thread is not starved.
                    if ((spins++ & 0x3F) == 0) Thread.Yield();
                    else Thread.SpinWait(10);
                }
            }

            _nextFrameTimestamp = targetTimestamp + frameDurationTicks;
        }

        public void Dispose()
        {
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
