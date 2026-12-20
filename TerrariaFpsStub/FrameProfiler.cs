using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;

#nullable disable

namespace TerrariaFpsStub
{
    internal enum ProfilePass
    {
        // Logic tick (outside DoDraw)
        DoUpdateInWorld = 0,

        // Top-level DoDraw passes (summed against total DoDraw to compute Other)
        Lighting = 1,
        RenderTargets = 2,
        TilesDraw = 3,
        WallsDraw = 4,
        WaterDraw = 5,
        Background = 6,
        Players = 7,
        Npcs = 8,
        Projectiles = 9,
        Items = 10,
        Dust = 11,
        Gore = 12,
        Ui = 13,
        Filters = 14,
        Interp = 15,

        // Sub-passes executing inside RenderToTargets (excluded from Other subtraction)
        RtTiles = 16,
        RtWalls = 17,
        RtWater = 18,
        RtBackground = 19,

        Count = 20
    }

    internal sealed class FrameProfilerReport
    {
        public string SummaryLine;
        public string PassesLine;
        public string RenderTargetsLine;
        public string CsvRow;

        public int FrameCount;
        public double DrawAvgMs;
        public double DrawP95Ms;
        public double DrawP99Ms;
        public double DrawMaxMs;
        public double OtherMsPerFrame;
        public int UpdateCalls;
        public double UpdateAvgMs;
        public double UpdateMaxMs;
        public int Gc0Delta;
        public int Gc1Delta;
        public int Gc2Delta;
    }

    /// <summary>
    /// Low-overhead, zero-per-frame-allocation profiler for Terraria draw and update passes.
    /// Designed to be compiled into both net48 TerrariaFpsStub and net8.0 unit tests.
    /// </summary>
    internal sealed class FrameProfiler
    {
        private const int PassCount = (int)ProfilePass.Count;
        private const int FirstTopLevelDrawPass = (int)ProfilePass.Lighting;
        private const int LastTopLevelDrawPass = (int)ProfilePass.Interp;
        private const int FirstRtSubPass = (int)ProfilePass.RtTiles;
        private const int LastRtSubPass = (int)ProfilePass.RtBackground;
        private const int FrameRingCapacity = 512;

        private static readonly string[] PassNames =
        {
            "DoUpdate",
            "Light",
            "RT",
            "TilesDraw",
            "WallsDraw",
            "Water",
            "BG",
            "Players",
            "NPCs",
            "Projs",
            "Items",
            "Dust",
            "Gore",
            "UI",
            "Filters",
            "Interp",
            "rtTiles",
            "rtWalls",
            "rtWater",
            "rtBG"
        };

        public const string CsvHeader =
            "timestamp,fps,tps,menu,lighting,frames," +
            "drw_avg_ms,drw_p95_ms,drw_p99_ms,drw_max_ms," +
            "upd_n,upd_avg_ms,upd_max_ms," +
            "gc0,gc1,gc2,mem_mb,mem_delta_mb," +
            "light_ms,rt_ms,tiles_ms,walls_ms,water_ms,bg_ms,players_ms,npcs_ms,projs_ms,items_ms,dust_ms,gore_ms,ui_ms,filters_ms,interp_ms,other_ms," +
            "rt_calls,rt_tiles_ms,rt_walls_ms,rt_water_ms,rt_bg_ms";

        private readonly long[] _totalTicks = new long[PassCount];
        private readonly long[] _maxCallTicks = new long[PassCount];
        private readonly long[] _startTicks = new long[PassCount];
        private readonly int[] _callCounts = new int[PassCount];
        private readonly int[] _depths = new int[PassCount];

        // Pre-allocated frame-time ring buffer & sort scratch (zero per-frame GC pressure)
        private readonly double[] _frameDrawMsRing = new double[FrameRingCapacity];
        private readonly double[] _frameSortScratch = new double[FrameRingCapacity];
        private readonly int[] _topLevelOrderScratch = new int[LastTopLevelDrawPass - FirstTopLevelDrawPass + 1];
        private readonly StringBuilder _sb = new StringBuilder(512);

        private int _frameRingCount;
        private int _frameRingHead;
        private int _windowFrameCount;
        private long _windowDrawTicks;
        private double _windowDrawMaxMs;

        private bool _gcBaselineInitialized;
        private int _lastGc0;
        private int _lastGc1;
        private int _lastGc2;
        private long _lastManagedBytes;

        public volatile bool Enabled;

        public static string DefaultCsvPath => Path.Combine(StubLogger.LogDirectory, "profiler.csv");

        public static string GetPassName(ProfilePass pass)
        {
            int idx = (int)pass;
            return (idx >= 0 && idx < PassNames.Length) ? PassNames[idx] : pass.ToString();
        }

        public void Begin(ProfilePass pass)
        {
            if (!Enabled) return;
            BeginAt(pass, Stopwatch.GetTimestamp());
        }

        public void End(ProfilePass pass)
        {
            if (!Enabled) return;
            EndAt(pass, Stopwatch.GetTimestamp());
        }

        internal void BeginAt(ProfilePass pass, long timestamp)
        {
            int idx = (int)pass;
            if ((uint)idx >= PassCount) return;

            int depth = _depths[idx];
            if (depth == 0)
            {
                _startTicks[idx] = timestamp;
            }
            _depths[idx] = depth + 1;
        }

        internal void EndAt(ProfilePass pass, long timestamp)
        {
            int idx = (int)pass;
            if ((uint)idx >= PassCount) return;

            int depth = _depths[idx];
            if (depth <= 0) return;

            depth--;
            _depths[idx] = depth;
            if (depth != 0) return;

            long elapsed = timestamp - _startTicks[idx];
            if (elapsed < 0) elapsed = 0;

            _totalTicks[idx] += elapsed;
            if (elapsed > _maxCallTicks[idx]) _maxCallTicks[idx] = elapsed;
            _callCounts[idx]++;
        }

        public void RecordFrameDraw(long drawTicks)
        {
            if (!Enabled) return;
            RecordFrameDraw(drawTicks, Stopwatch.Frequency);
        }

        internal void RecordFrameDraw(long drawTicks, long ticksPerSecond)
        {
            if (drawTicks < 0) drawTicks = 0;
            double ms = ticksPerSecond > 0 ? drawTicks * 1000.0 / ticksPerSecond : 0.0;

            _windowFrameCount++;
            _windowDrawTicks += drawTicks;
            if (ms > _windowDrawMaxMs) _windowDrawMaxMs = ms;

            _frameDrawMsRing[_frameRingHead] = ms;
            _frameRingHead = (_frameRingHead + 1) % FrameRingCapacity;
            if (_frameRingCount < FrameRingCapacity) _frameRingCount++;
        }

        public void Reset()
        {
            Array.Clear(_totalTicks, 0, PassCount);
            Array.Clear(_maxCallTicks, 0, PassCount);
            Array.Clear(_startTicks, 0, PassCount);
            Array.Clear(_callCounts, 0, PassCount);
            Array.Clear(_depths, 0, PassCount);

            _frameRingCount = 0;
            _frameRingHead = 0;
            _windowFrameCount = 0;
            _windowDrawTicks = 0;
            _windowDrawMaxMs = 0.0;

            CaptureGcBaseline(
                GC.CollectionCount(0),
                GC.CollectionCount(1),
                GC.CollectionCount(2),
                GC.GetTotalMemory(false));
        }

        public FrameProfilerReport BuildReportAndReset(
            double fps,
            double tps,
            bool inMenu,
            string lightingMode)
        {
            return BuildReportAndReset(
                fps,
                tps,
                inMenu,
                lightingMode,
                Stopwatch.Frequency,
                DateTime.Now,
                GC.CollectionCount(0),
                GC.CollectionCount(1),
                GC.CollectionCount(2),
                GC.GetTotalMemory(false));
        }

        internal FrameProfilerReport BuildReportAndReset(
            double fps,
            double tps,
            bool inMenu,
            string lightingMode,
            long ticksPerSecond,
            DateTime timestamp,
            int gc0,
            int gc1,
            int gc2,
            long managedBytes)
        {
            double ticksToMs = ticksPerSecond > 0 ? 1000.0 / ticksPerSecond : 0.0;
            int frames = _windowFrameCount;
            double invFrames = frames > 0 ? 1.0 / frames : 0.0;

            double drawAvgMs = frames > 0 ? (_windowDrawTicks * ticksToMs * invFrames) : 0.0;
            double drawMaxMs = _windowDrawMaxMs;
            ComputePercentiles(out double drawP95Ms, out double drawP99Ms);

            int updIdx = (int)ProfilePass.DoUpdateInWorld;
            int updCalls = _callCounts[updIdx];
            double updAvgMs = updCalls > 0 ? (_totalTicks[updIdx] * ticksToMs / updCalls) : 0.0;
            double updMaxMs = _maxCallTicks[updIdx] * ticksToMs;

            int gc0Delta = 0, gc1Delta = 0, gc2Delta = 0;
            double memDeltaMb = 0.0;
            double memMb = managedBytes / (1024.0 * 1024.0);
            if (_gcBaselineInitialized)
            {
                gc0Delta = Math.Max(0, gc0 - _lastGc0);
                gc1Delta = Math.Max(0, gc1 - _lastGc1);
                gc2Delta = Math.Max(0, gc2 - _lastGc2);
                memDeltaMb = (managedBytes - _lastManagedBytes) / (1024.0 * 1024.0);
            }
            CaptureGcBaseline(gc0, gc1, gc2, managedBytes);

            // Sum top-level DoDraw passes to calculate Other residual (excluding Rt* sub-passes and DoUpdateInWorld)
            double topLevelSumMsPerFrame = 0.0;
            int topCount = LastTopLevelDrawPass - FirstTopLevelDrawPass + 1;
            for (int i = 0; i < topCount; i++)
            {
                int passIdx = FirstTopLevelDrawPass + i;
                _topLevelOrderScratch[i] = passIdx;
                topLevelSumMsPerFrame += _totalTicks[passIdx] * ticksToMs * invFrames;
            }
            double otherMsPerFrame = Math.Max(0.0, drawAvgMs - topLevelSumMsPerFrame);

            // Insertion sort top-level passes descending by total ticks so hottest pass is always first
            for (int i = 1; i < topCount; i++)
            {
                int key = _topLevelOrderScratch[i];
                long keyTicks = _totalTicks[key];
                int j = i - 1;
                while (j >= 0 && _totalTicks[_topLevelOrderScratch[j]] < keyTicks)
                {
                    _topLevelOrderScratch[j + 1] = _topLevelOrderScratch[j];
                    j--;
                }
                _topLevelOrderScratch[j + 1] = key;
            }

            string memSign = memDeltaMb >= 0 ? "+" : string.Empty;
            string summaryLine = string.Format(
                CultureInfo.InvariantCulture,
                "Prof: frames={0} drw(avg={1:F2} p95={2:F2} p99={3:F2} max={4:F2})ms upd(n={5} avg={6:F2} max={7:F2})ms gc=({8}/{9}/{10} {11}{12:F1}MB)",
                frames, drawAvgMs, drawP95Ms, drawP99Ms, drawMaxMs,
                updCalls, updAvgMs, updMaxMs,
                gc0Delta, gc1Delta, gc2Delta, memSign, memDeltaMb);

            _sb.Clear();
            _sb.Append("Prof.Passes(ms/f|max/n):");
            for (int i = 0; i < topCount; i++)
            {
                int passIdx = _topLevelOrderScratch[i];
                int calls = _callCounts[passIdx];
                if (calls == 0) continue;
                double avgPerFrame = _totalTicks[passIdx] * ticksToMs * invFrames;
                double maxCall = _maxCallTicks[passIdx] * ticksToMs;
                _sb.Append(' ')
                   .Append(PassNames[passIdx])
                   .Append('=')
                   .AppendFormat(CultureInfo.InvariantCulture, "{0:F2}({1:F2}/{2})", avgPerFrame, maxCall, calls);
            }
            _sb.AppendFormat(CultureInfo.InvariantCulture, " Other={0:F2}", otherMsPerFrame);
            string passesLine = _sb.ToString();

            _sb.Clear();
            _sb.Append("Prof.RT(ms/call|max/n):");
            bool anyRt = false;
            for (int passIdx = FirstRtSubPass; passIdx <= LastRtSubPass; passIdx++)
            {
                int calls = _callCounts[passIdx];
                if (calls == 0) continue;
                anyRt = true;
                double avgPerCall = _totalTicks[passIdx] * ticksToMs / calls;
                double maxCall = _maxCallTicks[passIdx] * ticksToMs;
                _sb.Append(' ')
                   .Append(PassNames[passIdx])
                   .Append('=')
                   .AppendFormat(CultureInfo.InvariantCulture, "{0:F2}({1:F2}/{2})", avgPerCall, maxCall, calls);
            }
            string rtLine = anyRt ? _sb.ToString() : "Prof.RT(ms/call|max/n): none";

            string safeLight = string.IsNullOrWhiteSpace(lightingMode)
                ? "unknown"
                : lightingMode.Replace(',', ';').Replace('\r', ' ').Replace('\n', ' ');

            _sb.Clear();
            _sb.AppendFormat(
                CultureInfo.InvariantCulture,
                "{0:yyyy-MM-dd HH:mm:ss.fff},{1:F1},{2:F1},{3},{4},{5},{6:F3},{7:F3},{8:F3},{9:F3},{10},{11:F3},{12:F3},{13},{14},{15},{16:F2},{17:F2}",
                timestamp, fps, tps, inMenu ? 1 : 0, safeLight, frames,
                drawAvgMs, drawP95Ms, drawP99Ms, drawMaxMs,
                updCalls, updAvgMs, updMaxMs,
                gc0Delta, gc1Delta, gc2Delta, memMb, memDeltaMb);

            for (int passIdx = FirstTopLevelDrawPass; passIdx <= LastTopLevelDrawPass; passIdx++)
            {
                double avgPerFrame = _totalTicks[passIdx] * ticksToMs * invFrames;
                _sb.AppendFormat(CultureInfo.InvariantCulture, ",{0:F3}", avgPerFrame);
            }
            _sb.AppendFormat(CultureInfo.InvariantCulture, ",{0:F3}", otherMsPerFrame);

            int rtTotalCalls = _callCounts[(int)ProfilePass.RenderTargets];
            _sb.AppendFormat(CultureInfo.InvariantCulture, ",{0}", rtTotalCalls);
            for (int passIdx = FirstRtSubPass; passIdx <= LastRtSubPass; passIdx++)
            {
                int calls = _callCounts[passIdx];
                double avgPerCall = calls > 0 ? (_totalTicks[passIdx] * ticksToMs / calls) : 0.0;
                _sb.AppendFormat(CultureInfo.InvariantCulture, ",{0:F3}", avgPerCall);
            }
            string csvRow = _sb.ToString();

            var report = new FrameProfilerReport
            {
                SummaryLine = summaryLine,
                PassesLine = passesLine,
                RenderTargetsLine = rtLine,
                CsvRow = csvRow,
                FrameCount = frames,
                DrawAvgMs = drawAvgMs,
                DrawP95Ms = drawP95Ms,
                DrawP99Ms = drawP99Ms,
                DrawMaxMs = drawMaxMs,
                OtherMsPerFrame = otherMsPerFrame,
                UpdateCalls = updCalls,
                UpdateAvgMs = updAvgMs,
                UpdateMaxMs = updMaxMs,
                Gc0Delta = gc0Delta,
                Gc1Delta = gc1Delta,
                Gc2Delta = gc2Delta
            };

            // Reset per-window accumulators (preserving GC baseline & active depths)
            Array.Clear(_totalTicks, 0, PassCount);
            Array.Clear(_maxCallTicks, 0, PassCount);
            Array.Clear(_callCounts, 0, PassCount);
            _frameRingCount = 0;
            _frameRingHead = 0;
            _windowFrameCount = 0;
            _windowDrawTicks = 0;
            _windowDrawMaxMs = 0.0;

            return report;
        }

        private void ComputePercentiles(out double p95, out double p99)
        {
            int n = _frameRingCount;
            if (n <= 0)
            {
                p95 = 0.0;
                p99 = 0.0;
                return;
            }

            Array.Copy(_frameDrawMsRing, 0, _frameSortScratch, 0, n);
            Array.Sort(_frameSortScratch, 0, n);

            p95 = _frameSortScratch[PercentileIndex(n, 0.95)];
            p99 = _frameSortScratch[PercentileIndex(n, 0.99)];
        }

        private static int PercentileIndex(int count, double percentile)
        {
            int idx = (int)Math.Ceiling(count * percentile) - 1;
            if (idx < 0) return 0;
            if (idx >= count) return count - 1;
            return idx;
        }

        private void CaptureGcBaseline(int gc0, int gc1, int gc2, long managedBytes)
        {
            _lastGc0 = gc0;
            _lastGc1 = gc1;
            _lastGc2 = gc2;
            _lastManagedBytes = managedBytes;
            _gcBaselineInitialized = true;
        }
    }

    internal sealed class ProfilerCsvWriter
    {
        private readonly string _path;
        private readonly object _sync = new object();
        private bool _headerWritten;

        public ProfilerCsvWriter(string path)
        {
            _path = path;
        }

        public string FilePath => _path;

        public void WriteRow(string csvRow)
        {
            if (string.IsNullOrEmpty(_path) || string.IsNullOrEmpty(csvRow)) return;

            lock (_sync)
            {
                try
                {
                    string dir = Path.GetDirectoryName(_path);
                    if (!string.IsNullOrEmpty(dir))
                    {
                        Directory.CreateDirectory(dir);
                    }

                    if (!_headerWritten)
                    {
                        File.WriteAllText(
                            _path,
                            FrameProfiler.CsvHeader + Environment.NewLine + csvRow + Environment.NewLine,
                            new UTF8Encoding(false));
                        _headerWritten = true;
                        return;
                    }

                    using (var stream = new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
                    using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
                    {
                        writer.WriteLine(csvRow);
                    }
                }
                catch
                {
                    // Never interrupt the game loop if profiler.csv is locked (e.g., open in Excel).
                }
            }
        }
    }
}
