using System;

#nullable disable

namespace TerrariaFpsStub
{
    [Flags]
    internal enum RenderTargetJob
    {
        None = 0,
        Water = 1 << 0,
        BackWater = 1 << 1,
        Background = 1 << 2,
        Wall = 1 << 3,
        Tile = 1 << 4,
        Tile2 = 1 << 5
    }

    internal sealed class RenderTargetScheduler
    {
        private const int MaxJobs = 6;
        private readonly RenderTargetJob[] _queue = new RenderTargetJob[MaxJobs];
        private int _count;
        private RenderTargetJob _pendingMask;
        private int _bgCycleToggle;
        private int _waterCycleToggle;
        private int _backWaterCycleToggle;
        private int _tile2CycleToggle;

        public RenderTargetJob PendingMask => _pendingMask;
        public int PendingCount => _count;
        public bool HasPendingTile => (_pendingMask & (RenderTargetJob.Tile | RenderTargetJob.Tile2)) != 0;

        public void Reset()
        {
            _count = 0;
            _pendingMask = RenderTargetJob.None;
            _bgCycleToggle = 0;
            _waterCycleToggle = 0;
            _backWaterCycleToggle = 0;
            _tile2CycleToggle = 0;
        }

        public void EnqueueFromRenderCount(int renderCount, int waterThrottleDivisor = 1, int tile2ThrottleDivisor = 1)
        {
            if (renderCount == 1)
            {
                if (waterThrottleDivisor <= 1 || (_waterCycleToggle++ % waterThrottleDivisor) == 0)
                {
                    Enqueue(RenderTargetJob.Water);
                }
            }
            else if (renderCount == 2)
            {
                if (waterThrottleDivisor <= 1 || (_backWaterCycleToggle++ % waterThrottleDivisor) == 0)
                {
                    Enqueue(RenderTargetJob.BackWater);
                }
                // Throttle scheduled Background rebuilds to every other cycle (~7.5 Hz).
                // Offscreen safety checks still force an immediate rebuild if scrolling past offScreenRange.
                if ((_bgCycleToggle++ & 1) == 0)
                {
                    Enqueue(RenderTargetJob.Background);
                }
            }
            else if (renderCount == 3)
            {
                Enqueue(RenderTargetJob.Tile);
                Enqueue(RenderTargetJob.Wall);
                if (tile2ThrottleDivisor <= 1 || (_tile2CycleToggle++ % tile2ThrottleDivisor) == 0)
                {
                    Enqueue(RenderTargetJob.Tile2);
                }
            }
        }

        public void NotifyOffscreenWaterCompleted(bool isBackWater)
        {
            if (isBackWater) _backWaterCycleToggle = 1;
            else _waterCycleToggle = 1;
        }

        public void NotifyOffscreenTile2Completed()
        {
            _tile2CycleToggle = 1;
        }

        public void Enqueue(RenderTargetJob job)
        {
            if (job == RenderTargetJob.None) return;
            if ((_pendingMask & job) != 0) return;
            if (_count >= MaxJobs) return;

            _pendingMask |= job;
            _queue[_count++] = job;
        }

        public RenderTargetJob DequeueNext()
        {
            if (_count <= 0) return RenderTargetJob.None;

            RenderTargetJob next = _queue[0];
            _count--;
            for (int i = 0; i < _count; i++)
            {
                _queue[i] = _queue[i + 1];
            }
            _pendingMask &= ~next;
            return next;
        }

        public void NotifyCompleted(RenderTargetJob job)
        {
            if (job == RenderTargetJob.None || (_pendingMask & job) == 0) return;

            _pendingMask &= ~job;
            for (int i = 0; i < _count; i++)
            {
                if (_queue[i] == job)
                {
                    _count--;
                    for (int j = i; j < _count; j++)
                    {
                        _queue[j] = _queue[j + 1];
                    }
                    break;
                }
            }
        }

        public static void ComputeSliceRange(
            int fullStart,
            int fullEndExclusive,
            int sliceIndex,
            int sliceCount,
            out int sliceStart,
            out int sliceEndExclusive)
        {
            int total = fullEndExclusive - fullStart;
            if (total <= 0 || sliceCount <= 1)
            {
                sliceStart = fullStart;
                sliceEndExclusive = fullEndExclusive;
                return;
            }

            if (sliceIndex < 0) sliceIndex = 0;
            if (sliceIndex >= sliceCount) sliceIndex = sliceCount - 1;

            sliceStart = fullStart + (total * sliceIndex) / sliceCount;
            sliceEndExclusive = fullStart + (total * (sliceIndex + 1)) / sliceCount;
        }

        public static int ComputeWallSliceCount(int tileSliceCount)
        {
            if (tileSliceCount <= 1) return 0;
            int w = (tileSliceCount + 1) / 2;
            return w < 2 ? 2 : w;
        }

        /// <summary>
        /// Computes slice count for non-solid tiles (tile2Target / RenderTiles2).
        /// When GPU lighting is active, solid tiles and walls typically finish in 0-1 frames via
        /// scroll-strip blitting so non-solid tiles can safely use the full tile slice budget.
        /// Without GPU lighting, solid tiles already consume tileSliceCount frames, so non-solid
        /// tiles use the half-rate budget (same as walls) to avoid offscreen catch-up aborts at
        /// max minecart speed.
        /// </summary>
        public static int ComputeNonSolidSliceCount(int tileSliceCount, bool gpuLightActive)
        {
            if (tileSliceCount <= 1) return 0;
            return gpuLightActive ? tileSliceCount : ComputeWallSliceCount(tileSliceCount);
        }
    }

    /// <summary>
    /// Double-buffers TileDrawing's non-solid special-tile caches (_specialsCount, _specialPositions,
    /// _vineRootsPositions, _reverseVineRootsPositions) across multi-frame Tile2 slices so
    /// PostDrawTiles(false) always reads the intact front buffers until the final slice commits.
    /// Zero allocations after initial buffer creation.
    /// </summary>
    internal sealed class NonSolidSpecialCacheBuffer
    {
        private readonly Func<object, object> _getCount;
        private readonly Action<object, object> _setCount;
        private readonly Func<object, object> _getPositions;
        private readonly Action<object, object> _setPositions;
        private readonly Func<object, object> _getVines;
        private readonly Action<object, object> _setVines;
        private readonly Func<object, object> _getRevVines;
        private readonly Action<object, object> _setRevVines;

        private bool _initialized;
        private bool _swappedIn;

        private object _frontCount;
        private object _frontPositions;
        private object _frontVines;
        private object _frontRevVines;

        private object _backCount;
        private object _backPositions;
        private object _backVines;
        private object _backRevVines;

        public NonSolidSpecialCacheBuffer(
            Func<object, object> getCount, Action<object, object> setCount,
            Func<object, object> getPositions, Action<object, object> setPositions,
            Func<object, object> getVines, Action<object, object> setVines,
            Func<object, object> getRevVines, Action<object, object> setRevVines)
        {
            _getCount = getCount ?? throw new ArgumentNullException(nameof(getCount));
            _setCount = setCount ?? throw new ArgumentNullException(nameof(setCount));
            _getPositions = getPositions ?? throw new ArgumentNullException(nameof(getPositions));
            _setPositions = setPositions ?? throw new ArgumentNullException(nameof(setPositions));
            _getVines = getVines ?? throw new ArgumentNullException(nameof(getVines));
            _setVines = setVines ?? throw new ArgumentNullException(nameof(setVines));
            _getRevVines = getRevVines ?? throw new ArgumentNullException(nameof(getRevVines));
            _setRevVines = setRevVines ?? throw new ArgumentNullException(nameof(setRevVines));
        }

        public bool BeginSlice(object owner)
        {
            if (owner == null) return false;

            object curCount = _getCount(owner);
            object curPos = _getPositions(owner);
            object curVines = _getVines(owner);
            object curRevVines = _getRevVines(owner);
            if (curCount == null || curPos == null || curVines == null || curRevVines == null)
                return false;

            if (!_initialized
                || !ReferenceEquals(curCount, _frontCount)
                || !ReferenceEquals(curPos, _frontPositions)
                || !ReferenceEquals(curVines, _frontVines)
                || !ReferenceEquals(curRevVines, _frontRevVines))
            {
                if (!AllocateBackBuffers(curCount, curPos, curVines, curRevVines))
                    return false;
            }

            _setCount(owner, _backCount);
            _setPositions(owner, _backPositions);
            _setVines(owner, _backVines);
            _setRevVines(owner, _backRevVines);
            _swappedIn = true;
            return true;
        }

        public void EndSlice(object owner, bool commit)
        {
            if (!_swappedIn || owner == null) return;
            _swappedIn = false;

            if (commit)
            {
                SwapRef(ref _frontCount, ref _backCount);
                SwapRef(ref _frontPositions, ref _backPositions);
                SwapRef(ref _frontVines, ref _backVines);
                SwapRef(ref _frontRevVines, ref _backRevVines);
            }
            else
            {
                _setCount(owner, _frontCount);
                _setPositions(owner, _frontPositions);
                _setVines(owner, _frontVines);
                _setRevVines(owner, _frontRevVines);
            }
        }

        private bool AllocateBackBuffers(object curCount, object curPos, object curVines, object curRevVines)
        {
            var countArr = curCount as int[];
            var posArr = curPos as Array;
            if (countArr == null || posArr == null) return false;

            Type innerArrType = posArr.GetType().GetElementType();
            if (innerArrType == null || !innerArrType.IsArray) return false;
            Type pointType = innerArrType.GetElementType();
            if (pointType == null) return false;

            var backCount = new int[countArr.Length];
            Array backPos = Array.CreateInstance(innerArrType, posArr.Length);
            for (int i = 0; i < posArr.Length; i++)
            {
                var inner = posArr.GetValue(i) as Array;
                if (inner != null)
                {
                    backPos.SetValue(Array.CreateInstance(pointType, inner.Length), i);
                }
            }

            object backVines = Activator.CreateInstance(curVines.GetType());
            object backRevVines = Activator.CreateInstance(curRevVines.GetType());
            if (backVines == null || backRevVines == null) return false;

            _frontCount = curCount;
            _frontPositions = curPos;
            _frontVines = curVines;
            _frontRevVines = curRevVines;

            _backCount = backCount;
            _backPositions = backPos;
            _backVines = backVines;
            _backRevVines = backRevVines;
            _initialized = true;
            return true;
        }

        private static void SwapRef(ref object a, ref object b)
        {
            object tmp = a;
            a = b;
            b = tmp;
        }
    }

    /// <summary>
    /// Pure geometry helpers for tight liquid bounding-box shrinking and HasFullWater bounds guarding.
    /// </summary>
    internal static class LiquidBoundsMath
    {
        public static bool ComputeTightRect(
            int fullX, int fullY, int fullW, int fullH,
            bool foundLiquid, int minX, int maxX, int minY, int maxY,
            int padTiles,
            out int outX, out int outY, out int outW, out int outH)
        {
            if (fullW <= 0 || fullH <= 0 || !foundLiquid || minX > maxX || minY > maxY)
            {
                outX = fullX;
                outY = fullY;
                outW = fullW;
                outH = fullH;
                return false;
            }

            int fullRight = fullX + fullW;
            int fullBottom = fullY + fullH;

            int x0 = minX - padTiles;
            int y0 = minY - padTiles;
            int x1 = maxX + padTiles + 1;
            int y1 = maxY + padTiles + 1;

            if (x0 < fullX) x0 = fullX;
            if (y0 < fullY) y0 = fullY;
            if (x1 > fullRight) x1 = fullRight;
            if (y1 > fullBottom) y1 = fullBottom;

            outX = x0;
            outY = y0;
            outW = x1 > x0 ? x1 - x0 : 0;
            outH = y1 > y0 ? y1 - y0 : 0;
            return outW > 0 && outH > 0;
        }

        /// <summary>
        /// When LiquidRenderer._drawArea is shrunk to a tight liquid box inside the full viewport,
        /// any tile inside the full viewport but outside the tight box is guaranteed to have no liquid,
        /// so HasFullWater must return false (vanilla returns true on out-of-range indices).
        /// </summary>
        public static bool IsKnownDryOutsideTightBox(
            int x, int y,
            int fullX, int fullY, int fullW, int fullH,
            int tightX, int tightY, int tightW, int tightH)
        {
            bool insideFull = x >= fullX && x < fullX + fullW && y >= fullY && y < fullY + fullH;
            if (!insideFull) return false;
            bool insideTight = x >= tightX && x < tightX + tightW && y >= tightY && y < tightY + tightH;
            return !insideTight;
        }
    }
}
