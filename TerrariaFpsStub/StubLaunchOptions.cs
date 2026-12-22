using System;
using System.Collections.Generic;
using System.Globalization;

#nullable disable

namespace TerrariaFpsStub
{
    internal sealed class StubLaunchOptions
    {
        public string GamePath;
        public string PipeName;
        public int TargetFps = 144;
        public bool PowerSaveEnabled = true;
        public int PowerSaveFps = 30;
        public bool EnableInterpolation = true;
        public bool InterpolateEntities = true;
        public bool InterpolateGore = true;
        public bool ForceFrameSkipOff = true;
        public bool DisableVSync;
        public bool EnableProfiler = false;
        public bool EnableTileScratch = false;
        public bool EnableNineSliceBatch = false;
        public string[] GameArgs = Array.Empty<string>();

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
                    case "--fps":
                        if (int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out int fps))
                            opts.TargetFps = fps;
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
                }
            }

            opts.GameArgs = passthrough.ToArray();
            return opts;
        }
    }
}
