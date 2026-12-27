#nullable disable
using System;
using System.Runtime.InteropServices;

namespace TerrariaFpsStub
{
    /// <summary>
    /// Windows high-resolution waitable timer (Windows 10 1803+). <see cref="TryCreate"/> returns null
    /// where it is unsupported so callers can keep using Sleep.
    /// </summary>
    internal sealed class HighResolutionTimer : IDisposable
    {
        private const uint CreateHighResolution = 0x00000002;
        private const uint TimerModifyState = 0x0002;
        private const uint Synchronize = 0x00100000;
        private const uint WaitObject0 = 0;
        private const long HundredNsPerMs = 10_000;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateWaitableTimerExW")]
        private static extern IntPtr CreateWaitableTimerEx(IntPtr attributes, string name, uint flags, uint access);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetWaitableTimer(
            IntPtr timer, ref long dueTime, int period, IntPtr completion, IntPtr argument, [MarshalAs(UnmanagedType.Bool)] bool resume);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr handle);

        private IntPtr _handle;

        private HighResolutionTimer(IntPtr handle)
        {
            _handle = handle;
        }

        public static HighResolutionTimer TryCreate()
        {
            try
            {
                IntPtr handle = CreateWaitableTimerEx(IntPtr.Zero, null, CreateHighResolution, TimerModifyState | Synchronize);
                return handle == IntPtr.Zero ? null : new HighResolutionTimer(handle);
            }
            catch (Exception ex) when (ex is DllNotFoundException || ex is EntryPointNotFoundException)
            {
                return null;
            }
        }

        /// <summary>Blocks for the given duration in 100 ns units. Returns false if the timer failed.</summary>
        public bool Wait(long hundredNs)
        {
            if (_handle == IntPtr.Zero) return false;
            if (hundredNs <= 0) return true;

            long due = -hundredNs; // Negative means relative.
            if (!SetWaitableTimer(_handle, ref due, 0, IntPtr.Zero, IntPtr.Zero, false)) return false;
            // The timeout only guards against a timer that never fires.
            uint timeoutMs = (uint)Math.Min(hundredNs / HundredNsPerMs + 100, 60_000);
            return WaitForSingleObject(_handle, timeoutMs) == WaitObject0;
        }

        public void Dispose()
        {
            if (_handle == IntPtr.Zero) return;
            CloseHandle(_handle);
            _handle = IntPtr.Zero;
        }
    }
}
