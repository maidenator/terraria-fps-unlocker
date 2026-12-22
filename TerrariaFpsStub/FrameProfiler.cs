using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;

#nullable disable

namespace TerrariaFpsStub
{
    [Flags]
    internal enum ProfileExclusion
    {
        None = 0, Unfocused = 1, Menu = 2, Splash = 4,
        Transition = 8, Warmup = 16, DrawException = 32, ContextUnavailable = 64
    }

    [Flags]
    internal enum TileRedrawReason
    {
        Unknown = 1, Scheduled = 2, Forced = 4, Offscreen = 8
    }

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
        CachedEntities = 16,
        Particles = 17,
        WorldFx = 18,
        Capture = 19,
        Map = 20,

        // Sub-passes executing inside RenderToTargets (excluded from Other subtraction)
        RtTiles = 21,
        RtWalls = 22,
        RtWater = 23,
        RtBackground = 24,
        RtSolidTiles = 25,
        RtNonSolidTiles = 26,
        TileDrawCore = 27,
        TileFlush = 28,
        WallDrawCore = 29,
        WallFlush = 30,
        RtBlacks = 31,
        TilePrepare = 32,
        SolidBaseLight = 33,
        SolidDrawData = 34,
        SolidTexture = 35,
        SolidNeighborLight = 36,
        SolidSlicedGeometry = 37,
        SolidBasicGeometry = 38,
        SolidProbe = 39,
        SolidSingleTile = 40,
        SolidScratch = 41,
        SolidLayer = 42,
        SolidSpecialCache = 43,
        SolidEffects = 44,
        SolidSpecialDraw = 45,
        SolidExtraQueue = 46,

        Count = 47
    }

    internal sealed class FrameProfilerReport
    {
        public string SummaryLine;
        public string PassesLine;
        public string RenderTargetsLine;
        public string RenderDetailsLine;
        public string CsvRow;
        public string SlowFramesLines;
        public string SlowCsvRows;
        public ProfileExclusion Exclusion;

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
        public const int CsvSchemaVersion = 2;
        public static readonly string RuntimeBuildId = typeof(FrameProfiler).Assembly.ManifestModule.ModuleVersionId.ToString("N");
        private const int PassCount = (int)ProfilePass.Count;
        private const int FirstTopLevelDrawPass = (int)ProfilePass.Lighting;
        private const int LastTopLevelDrawPass = (int)ProfilePass.Map;
        private const int FirstRtSubPass = (int)ProfilePass.RtTiles;
        private const int LastRtSubPass = (int)ProfilePass.RtBackground;
        private const int FirstDetailPass = (int)ProfilePass.RtSolidTiles;
        private const int FrameRingCapacity = 512;
        private const int SlowFrameCapacity = 8;
        internal const double SlowFrameThresholdMs = 8.0;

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
            "CachedEntities", "Particles", "WorldFx", "Capture", "Map",
            "rtTiles",
            "rtWalls",
            "rtWater",
            "rtBG",
            "rtSolid", "rtNonSolid", "tileCore", "tileFlush",
            "wallCore", "wallFlush", "rtBlacks", "tilePrepare",
            "sampleBaseLight", "sampleDrawData", "sampleTexture", "sampleNeighborLight",
            "sampleSlicedGeometry", "sampleBasicGeometry", "sampleProbe",
            "sampleSingleTile", "sampleScratch", "sampleLayer", "sampleSpecialCache",
            "sampleEffects", "sampleSpecialDraw", "sampleExtraQueue"
        };

        private const string BaseCsvHeader =
            "timestamp,fps,tps,menu,lighting,frames," +
            "drw_avg_ms,drw_p95_ms,drw_p99_ms,drw_max_ms," +
            "upd_n,upd_avg_ms,upd_max_ms," +
            "gc0,gc1,gc2,mem_mb,mem_delta_mb," +
            "light_ms,rt_ms,tiles_ms,walls_ms,water_ms,bg_ms,players_ms,npcs_ms,projs_ms,items_ms,dust_ms,gore_ms,ui_ms,filters_ms,interp_ms,cached_entities_ms,particles_ms,world_fx_ms,capture_ms,map_ms,other_ms," +
            "rt_calls,rt_tiles_ms,rt_walls_ms,rt_water_ms,rt_bg_ms," +
            "focused,capture,percentile_samples,tile_scheduled,tile_forced,tile_offscreen,tile_unknown";
        public static readonly string CsvHeader = BuildCsvHeader();

        private static string BuildCsvHeader()
        {
            var header = new StringBuilder(BaseCsvHeader);
            for (int pass = FirstDetailPass; pass < PassCount; pass++)
                header.Append(',').Append(PassNames[pass]).Append("_avg_ms,")
                    .Append(PassNames[pass]).Append("_n");
            return header.Append(",tile_scratch,solid_tiles_visited,solid_tiles_sampled,solid_sample_9slice_calls,solid_sample_4slice_calls,nine_slice_batch,profiler_schema,runtime_build").ToString();
        }

        private readonly long[] _totalTicks = new long[PassCount];
        private readonly long[] _maxCallTicks = new long[PassCount];
        private readonly long[] _startTicks = new long[PassCount];
        private readonly int[] _callCounts = new int[PassCount];
        private readonly int[] _depths = new int[PassCount];
        private readonly long[] _framePassTicks = new long[PassCount];
        private readonly long[,] _slowPassTicks = new long[SlowFrameCapacity, PassCount];
        private readonly double[] _slowDrawMs = new double[SlowFrameCapacity];
        private readonly long[] _slowFrameNumber = new long[SlowFrameCapacity];
        private readonly long[] _slowFrameTimestamp = new long[SlowFrameCapacity];
        private readonly long[] _slowCoveredTicks = new long[SlowFrameCapacity];
        private readonly long[] _slowSolidVisited = new long[SlowFrameCapacity];
        private readonly long[] _slowSolidSampled = new long[SlowFrameCapacity];
        private readonly TileRedrawReason[] _slowTileReasons = new TileRedrawReason[SlowFrameCapacity];
        private readonly int[] _tileReasonCounts = new int[4];
        private bool _frameOpen;
        private long _frameNumber;
        private long _frameTimestamp;
        private int _slowFrameCount;
        private TileRedrawReason _frameTileReasons;
        private ProfileExclusion _exclusion;
        private bool _contextInitialized;
        private bool _focused, _menu, _splash;
        private bool _tileScratch;
        private bool _nineSliceBatch;
        private long _solidTilesVisited, _solidTilesSampled;
        private long _solidNineSliceSamples, _solidFourSliceSamples;
        private long _frameSolidVisited, _frameSolidSampled;
        private int _lightingMode;
        private long _warmupUntil;
        private int _drawPassDepth;
        private long _drawPassStart, _coveredTicks, _frameCoveredTicks;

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
        public static string SlowCsvPath => Path.Combine(StubLogger.LogDirectory, "profiler-slow.csv");
        public static readonly string SlowCsvHeader = "report_timestamp,frame,frame_start_ticks,stopwatch_hz,draw_ms,tile_reason_flags," +
            string.Join("_ms,", PassNames, FirstTopLevelDrawPass, PassCount - FirstTopLevelDrawPass) + "_ms,other_ms,solid_tiles_visited,solid_tiles_sampled,profiler_schema,runtime_build";

        // Called from Update as well as Draw: focus changes must invalidate the whole
        // window even when the framework stops drawing while minimized.
        public void ObserveContext(bool focused, bool menu, bool splash, int lightingMode, long timestamp, bool tileScratch = false, bool nineSliceBatch = false)
        {
            if (!Enabled) return;
            if (!_contextInitialized || focused != _focused || menu != _menu ||
                splash != _splash || lightingMode != _lightingMode || tileScratch != _tileScratch || nineSliceBatch != _nineSliceBatch)
            {
                _exclusion |= ProfileExclusion.Transition;
                _warmupUntil = timestamp + 2 * Stopwatch.Frequency;
            }
            _contextInitialized = true;
            _focused = focused;
            _menu = menu;
            _splash = splash;
            _lightingMode = lightingMode;
            _tileScratch = tileScratch;
            _nineSliceBatch = nineSliceBatch;
            if (!focused) _exclusion |= ProfileExclusion.Unfocused;
            if (menu) _exclusion |= ProfileExclusion.Menu;
            if (splash) _exclusion |= ProfileExclusion.Splash;
            if (timestamp < _warmupUntil) _exclusion |= ProfileExclusion.Warmup;
        }

        public void BeginFrame(long timestamp)
        {
            if (!Enabled) return;
            Array.Clear(_framePassTicks, 0, PassCount);
            _frameTileReasons = 0;
            _frameSolidVisited = _frameSolidSampled = 0;
            _frameCoveredTicks = 0;
            _frameTimestamp = timestamp;
            _frameNumber++;
            _frameOpen = true;
        }

        public void RejectDraw() => _exclusion |= ProfileExclusion.DrawException;
        public void RejectContext() => _exclusion |= ProfileExclusion.ContextUnavailable;

        public void RecordTileRedraw(TileRedrawReason reason)
        {
            if (!Enabled || !_frameOpen) return;
            _frameTileReasons |= reason;
            for (int i = 0; i < 4; i++)
                if (((int)reason & (1 << i)) != 0) _tileReasonCounts[i]++;
        }

        public static string GetPassName(ProfilePass pass)
        {
            int idx = (int)pass;
            return (idx >= 0 && idx < PassNames.Length) ? PassNames[idx] : pass.ToString();
        }

        public bool IsPassActive(ProfilePass pass) => Enabled && _depths[(int)pass] > 0;
        public bool IsFrameOpen => _frameOpen;
        public bool IsColorCapture => _contextInitialized && _lightingMode == 3;

        public void RecordSolidTileVisit(bool sampled)
        {
            if (!Enabled) return;
            _solidTilesVisited++;
            if (sampled) _solidTilesSampled++;
            if (_frameOpen)
            {
                _frameSolidVisited++;
                if (sampled) _frameSolidSampled++;
            }
        }
        public void RecordSolidSlice(bool nine)
        {
            if (nine) _solidNineSliceSamples++;
            else _solidFourSliceSamples++;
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
                if (idx >= FirstTopLevelDrawPass && idx <= LastTopLevelDrawPass && _drawPassDepth++ == 0)
                    _drawPassStart = timestamp;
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
            if (_frameOpen) _framePassTicks[idx] += elapsed;
            if (idx >= FirstTopLevelDrawPass && idx <= LastTopLevelDrawPass && --_drawPassDepth == 0)
            {
                long covered = Math.Max(0, timestamp - _drawPassStart);
                _coveredTicks += covered;
                if (_frameOpen) _frameCoveredTicks += covered;
            }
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
            if (_frameOpen && ms >= SlowFrameThresholdMs)
            {
                int slot = _slowFrameCount;
                if (slot == SlowFrameCapacity)
                {
                    slot = 0;
                    for (int i = 1; i < SlowFrameCapacity; i++)
                        if (_slowDrawMs[i] < _slowDrawMs[slot]) slot = i;
                    if (ms <= _slowDrawMs[slot]) slot = -1;
                }
                else _slowFrameCount++;
                if (slot >= 0)
                {
                    _slowDrawMs[slot] = ms;
                    _slowFrameNumber[slot] = _frameNumber;
                    _slowFrameTimestamp[slot] = _frameTimestamp;
                    _slowCoveredTicks[slot] = _frameCoveredTicks;
                    _slowSolidVisited[slot] = _frameSolidVisited;
                    _slowSolidSampled[slot] = _frameSolidSampled;
                    _slowTileReasons[slot] = _frameTileReasons;
                    for (int i = 0; i < PassCount; i++)
                        _slowPassTicks[slot, i] = _framePassTicks[i];
                }
            }
            _frameOpen = false;
        }

        public void Reset()
        {
            Array.Clear(_totalTicks, 0, PassCount);
            Array.Clear(_maxCallTicks, 0, PassCount);
            Array.Clear(_startTicks, 0, PassCount);
            Array.Clear(_callCounts, 0, PassCount);
            Array.Clear(_depths, 0, PassCount);
            _solidTilesVisited = _solidTilesSampled = 0;
            _solidNineSliceSamples = _solidFourSliceSamples = 0;
            _frameOpen = false;
            _slowFrameCount = 0;
            _exclusion = ProfileExclusion.None;
            _contextInitialized = false;
            _drawPassDepth = 0;
            _coveredTicks = 0;
            Array.Clear(_tileReasonCounts, 0, _tileReasonCounts.Length);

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

            // Passes are inclusive and may overlap (e.g. DrawWaters inside RT).
            // Subtract their union, rather than their sum, to avoid hiding untracked work.
            int topCount = LastTopLevelDrawPass - FirstTopLevelDrawPass + 1;
            for (int i = 0; i < topCount; i++)
            {
                int passIdx = FirstTopLevelDrawPass + i;
                _topLevelOrderScratch[i] = passIdx;
            }
            double otherMsPerFrame = Math.Max(0.0, drawAvgMs - _coveredTicks * ticksToMs * invFrames);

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

            _sb.Clear();
            _sb.Append("Prof.RTDetails(ms/call|max/n; inclusive):");
            for (int pass = FirstDetailPass; pass < PassCount; pass++)
            {
                int calls = _callCounts[pass];
                if (calls == 0) continue;
                _sb.AppendFormat(CultureInfo.InvariantCulture, pass >= (int)ProfilePass.SolidBaseLight
                    ? " {0}={1:F6}({2:F6}/{3})" : " {0}={1:F3}({2:F3}/{3})",
                    PassNames[pass], _totalTicks[pass] * ticksToMs / calls, _maxCallTicks[pass] * ticksToMs, calls);
            }
            string detailsLine = _sb.ToString();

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
            string capture = _exclusion == ProfileExclusion.None ? "gameplay" : "discarded";
            _sb.AppendFormat(CultureInfo.InvariantCulture, ",{0},{1},{2},{3},{4},{5},{6}",
                _focused ? 1 : 0, capture, _frameRingCount,
                _tileReasonCounts[1], _tileReasonCounts[2], _tileReasonCounts[3], _tileReasonCounts[0]);
            for (int pass = FirstDetailPass; pass < PassCount; pass++)
            {
                int calls = _callCounts[pass];
                _sb.AppendFormat(CultureInfo.InvariantCulture, ",{0:F6},{1}",
                    calls > 0 ? _totalTicks[pass] * ticksToMs / calls : 0, calls);
            }
            _sb.Append(_tileScratch ? ",1" : ",0");
            _sb.AppendFormat(CultureInfo.InvariantCulture, ",{0},{1}", _solidTilesVisited, _solidTilesSampled);
            _sb.AppendFormat(CultureInfo.InvariantCulture, ",{0},{1}", _solidNineSliceSamples, _solidFourSliceSamples);
            _sb.Append(_nineSliceBatch ? ",1" : ",0");
            _sb.Append(',').Append(CsvSchemaVersion).Append(',').Append(RuntimeBuildId);
            string csvRow = _sb.ToString();

            _sb.Clear();
            for (int frame = 0; frame < _slowFrameCount; frame++)
            {
                if (frame > 0) _sb.AppendLine();
                _sb.AppendFormat(CultureInfo.InvariantCulture,
                    "Prof.Slow: frame={0} startTicks={1} draw={2:F3}ms tileReasons={3} inclusivePasses(ms):",
                    _slowFrameNumber[frame], _slowFrameTimestamp[frame], _slowDrawMs[frame], _slowTileReasons[frame]);
                for (int pass = FirstTopLevelDrawPass; pass < PassCount; pass++)
                    if (_slowPassTicks[frame, pass] > 0)
                        _sb.AppendFormat(CultureInfo.InvariantCulture, " {0}={1:F6}",
                            PassNames[pass], _slowPassTicks[frame, pass] * ticksToMs);
                _sb.AppendFormat(CultureInfo.InvariantCulture, " Other={0:F3}",
                    Math.Max(0, _slowDrawMs[frame] - _slowCoveredTicks[frame] * ticksToMs));
                _sb.AppendFormat(CultureInfo.InvariantCulture, " sampleTiles={0}/{1}", _slowSolidSampled[frame], _slowSolidVisited[frame]);
            }
            string slowFramesLines = _sb.ToString();
            _sb.Clear();
            for (int frame = 0; frame < _slowFrameCount; frame++)
            {
                if (frame > 0) _sb.AppendLine();
                _sb.AppendFormat(CultureInfo.InvariantCulture, "{0:yyyy-MM-dd HH:mm:ss.fff},{1},{2},{3},{4:F3},{5}",
                    timestamp, _slowFrameNumber[frame], _slowFrameTimestamp[frame], ticksPerSecond,
                    _slowDrawMs[frame], (int)_slowTileReasons[frame]);
                for (int pass = FirstTopLevelDrawPass; pass < PassCount; pass++)
                    _sb.AppendFormat(CultureInfo.InvariantCulture, ",{0:F6}", _slowPassTicks[frame, pass] * ticksToMs);
                _sb.AppendFormat(CultureInfo.InvariantCulture, ",{0:F3}",
                    Math.Max(0, _slowDrawMs[frame] - _slowCoveredTicks[frame] * ticksToMs));
                _sb.AppendFormat(CultureInfo.InvariantCulture, ",{0},{1}", _slowSolidVisited[frame], _slowSolidSampled[frame]);
                _sb.Append(',').Append(CsvSchemaVersion).Append(',').Append(RuntimeBuildId);
            }
            string slowCsvRows = _sb.ToString();

            var report = new FrameProfilerReport
            {
                SummaryLine = summaryLine,
                PassesLine = passesLine,
                RenderTargetsLine = rtLine,
                RenderDetailsLine = detailsLine,
                CsvRow = csvRow,
                SlowFramesLines = slowFramesLines,
                SlowCsvRows = slowCsvRows,
                Exclusion = _exclusion,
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
            _coveredTicks = 0;
            _slowFrameCount = 0;
            _exclusion = ProfileExclusion.None;
            _solidTilesVisited = _solidTilesSampled = 0;
            _solidNineSliceSamples = _solidFourSliceSamples = 0;
            Array.Clear(_tileReasonCounts, 0, _tileReasonCounts.Length);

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
        private readonly string _header;

        public ProfilerCsvWriter(string path, string header = null)
        {
            _path = path;
            _header = header ?? FrameProfiler.CsvHeader;
        }

        public string FilePath => _path;

        public void WriteRow(string csvRow)
        {
            if (string.IsNullOrEmpty(_path) || csvRow == null) return;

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
                            _header + Environment.NewLine + (csvRow.Length > 0 ? csvRow + Environment.NewLine : string.Empty),
                            new UTF8Encoding(false));
                        _headerWritten = true;
                        return;
                    }

                    if (csvRow.Length == 0) return;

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
