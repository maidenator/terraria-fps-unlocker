using System;
using System.Globalization;

#nullable disable

namespace TerrariaFpsShared
{
    /// <summary>
    /// Wire protocol shared by the launcher and the game-side stub.
    /// Keep this file free of modern C# / BCL features so it compiles for both net48 and net8.0.
    /// </summary>
    public sealed class IpcConfigMessage
    {
        public int Fps;
        public bool PowerSave;
        public int PowerSaveFps;
        public int UiFps;
        public bool Interpolation;
        public bool InterpolateEntities;
        public bool InterpolateGore;
        public bool FrameSkipOff;
        public bool EnableProfiler;
        public bool EnableTileScratch;
        public bool EnableNineSliceBatch;
        public bool EnableRtStagger = true;
        public int RtSliceCount;
        public bool EnableGpuLighting;
        public bool EnableWaterOpt = true;
        public bool EnableParticleCache = true;
        public bool EnableEntityOpt = true;
        public bool EnableTextCache = true;
    }

    public sealed class IpcTelemetryMessage
    {
        public double Fps;
        public double Tps;
        public bool Focused = true;
        public bool Menu;
        public string Status = "Active";
    }

    public static class IpcProtocol
    {
        public const int Version = 2;
        public const string ConfigPrefix = "CONFIG";
        public const string TelemetryPrefix = "TELEMETRY";

        public static string BuildConfig(IpcConfigMessage msg)
        {
            if (msg == null) throw new ArgumentNullException(nameof(msg));
            return string.Format(
                CultureInfo.InvariantCulture,
                "CONFIG|v={0}|fps={1}|powersave={2}|powersavefps={3}|interp={4}|interp_ent={5}|interp_gore={6}|frameskip_off={7}|profiler={8}|tile_scratch={9}|nine_slice_batch={10}|rt_stagger={11}|rt_slice={12}|gpu_light={13}|ui_fps={14}|water_opt={15}|particle_cache={16}|entity_opt={17}|text_cache={18}",
                Version,
                msg.Fps,
                msg.PowerSave ? 1 : 0,
                msg.PowerSaveFps,
                msg.Interpolation ? 1 : 0,
                msg.InterpolateEntities ? 1 : 0,
                msg.InterpolateGore ? 1 : 0,
                msg.FrameSkipOff ? 1 : 0,
                msg.EnableProfiler ? 1 : 0,
                msg.EnableTileScratch ? 1 : 0,
                msg.EnableNineSliceBatch ? 1 : 0,
                msg.EnableRtStagger ? 1 : 0,
                msg.RtSliceCount,
                msg.EnableGpuLighting ? 1 : 0,
                msg.UiFps,
                msg.EnableWaterOpt ? 1 : 0,
                msg.EnableParticleCache ? 1 : 0,
                msg.EnableEntityOpt ? 1 : 0,
                msg.EnableTextCache ? 1 : 0);
        }

        public static string BuildTelemetry(IpcTelemetryMessage msg)
        {
            if (msg == null) throw new ArgumentNullException(nameof(msg));
            string status = SanitizeStatus(msg.Status);
            return string.Format(
                CultureInfo.InvariantCulture,
                "TELEMETRY|v={0}|fps={1:F1}|tps={2:F1}|focused={3}|menu={4}|status={5}",
                Version,
                msg.Fps,
                msg.Tps,
                msg.Focused ? 1 : 0,
                msg.Menu ? 1 : 0,
                status);
        }

        public static bool TryParseTelemetry(string line, out IpcTelemetryMessage msg)
        {
            var parsed = new IpcTelemetryMessage();
            bool sawKey = false;
            bool ok = TryParseKeyValues(line, TelemetryPrefix, (key, val) =>
            {
                sawKey = true;
                switch (key.ToLowerInvariant())
                {
                    case "fps":
                        double.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out parsed.Fps);
                        break;
                    case "tps":
                        double.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out parsed.Tps);
                        break;
                    case "focused":
                        parsed.Focused = val == "1";
                        break;
                    case "menu":
                        parsed.Menu = val == "1";
                        break;
                    case "status":
                        parsed.Status = val;
                        break;
                }
            });

            msg = ok && sawKey ? parsed : null;
            return msg != null;
        }

        public static bool TryParseConfig(string line, Action<string, string> onKeyValue)
        {
            if (onKeyValue == null) throw new ArgumentNullException(nameof(onKeyValue));
            bool sawKey = false;
            bool ok = TryParseKeyValues(line, ConfigPrefix, (key, val) =>
            {
                sawKey = true;
                onKeyValue(key.ToLowerInvariant(), val);
            });
            return ok && sawKey;
        }

        public static bool TryParseBool(string value, out bool result)
        {
            if (value == "1" || string.Equals(value, "true", StringComparison.OrdinalIgnoreCase))
            {
                result = true;
                return true;
            }
            if (value == "0" || string.Equals(value, "false", StringComparison.OrdinalIgnoreCase))
            {
                result = false;
                return true;
            }
            result = false;
            return false;
        }

        private static bool TryParseKeyValues(string line, string expectedPrefix, Action<string, string> onKeyValue)
        {
            if (string.IsNullOrWhiteSpace(line)) return false;

            string[] parts = line.Split('|');
            if (parts.Length == 0 || !string.Equals(parts[0], expectedPrefix, StringComparison.OrdinalIgnoreCase))
                return false;

            for (int i = 1; i < parts.Length; i++)
            {
                int eq = parts[i].IndexOf('=');
                if (eq <= 0) continue;
                string key = parts[i].Substring(0, eq).Trim();
                string val = parts[i].Substring(eq + 1).Trim();
                if (key.Length == 0 || val.Length == 0) continue;
                onKeyValue(key, val);
            }
            return true;
        }

        private static string SanitizeStatus(string status)
        {
            if (string.IsNullOrEmpty(status)) return "Unknown";
            return status.Replace('|', '/').Replace('\n', ' ').Replace('\r', ' ');
        }
    }
}
