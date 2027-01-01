using System;
using System.Collections.Generic;
using System.Globalization;

#nullable disable

namespace TerrariaFpsStub
{
    [Serializable]
    public sealed class BenchLaunchOptions
    {
        public bool Enabled;
        public string Mode = "minecart";
        public string PlayerName;
        public string WorldName;
        public int WarmupSeconds = 6;
        public int DurationSeconds = 25;
        public string LightingMode;
        public bool TriggerChaos;
        public bool HideUi;
        public string OutputDir;
        public string Tag;

        public static bool IsValidMode(string mode)
        {
            if (string.IsNullOrWhiteSpace(mode)) return false;
            string m = mode.Trim();
            return string.Equals(m, "idle", StringComparison.OrdinalIgnoreCase)
                || string.Equals(m, "walk", StringComparison.OrdinalIgnoreCase)
                || string.Equals(m, "walk-straight", StringComparison.OrdinalIgnoreCase)
                || string.Equals(m, "minecart", StringComparison.OrdinalIgnoreCase);
        }

        public static string NormalizeMode(string mode)
        {
            if (string.IsNullOrWhiteSpace(mode)) return "minecart";
            string m = mode.Trim().ToLowerInvariant();
            if (m == "idle" || m == "walk" || m == "walk-straight" || m == "minecart") return m;
            return "minecart";
        }
    }

    internal sealed class StubLaunchOptions
    {
        public string GamePath;
        public string PipeName;
        public int ResolutionWidth, ResolutionHeight;
        public int TargetFps = 144;
        public bool PowerSaveEnabled = true;
        public int UiFps;
        public int PowerSaveFps = 30;
        public bool EnableInterpolation = true;
        public bool InterpolateEntities = true;
        public bool InterpolateGore = true;
        public bool ForceFrameSkipOff = true;
        public bool DisableVSync;
        public bool EnableProfiler = false;
        public bool EnableTileScratch = false;
        public bool EnableNineSliceBatch = false;
        public bool EnableRtStagger = true;
        public int RtSliceCount = 0;
        public bool EnableGpuLighting = false;
        public bool EnableWaterOpt = true;
        public bool EnableParticleCache = true;
        public bool EnableEntityOpt = true;
        public bool EnableTextCache = true;
        public bool VanillaBaseline = false;
        public BenchLaunchOptions Bench;
        public string[] GameArgs = Array.Empty<string>();

        private static BenchLaunchOptions EnsureBench(StubLaunchOptions opts)
        {
            if (opts.Bench == null) opts.Bench = new BenchLaunchOptions();
            return opts.Bench;
        }

        public static StubLaunchOptions Parse(string[] args)
        {
            var opts = new StubLaunchOptions();
            var passthrough = new List<string>();
            bool inPassthrough = false;

            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (inPassthrough)
                {
                    passthrough.Add(a);
                    continue;
                }

                if (a == "--")
                {
                    inPassthrough = true;
                    continue;
                }

                if (i + 1 >= args.Length) continue;
                string v = args[i + 1];

                switch (a)
                {
                    case "--game":
                        opts.GamePath = v;
                        i++;
                        break;
                    case "--pipe":
                        opts.PipeName = v;
                        i++;
                        break;
                    case "--resolution":
                        var dimensions = v.Split('x');
                        if (dimensions.Length == 2 &&
                            int.TryParse(dimensions[0], NumberStyles.None, CultureInfo.InvariantCulture, out int width) &&
                            int.TryParse(dimensions[1], NumberStyles.None, CultureInfo.InvariantCulture, out int height) &&
                            width >= 800 && width <= 7680 && height >= 600 && height <= 4320)
                        {
                            opts.ResolutionWidth = width;
                            opts.ResolutionHeight = height;
                        }
                        i++;
                        break;
                    case "--fps":
                        if (int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out int fps))
                            opts.TargetFps = fps;
                        i++;
                        break;
                    case "--ui-fps":
                        if (int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out int uiFps))
                            opts.UiFps = Math.Max(0, Math.Min(1000, uiFps));
                        i++;
                        break;
                    case "--powersave":
                        opts.PowerSaveEnabled = v == "1";
                        i++;
                        break;
                    case "--powersavefps":
                        if (int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out int ps))
                            opts.PowerSaveFps = ps;
                        i++;
                        break;
                    case "--interp":
                        opts.EnableInterpolation = v == "1";
                        i++;
                        break;
                    case "--interp-ent":
                        opts.InterpolateEntities = v == "1";
                        i++;
                        break;
                    case "--interp-gore":
                        opts.InterpolateGore = v == "1";
                        i++;
                        break;
                    case "--frameskip-off":
                        opts.ForceFrameSkipOff = v == "1";
                        i++;
                        break;
                    case "--disable-vsync":
                        opts.DisableVSync = v == "1";
                        i++;
                        break;
                    case "--profiler":
                        opts.EnableProfiler = v == "1";
                        i++;
                        break;
                    case "--tile-scratch":
                        opts.EnableTileScratch = v == "1";
                        i++;
                        break;
                    case "--nine-slice-batch":
                        opts.EnableNineSliceBatch = v == "1";
                        i++;
                        break;
                    case "--rt-stagger":
                        opts.EnableRtStagger = v == "1";
                        i++;
                        break;
                    case "--rt-slice":
                        if (int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out int rtSlice))
                            opts.RtSliceCount = Math.Max(0, Math.Min(16, rtSlice));
                        i++;
                        break;
                    case "--gpu-light":
                        opts.EnableGpuLighting = v == "1";
                        i++;
                        break;
                    case "--water-opt":
                        opts.EnableWaterOpt = v == "1";
                        i++;
                        break;
                    case "--particle-cache":
                        opts.EnableParticleCache = v == "1";
                        i++;
                        break;
                    case "--entity-opt":
                        opts.EnableEntityOpt = v == "1";
                        i++;
                        break;
                    case "--text-cache":
                        opts.EnableTextCache = v == "1";
                        i++;
                        break;
                    case "--vanilla-baseline":
                        opts.VanillaBaseline = v == "1";
                        i++;
                        break;
                    case "--bench":
                        if (BenchLaunchOptions.IsValidMode(v))
                        {
                            var b = EnsureBench(opts);
                            b.Enabled = true;
                            b.Mode = BenchLaunchOptions.NormalizeMode(v);
                        }
                        i++;
                        break;
                    case "--bench-player":
                        EnsureBench(opts).PlayerName = v;
                        i++;
                        break;
                    case "--bench-world":
                        EnsureBench(opts).WorldName = v;
                        i++;
                        break;
                    case "--bench-warmup":
                        if (int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out int warmup))
                            EnsureBench(opts).WarmupSeconds = Math.Max(1, Math.Min(120, warmup));
                        i++;
                        break;
                    case "--bench-duration":
                        if (int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out int duration))
                            EnsureBench(opts).DurationSeconds = Math.Max(3, Math.Min(600, duration));
                        i++;
                        break;
                    case "--bench-lighting":
                        EnsureBench(opts).LightingMode = v;
                        i++;
                        break;
                    case "--bench-chaos":
                        EnsureBench(opts).TriggerChaos = v == "1";
                        i++;
                        break;
                    case "--bench-hide-ui":
                        EnsureBench(opts).HideUi = v == "1";
                        i++;
                        break;
                    case "--bench-out":
                        EnsureBench(opts).OutputDir = v;
                        i++;
                        break;
                    case "--bench-tag":
                        EnsureBench(opts).Tag = v;
                        i++;
                        break;
                }
            }

            if (opts.VanillaBaseline)
            {
                opts.EnableTileScratch = false;
                opts.EnableNineSliceBatch = false;
                opts.EnableRtStagger = false;
                opts.RtSliceCount = 0;
                opts.EnableGpuLighting = false;
                opts.EnableWaterOpt = false;
                opts.EnableParticleCache = false;
                opts.EnableEntityOpt = false;
                opts.EnableTextCache = false;
            }

            if (opts.Bench != null && !opts.Bench.Enabled)
            {
                opts.Bench = null;
            }

            opts.GameArgs = passthrough.ToArray();
            return opts;
        }
    }
}
