using System.Runtime.InteropServices;

namespace unlockfps_terraria.Utility;

internal static class GpuDetector
{
    private const uint DisplayDeviceAttachedToDesktop = 0x00000001;
    private const uint DisplayDeviceMirroringDriver = 0x00000008;

    private static readonly Lazy<bool> _isNvidiaGpu = new(DetectNvidiaGpu);

    /// <summary>
    /// Returns true if an active (attached, non-mirror) NVIDIA display adapter is detected.
    /// Cached for the lifetime of the launcher process.
    /// </summary>
    public static bool IsNvidiaGpu() => _isNvidiaGpu.Value;

    internal static bool IsNvidiaAdapterList(IEnumerable<(string Name, bool Attached, bool Mirroring)> adapters)
    {
        bool anyAttached = false;
        foreach (var (name, attached, mirroring) in adapters)
        {
            if (mirroring || string.IsNullOrWhiteSpace(name)) continue;
            if (!attached) continue;
            anyAttached = true;
            if (name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        // Fallback if no adapter reported Attached (e.g., headless / RDP session):
        // check all non-mirror adapters.
        if (!anyAttached)
        {
            foreach (var (name, _, mirroring) in adapters)
            {
                if (mirroring || string.IsNullOrWhiteSpace(name)) continue;
                if (name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool DetectNvidiaGpu()
    {
        try
        {
            var adapters = new List<(string Name, bool Attached, bool Mirroring)>();
            var dd = new DISPLAY_DEVICEW { cb = Marshal.SizeOf<DISPLAY_DEVICEW>() };
            for (uint i = 0; i < 32 && EnumDisplayDevicesW(null, i, ref dd, 0); i++)
            {
                bool attached = (dd.StateFlags & DisplayDeviceAttachedToDesktop) != 0;
                bool mirroring = (dd.StateFlags & DisplayDeviceMirroringDriver) != 0;
                adapters.Add((dd.DeviceString ?? string.Empty, attached, mirroring));
                dd.cb = Marshal.SizeOf<DISPLAY_DEVICEW>();
            }
            return IsNvidiaAdapterList(adapters);
        }
        catch
        {
            return false;
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplayDevicesW(
        string? lpDevice,
        uint iDevNum,
        ref DISPLAY_DEVICEW lpDisplayDevice,
        uint dwFlags);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DISPLAY_DEVICEW
    {
        public int cb;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceString;
        public uint StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceKey;
    }
}
