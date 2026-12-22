using System;
using System.Globalization;
using System.IO;
using System.Text;

#nullable disable

namespace TerrariaFpsStub
{
    internal sealed class BenchmarkRunMetadata
    {
        public string TimestampUtc;
        public string GameVersion = null;
        public string Tag;
        public string Mode;
        public string PlayerName;
        public string WorldName;
        public string LightingMode;
        public int TargetFps;
        public bool DisableVSync;
        public bool EnableInterpolation;
        public bool EnableProfiler = false;
        public bool EnableTileScratch = false;
        public bool EnableNineSliceBatch = false;
        public bool EnableRtStagger = false;
        public int RtSliceCount = 0;
        public bool EnableGpuLighting = false;
        public bool VanillaBaseline = false;
        public bool TriggerChaos = false;
        public int WarmupSeconds;
        public int DurationSeconds;
        public string HookStatus;
        public string RuntimeBuildId = null;
    }

    internal sealed class BenchmarkSummary
    {
        public int FrameCount;
        public int DroppedOverflowFrames;
        public int UnfocusedFrames;
        public double ElapsedSeconds;
        public double AvgFps;
        public double AvgTps;

        public double FrameAvgMs;
        public double FrameMinMs;
        public double FrameP50Ms;
        public double FrameP95Ms;
        public double FrameP99Ms;
        public double FrameP999Ms;
        public double FrameMaxMs;
        public double OnePercentLowFps;
        public double PointOnePercentLowFps;

        public double DrawAvgMs;
        public double DrawMinMs;
        public double DrawP50Ms;
        public double DrawP95Ms;
        public double DrawP99Ms;
        public double DrawP999Ms;
        public double DrawMaxMs;

        public int FrameOver8Ms;
        public int FrameOver12Ms;
        public int FrameOver16Ms;
        public int FrameOver20Ms;

        public int DrawOver8Ms;
        public int DrawOver12Ms;
        public int DrawOver16Ms;
        public int DrawOver20Ms;

        public int Gc0Delta;
        public int Gc1Delta;
        public int Gc2Delta;
    }

    /// <summary>
    /// Zero-per-frame-allocation frame interval and draw-time recorder used during automated --bench runs.
    /// </summary>
    internal sealed class BenchmarkStats
    {
        public const int DefaultCapacity = 120000;

        private readonly long[] _elapsedTicks;
        private readonly long[] _frameIntervalTicks;
        private readonly long[] _drawTicks;
        private readonly uint[] _tickDeltas;

        private long _startTicks;
        private long _prevFrameTicks;
        private int _count;
        private int _overflowCount;
        private int _unfocusedFrames;
        private long _totalTickDeltas;
        private int _gc0Start;
        private int _gc1Start;
        private int _gc2Start;

        public BenchmarkStats(int capacity = DefaultCapacity)
        {
            if (capacity < 16) capacity = 16;
            _elapsedTicks = new long[capacity];
            _frameIntervalTicks = new long[capacity];
            _drawTicks = new long[capacity];
            _tickDeltas = new uint[capacity];
        }

        public int Count => _count;
        public long StartTicks => _startTicks;

        public void Start(long nowTicks)
        {
            _startTicks = nowTicks;
            _prevFrameTicks = 0;
            _count = 0;
            _overflowCount = 0;
            _unfocusedFrames = 0;
            _totalTickDeltas = 0;
            _gc0Start = GC.CollectionCount(0);
            _gc1Start = GC.CollectionCount(1);
            _gc2Start = GC.CollectionCount(2);
        }

        public void RecordFrame(long nowTicks, long drawTicks, uint tickDelta, bool focused)
        {
            if (_startTicks == 0) return;
            if (!focused) _unfocusedFrames++;

            if (_prevFrameTicks == 0)
            {
                _prevFrameTicks = nowTicks;
                return;
            }

            long interval = nowTicks - _prevFrameTicks;
            if (interval < 0) interval = 0;
            _prevFrameTicks = nowTicks;

            if (drawTicks < 0) drawTicks = 0;
            _totalTickDeltas += tickDelta;

            if (_count < _frameIntervalTicks.Length)
            {
                int idx = _count++;
                _elapsedTicks[idx] = Math.Max(0L, nowTicks - _startTicks);
                _frameIntervalTicks[idx] = interval;
                _drawTicks[idx] = drawTicks;
                _tickDeltas[idx] = tickDelta;
            }
            else
            {
                _overflowCount++;
            }
        }

        public BenchmarkSummary ComputeSummary(long frequency, long endTicks)
        {
            var summary = new BenchmarkSummary
            {
                FrameCount = _count,
                DroppedOverflowFrames = _overflowCount,
                UnfocusedFrames = _unfocusedFrames,
                Gc0Delta = Math.Max(0, GC.CollectionCount(0) - _gc0Start),
                Gc1Delta = Math.Max(0, GC.CollectionCount(1) - _gc1Start),
                Gc2Delta = Math.Max(0, GC.CollectionCount(2) - _gc2Start)
            };

            if (frequency <= 0) frequency = 10000000L;
            double ticksToMs = 1000.0 / frequency;
            double elapsedSec = _startTicks > 0 && endTicks > _startTicks
                ? (endTicks - _startTicks) / (double)frequency
                : 0.0;
            summary.ElapsedSeconds = elapsedSec;

            if (_count <= 0) return summary;

            long[] sortedFrame = new long[_count];
            long[] sortedDraw = new long[_count];
            Array.Copy(_frameIntervalTicks, sortedFrame, _count);
            Array.Copy(_drawTicks, sortedDraw, _count);
            Array.Sort(sortedFrame);
            Array.Sort(sortedDraw);

            double sumFrameMs = 0.0;
            double sumDrawMs = 0.0;

            for (int i = 0; i < _count; i++)
            {
                double fms = sortedFrame[i] * ticksToMs;
                double dms = sortedDraw[i] * ticksToMs;
                sumFrameMs += fms;
                sumDrawMs += dms;

                if (fms > 8.0) summary.FrameOver8Ms++;
                if (fms > 12.0) summary.FrameOver12Ms++;
                if (fms > 16.6667) summary.FrameOver16Ms++;
                if (fms > 20.0) summary.FrameOver20Ms++;

                if (dms > 8.0) summary.DrawOver8Ms++;
                if (dms > 12.0) summary.DrawOver12Ms++;
                if (dms > 16.6667) summary.DrawOver16Ms++;
                if (dms > 20.0) summary.DrawOver20Ms++;
            }

            summary.FrameAvgMs = sumFrameMs / _count;
            summary.FrameMinMs = sortedFrame[0] * ticksToMs;
            summary.FrameP50Ms = Percentile(sortedFrame, 0.50) * ticksToMs;
            summary.FrameP95Ms = Percentile(sortedFrame, 0.95) * ticksToMs;
            summary.FrameP99Ms = Percentile(sortedFrame, 0.99) * ticksToMs;
            summary.FrameP999Ms = Percentile(sortedFrame, 0.999) * ticksToMs;
            summary.FrameMaxMs = sortedFrame[_count - 1] * ticksToMs;

            double avgSlowest1PctMs = MeanOfSlowestTail(sortedFrame, 0.01) * ticksToMs;
            double avgSlowest01PctMs = MeanOfSlowestTail(sortedFrame, 0.001) * ticksToMs;
            summary.OnePercentLowFps = avgSlowest1PctMs > 0.0 ? 1000.0 / avgSlowest1PctMs : 0.0;
            summary.PointOnePercentLowFps = avgSlowest01PctMs > 0.0 ? 1000.0 / avgSlowest01PctMs : 0.0;

            summary.DrawAvgMs = sumDrawMs / _count;
            summary.DrawMinMs = sortedDraw[0] * ticksToMs;
            summary.DrawP50Ms = Percentile(sortedDraw, 0.50) * ticksToMs;
            summary.DrawP95Ms = Percentile(sortedDraw, 0.95) * ticksToMs;
            summary.DrawP99Ms = Percentile(sortedDraw, 0.99) * ticksToMs;
            summary.DrawP999Ms = Percentile(sortedDraw, 0.999) * ticksToMs;
            summary.DrawMaxMs = sortedDraw[_count - 1] * ticksToMs;

            double totalFrameSec = sumFrameMs / 1000.0;
            double denomSec = totalFrameSec > 0.0 ? totalFrameSec : elapsedSec;
            if (denomSec > 0.0)
            {
                summary.AvgFps = _count / denomSec;
                summary.AvgTps = _totalTickDeltas / denomSec;
            }

            return summary;
        }

        public void WriteArtifacts(string outDir, long frequency, BenchmarkSummary summary, BenchmarkRunMetadata meta)
        {
            if (string.IsNullOrWhiteSpace(outDir)) return;
            Directory.CreateDirectory(outDir);

            string jsonPath = Path.Combine(outDir, "bench-summary.json");
            File.WriteAllText(jsonPath, FormatSummaryJson(summary, meta), new UTF8Encoding(false));

            string csvPath = Path.Combine(outDir, "bench-frames.csv");
            double ticksToMs = 1000.0 / (frequency > 0 ? frequency : 10000000L);
            using (var writer = new StreamWriter(csvPath, false, new UTF8Encoding(false)))
            {
                writer.WriteLine("frame,elapsed_ms,frame_ms,draw_ms,tick_delta");
                for (int i = 0; i < _count; i++)
                {
                    writer.Write(i + 1);
                    writer.Write(',');
                    writer.Write((_elapsedTicks[i] * ticksToMs).ToString("F3", CultureInfo.InvariantCulture));
                    writer.Write(',');
                    writer.Write((_frameIntervalTicks[i] * ticksToMs).ToString("F4", CultureInfo.InvariantCulture));
                    writer.Write(',');
                    writer.Write((_drawTicks[i] * ticksToMs).ToString("F4", CultureInfo.InvariantCulture));
                    writer.Write(',');
                    writer.WriteLine(_tickDeltas[i].ToString(CultureInfo.InvariantCulture));
                }
            }
        }

        internal static string FormatSummaryJson(BenchmarkSummary s, BenchmarkRunMetadata m)
        {
            var sb = new StringBuilder(1024);
            sb.AppendLine("{");
            AppendStr(sb, "timestamp_utc", m?.TimestampUtc, true);
            AppendStr(sb, "tag", m?.Tag, true);
            AppendStr(sb, "game_version", m?.GameVersion, true);
            AppendStr(sb, "runtime_build", m?.RuntimeBuildId, true);
            AppendStr(sb, "mode", m?.Mode, true);
            AppendStr(sb, "player", m?.PlayerName, true);
            AppendStr(sb, "world", m?.WorldName, true);
            AppendStr(sb, "lighting", m?.LightingMode, true);
            AppendInt(sb, "target_fps", m?.TargetFps ?? 0, true);
            AppendBool(sb, "disable_vsync", m?.DisableVSync ?? false, true);
            AppendBool(sb, "interpolation", m?.EnableInterpolation ?? false, true);
            AppendBool(sb, "profiler", m?.EnableProfiler ?? false, true);
            AppendBool(sb, "tile_scratch", m?.EnableTileScratch ?? false, true);
            AppendBool(sb, "nine_slice_batch", m?.EnableNineSliceBatch ?? false, true);
            AppendBool(sb, "rt_stagger", m?.EnableRtStagger ?? false, true);
            AppendInt(sb, "rt_slice", m?.RtSliceCount ?? 0, true);
            AppendBool(sb, "gpu_light", m?.EnableGpuLighting ?? false, true);
            AppendBool(sb, "vanilla_baseline", m?.VanillaBaseline ?? false, true);
            AppendBool(sb, "chaos", m?.TriggerChaos ?? false, true);
            AppendInt(sb, "warmup_sec", m?.WarmupSeconds ?? 0, true);
            AppendInt(sb, "duration_sec", m?.DurationSeconds ?? 0, true);
            AppendStr(sb, "hook_status", m?.HookStatus, true);

            AppendInt(sb, "frames", s.FrameCount, true);
            AppendInt(sb, "overflow_frames", s.DroppedOverflowFrames, true);
            AppendInt(sb, "unfocused_frames", s.UnfocusedFrames, true);
            AppendNum(sb, "elapsed_sec", s.ElapsedSeconds, "F3", true);
            AppendNum(sb, "avg_fps", s.AvgFps, "F2", true);
            AppendNum(sb, "avg_tps", s.AvgTps, "F2", true);
            AppendNum(sb, "one_pct_low_fps", s.OnePercentLowFps, "F2", true);
            AppendNum(sb, "point_one_pct_low_fps", s.PointOnePercentLowFps, "F2", true);

            AppendNum(sb, "frame_avg_ms", s.FrameAvgMs, "F3", true);
            AppendNum(sb, "frame_min_ms", s.FrameMinMs, "F3", true);
            AppendNum(sb, "frame_p50_ms", s.FrameP50Ms, "F3", true);
            AppendNum(sb, "frame_p95_ms", s.FrameP95Ms, "F3", true);
            AppendNum(sb, "frame_p99_ms", s.FrameP99Ms, "F3", true);
            AppendNum(sb, "frame_p999_ms", s.FrameP999Ms, "F3", true);
            AppendNum(sb, "frame_max_ms", s.FrameMaxMs, "F3", true);

            AppendNum(sb, "draw_avg_ms", s.DrawAvgMs, "F3", true);
            AppendNum(sb, "draw_min_ms", s.DrawMinMs, "F3", true);
            AppendNum(sb, "draw_p50_ms", s.DrawP50Ms, "F3", true);
            AppendNum(sb, "draw_p95_ms", s.DrawP95Ms, "F3", true);
            AppendNum(sb, "draw_p99_ms", s.DrawP99Ms, "F3", true);
            AppendNum(sb, "draw_p999_ms", s.DrawP999Ms, "F3", true);
            AppendNum(sb, "draw_max_ms", s.DrawMaxMs, "F3", true);

            AppendInt(sb, "frame_over_8ms", s.FrameOver8Ms, true);
            AppendInt(sb, "frame_over_12ms", s.FrameOver12Ms, true);
            AppendInt(sb, "frame_over_16ms", s.FrameOver16Ms, true);
            AppendInt(sb, "frame_over_20ms", s.FrameOver20Ms, true);

            AppendInt(sb, "draw_over_8ms", s.DrawOver8Ms, true);
            AppendInt(sb, "draw_over_12ms", s.DrawOver12Ms, true);
            AppendInt(sb, "draw_over_16ms", s.DrawOver16Ms, true);
            AppendInt(sb, "draw_over_20ms", s.DrawOver20Ms, true);

            AppendInt(sb, "gc0_delta", s.Gc0Delta, true);
            AppendInt(sb, "gc1_delta", s.Gc1Delta, true);
            AppendInt(sb, "gc2_delta", s.Gc2Delta, false);
            sb.AppendLine("}");
            return sb.ToString();
        }

        private static double Percentile(long[] sorted, double p)
        {
            int n = sorted.Length;
            if (n == 0) return 0.0;
            if (n == 1) return sorted[0];
            double rank = p * (n - 1);
            int lo = (int)Math.Floor(rank);
            int hi = Math.Min(n - 1, lo + 1);
            double frac = rank - lo;
            return sorted[lo] + (sorted[hi] - sorted[lo]) * frac;
        }

        private static double MeanOfSlowestTail(long[] sorted, double fraction)
        {
            int n = sorted.Length;
            if (n == 0) return 0.0;
            int tailCount = Math.Max(1, (int)Math.Ceiling(n * fraction));
            int start = Math.Max(0, n - tailCount);
            double sum = 0.0;
            for (int i = start; i < n; i++) sum += sorted[i];
            return sum / (n - start);
        }

        private static void AppendStr(StringBuilder sb, string key, string value, bool comma)
        {
            sb.Append("  \"").Append(key).Append("\": ");
            if (value == null)
            {
                sb.Append("null");
            }
            else
            {
                sb.Append('"');
                for (int i = 0; i < value.Length; i++)
                {
                    char c = value[i];
                    if (c == (char)92) sb.Append((char)92).Append((char)92);
                    else if (c == (char)34) sb.Append((char)92).Append((char)34);
                    else if (c == (char)13) sb.Append((char)92).Append((char)114);
                    else if (c == (char)10) sb.Append((char)92).Append((char)110);
                    else if (c == (char)9) sb.Append((char)92).Append((char)116);
                    else sb.Append(c);
                }
                sb.Append('"');
            }
            sb.AppendLine(comma ? "," : "");
        }

        private static void AppendInt(StringBuilder sb, string key, int value, bool comma)
        {
            sb.Append("  \"").Append(key).Append("\": ").Append(value.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine(comma ? "," : "");
        }

        private static void AppendBool(StringBuilder sb, string key, bool value, bool comma)
        {
            sb.Append("  \"").Append(key).Append("\": ").Append(value ? "true" : "false");
            sb.AppendLine(comma ? "," : "");
        }

        private static void AppendNum(StringBuilder sb, string key, double value, string format, bool comma)
        {
            if (double.IsNaN(value) || double.IsInfinity(value)) value = 0.0;
            sb.Append("  \"").Append(key).Append("\": ").Append(value.ToString(format, CultureInfo.InvariantCulture));
            sb.AppendLine(comma ? "," : "");
        }
    }
}
