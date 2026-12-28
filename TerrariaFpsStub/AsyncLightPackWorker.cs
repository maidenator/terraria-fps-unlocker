using System;
using System.Threading;

#nullable disable

namespace TerrariaFpsStub
{
    /// <summary>
    /// Persistent background worker that packs column-major LightMap RGB float grids into
    /// row-major XNA ABGR uint[] pixel buffers off the main/graphics thread.
    /// Uses pre-allocated double-buffered staging inputs and a lock-free triple-buffered output
    /// mailbox so the main thread never blocks, never allocates in steady state, and can safely
    /// upload its consumed uint[] while the worker packs subsequent frames.
    /// </summary>
    internal sealed class AsyncLightPackWorker : IDisposable
    {
        public const int MaxWidth = 512;
        public const int MaxHeight = 512;
        public const int MaxCells = MaxWidth * MaxHeight;
        public const int DefaultInitialCapacityCells = 256 * 160;

        public delegate void VisionOverlayCallback(
            uint[] pixels,
            int areaX,
            int areaY,
            int width,
            int height,
            int visionMask);

        private sealed class InputSlot
        {
            public float[] Rgb;
            public int AreaX;
            public int AreaY;
            public int Width;
            public int Height;
            public float GlobalBrightness;
            public int VisionMask;
            public VisionOverlayCallback VisionOverlay;
            public int Generation;
        }

        private sealed class OutputSlot
        {
            public uint[] Pixels;
            public int AreaX;
            public int AreaY;
            public int Width;
            public int Height;
            public int Sequence;
            public int Generation;
        }

        // Input staging state (protected by _inputLock only for tiny index handoffs)
        private readonly object _inputLock = new object();
        private readonly InputSlot[] _inSlots;
        private int _workerInSlot = -1;
        private int _writerInSlot = -1;
        private int _pendingInSlot = -1;
        private int _writerMaxW;
        private int _writerMaxH;
        private int _writerGen;

        // Output triple-buffer mailbox (lock-free between single worker producer and main consumer)
        private readonly OutputSlot[] _outSlots;
        private int _workerOutSlot = 0;
        private int _mailboxOutSlot = 1;
        private int _consumerOutSlot = 2;
        private int _sequenceCounter;
        private long _latestPublishedGenSeq;

        // Lifecycle & synchronization
        private readonly AutoResetEvent _wakeEvent;
        private readonly Thread _workerThread;
        private int _generation = 1;
        private volatile bool _shutdownRequested;
        private volatile bool _isRunning;
        private int _shutdownOnce;

        // Diagnostic counters
        private long _submittedFrames;
        private long _completedFrames;
        private long _droppedSubmissions;
        private long _consumedFrames;
        private long _overlayErrors;
        private long _workerErrors;

        public long SubmittedFrames => Interlocked.Read(ref _submittedFrames);
        public long CompletedFrames => Interlocked.Read(ref _completedFrames);
        public long DroppedSubmissions => Interlocked.Read(ref _droppedSubmissions);
        public long ConsumedFrames => Interlocked.Read(ref _consumedFrames);
        public long OverlayErrors => Interlocked.Read(ref _overlayErrors);
        public long WorkerErrors => Interlocked.Read(ref _workerErrors);
        public bool IsRunning => _isRunning;
        public bool IsShutdown => _shutdownRequested;

        public AsyncLightPackWorker(int initialCapacityCells = DefaultInitialCapacityCells)
        {
            if (initialCapacityCells < 1) initialCapacityCells = 1;
            if (initialCapacityCells > MaxCells) initialCapacityCells = MaxCells;

            _inSlots = new InputSlot[2];
            for (int i = 0; i < _inSlots.Length; i++)
            {
                _inSlots[i] = new InputSlot
                {
                    Rgb = new float[initialCapacityCells * 3]
                };
            }

            _outSlots = new OutputSlot[3];
            for (int i = 0; i < _outSlots.Length; i++)
            {
                _outSlots[i] = new OutputSlot
                {
                    Pixels = new uint[initialCapacityCells]
                };
            }

            _wakeEvent = new AutoResetEvent(false);
            _workerThread = new Thread(WorkerLoop)
            {
                Name = "TerrariaFpsStub.LightPack",
                IsBackground = true
            };
            _isRunning = true;
            _workerThread.Start();
        }

        /// <summary>
        /// Clamps width and height to [0, MaxWidth] x [0, MaxHeight].
        /// </summary>
        public static void ClampDimensions(int width, int height, out int clampedWidth, out int clampedHeight)
        {
            if (width <= 0 || height <= 0)
            {
                clampedWidth = 0;
                clampedHeight = 0;
                return;
            }
            clampedWidth = width > MaxWidth ? MaxWidth : width;
            clampedHeight = height > MaxHeight ? MaxHeight : height;
        }

        /// <summary>
        /// Reserves an idle staging float[] buffer on the main thread with zero steady-state allocations.
        /// Caller must follow a true return with either CommitSubmit(...) or AbortSubmit().
        /// </summary>
        public bool TryBeginSubmit(
            int width,
            int height,
            out float[] rgbBuffer,
            out int clampedWidth,
            out int clampedHeight)
        {
            rgbBuffer = null;
            ClampDimensions(width, height, out clampedWidth, out clampedHeight);
            if (clampedWidth <= 0 || clampedHeight <= 0 || _shutdownRequested)
                return false;

            int chosen;
            int gen;
            lock (_inputLock)
            {
                if (_shutdownRequested || _writerInSlot != -1)
                {
                    if (!_shutdownRequested)
                        Interlocked.Increment(ref _droppedSubmissions);
                    clampedWidth = 0;
                    clampedHeight = 0;
                    return false;
                }

                if (_workerInSlot == -1)
                {
                    // Prefer the slot that is not currently queued so an awakening worker can
                    // still pick up the queued slot while the main thread fills the other one.
                    chosen = _pendingInSlot == 0 ? 1 : 0;
                }
                else
                {
                    chosen = 1 - _workerInSlot;
                    if (_pendingInSlot == chosen)
                    {
                        // Overwrite unstarted pending frame (coalesce to latest).
                        _pendingInSlot = -1;
                        Interlocked.Increment(ref _droppedSubmissions);
                    }
                }

                _writerInSlot = chosen;
                _writerMaxW = clampedWidth;
                _writerMaxH = clampedHeight;
                gen = Volatile.Read(ref _generation);
                _writerGen = gen;
            }

            InputSlot slot = _inSlots[chosen];
            int requiredFloats = clampedWidth * clampedHeight * 3;
            if (slot.Rgb == null || slot.Rgb.Length < requiredFloats)
            {
                slot.Rgb = new float[requiredFloats];
            }

            rgbBuffer = slot.Rgb;
            return true;
        }

        /// <summary>
        /// Publishes the buffer reserved by TryBeginSubmit and wakes the background worker.
        /// </summary>
        public void CommitSubmit(
            int areaX,
            int areaY,
            int width,
            int height,
            float globalBrightness,
            int visionMask = 0,
            VisionOverlayCallback visionOverlay = null)
        {
            bool shouldWake = false;
            lock (_inputLock)
            {
                int slotIdx = _writerInSlot;
                if (slotIdx < 0) return;
                _writerInSlot = -1;

                int maxW = _writerMaxW;
                int maxH = _writerMaxH;
                int writerGen = _writerGen;
                _writerMaxW = 0;
                _writerMaxH = 0;

                if (_shutdownRequested || writerGen != Volatile.Read(ref _generation))
                    return;

                if (width <= 0 || height <= 0)
                    return;
                if (width > maxW) width = maxW;
                if (height > maxH) height = maxH;

                InputSlot slot = _inSlots[slotIdx];
                slot.AreaX = areaX;
                slot.AreaY = areaY;
                slot.Width = width;
                slot.Height = height;
                slot.GlobalBrightness = globalBrightness;
                slot.VisionMask = visionMask;
                slot.VisionOverlay = visionOverlay;
                slot.Generation = writerGen;

                if (_pendingInSlot != -1 && _pendingInSlot != slotIdx)
                {
                    Interlocked.Increment(ref _droppedSubmissions);
                }

                _pendingInSlot = slotIdx;
                Interlocked.Increment(ref _submittedFrames);
                shouldWake = true;
            }

            if (shouldWake)
            {
                SignalWorker();
            }
        }

        /// <summary>
        /// Releases a staging buffer reserved by TryBeginSubmit without waking the worker.
        /// </summary>
        public void AbortSubmit()
        {
            lock (_inputLock)
            {
                _writerInSlot = -1;
                _writerMaxW = 0;
                _writerMaxH = 0;
            }
        }

        /// <summary>
        /// Convenience helper that copies a column-major RGB float array (3 floats per cell,
        /// layout [x * height + y]) into the idle staging slot and wakes the worker.
        /// Oversized dimensions are clamped to [MaxWidth, MaxHeight] safely.
        /// </summary>
        public bool SubmitRawRgb(
            float[] srcRgb,
            int areaX,
            int areaY,
            int width,
            int height,
            float globalBrightness,
            int visionMask = 0,
            VisionOverlayCallback visionOverlay = null)
        {
            if (srcRgb == null || width <= 0 || height <= 0 || _shutdownRequested)
                return false;

            long srcCells = (long)width * height;
            if (srcCells <= 0 || srcCells * 3L > srcRgb.Length)
                return false;

            if (!TryBeginSubmit(width, height, out float[] dstRgb, out int clampedW, out int clampedH))
                return false;

            if (clampedH == height)
            {
                Buffer.BlockCopy(srcRgb, 0, dstRgb, 0, clampedW * clampedH * 3 * sizeof(float));
            }
            else
            {
                int srcColBytes = height * 3 * sizeof(float);
                int dstColBytes = clampedH * 3 * sizeof(float);
                for (int x = 0; x < clampedW; x++)
                {
                    Buffer.BlockCopy(srcRgb, x * srcColBytes, dstRgb, x * dstColBytes, dstColBytes);
                }
            }

            CommitSubmit(areaX, areaY, clampedW, clampedH, globalBrightness, visionMask, visionOverlay);
            return true;
        }

        /// <summary>
        /// Non-blocking consumption of the latest packed LightMap buffer on the main thread.
        /// Returns true and updates lastConsumedSeq if a newer (or re-requested via seq == 0)
        /// packed buffer is available. The returned uint[] remains safe from worker overwrite
        /// until the next TryConsumePacked call claims a newer buffer.
        /// </summary>
        public bool TryConsumePacked(
            ref int lastConsumedSeq,
            out uint[] pixels,
            out int areaX,
            out int areaY,
            out int width,
            out int height)
        {
            pixels = null;
            areaX = 0;
            areaY = 0;
            width = 0;
            height = 0;

            if (_shutdownRequested)
                return false;

            int currentGen = Volatile.Read(ref _generation);
            long genSeq = Interlocked.Read(ref _latestPublishedGenSeq);
            int pubGen = (int)(genSeq >> 32);
            int pubSeq = (int)(uint)genSeq;

            if (pubGen != currentGen || pubSeq == 0)
                return false;

            if (lastConsumedSeq != 0 && unchecked(pubSeq - lastConsumedSeq) <= 0)
                return false;

            OutputSlot current = _outSlots[_consumerOutSlot];
            if (current.Generation != currentGen || current.Sequence == 0 || unchecked(pubSeq - current.Sequence) > 0)
            {
                int swapped = Interlocked.Exchange(ref _mailboxOutSlot, _consumerOutSlot);
                _consumerOutSlot = swapped;
                current = _outSlots[_consumerOutSlot];
            }

            if (current.Generation != currentGen || current.Sequence == 0)
                return false;

            if (lastConsumedSeq != 0 && unchecked(current.Sequence - lastConsumedSeq) <= 0)
                return false;

            lastConsumedSeq = current.Sequence;
            pixels = current.Pixels;
            areaX = current.AreaX;
            areaY = current.AreaY;
            width = current.Width;
            height = current.Height;
            Interlocked.Increment(ref _consumedFrames);
            return true;
        }

        /// <summary>
        /// Invalidates any pending, in-flight, or previously published LightMap frames without
        /// stopping the worker thread (e.g. on graphics device loss or world transition).
        /// </summary>
        public void Reset()
        {
            lock (_inputLock)
            {
                Interlocked.Increment(ref _generation);
                _pendingInSlot = -1;
            }
            Interlocked.Exchange(ref _latestPublishedGenSeq, 0L);
        }

        /// <summary>
        /// Resets diagnostic counters without affecting worker state.
        /// </summary>
        public void ResetStats()
        {
            Interlocked.Exchange(ref _submittedFrames, 0L);
            Interlocked.Exchange(ref _completedFrames, 0L);
            Interlocked.Exchange(ref _droppedSubmissions, 0L);
            Interlocked.Exchange(ref _consumedFrames, 0L);
            Interlocked.Exchange(ref _overlayErrors, 0L);
            Interlocked.Exchange(ref _workerErrors, 0L);
        }

        /// <summary>
        /// Stops the background worker thread cleanly, waiting up to timeoutMs for exit.
        /// Safe to call multiple times.
        /// </summary>
        public void Shutdown(int timeoutMs = 200)
        {
            if (Interlocked.Exchange(ref _shutdownOnce, 1) != 0)
                return;

            lock (_inputLock)
            {
                _shutdownRequested = true;
                _pendingInSlot = -1;
                Interlocked.Increment(ref _generation);
            }
            Interlocked.Exchange(ref _latestPublishedGenSeq, 0L);

            SignalWorker();

            if (timeoutMs < 0) timeoutMs = 0;
            bool joined = false;
            try
            {
                if (_workerThread != null && _workerThread.IsAlive)
                {
                    joined = _workerThread.Join(timeoutMs);
                }
                else
                {
                    joined = true;
                }
            }
            catch
            {
            }

            if (joined)
            {
                try { _wakeEvent.Dispose(); } catch { }
            }
        }

        public void Dispose()
        {
            Shutdown();
        }

        private void SignalWorker()
        {
            try
            {
                _wakeEvent.Set();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private void WorkerLoop()
        {
            try
            {
                while (!_shutdownRequested)
                {
                    try
                    {
                        _wakeEvent.WaitOne();
                    }
                    catch (ObjectDisposedException)
                    {
                        break;
                    }

                    while (!_shutdownRequested)
                    {
                        int inSlotIdx;
                        lock (_inputLock)
                        {
                            if (_shutdownRequested)
                            {
                                _workerInSlot = -1;
                                break;
                            }

                            inSlotIdx = _pendingInSlot;
                            if (inSlotIdx < 0)
                            {
                                _workerInSlot = -1;
                                break;
                            }

                            _pendingInSlot = -1;
                            _workerInSlot = inSlotIdx;
                        }

                        try
                        {
                            ProcessInputSlot(_inSlots[inSlotIdx]);
                        }
                        catch
                        {
                            Interlocked.Increment(ref _workerErrors);
                        }
                        finally
                        {
                            lock (_inputLock)
                            {
                                if (_workerInSlot == inSlotIdx)
                                    _workerInSlot = -1;
                            }
                        }
                    }
                }
            }
            finally
            {
                _isRunning = false;
            }
        }

        private void ProcessInputSlot(InputSlot input)
        {
            int jobGen = input.Generation;
            if (_shutdownRequested || jobGen != Volatile.Read(ref _generation))
                return;

            int width = input.Width;
            int height = input.Height;
            float[] rgb = input.Rgb;
            if (width <= 0 || height <= 0 || rgb == null)
                return;

            int cellCount = width * height;
            if (rgb.Length < cellCount * 3)
                return;

            OutputSlot output = _outSlots[_workerOutSlot];
            if (output.Pixels == null || output.Pixels.Length < cellCount)
            {
                output.Pixels = new uint[cellCount];
            }

            uint[] pixels = output.Pixels;
            float brightness = input.GlobalBrightness;

            // Column-major LightMap RGB [x * height + y] -> Row-major XNA Texture2D [y * width + x].
            // Outer loop over x streams the larger float[] input sequentially through hardware prefetch.
            int src = 0;
            for (int x = 0; x < width; x++)
            {
                int dst = x;
                for (int y = 0; y < height; y++)
                {
                    pixels[dst] = GpuLightingMath.PackRgb(rgb[src], rgb[src + 1], rgb[src + 2], brightness);
                    src += 3;
                    dst += width;
                }
            }

            if (_shutdownRequested || jobGen != Volatile.Read(ref _generation))
                return;

            int visionMask = input.VisionMask;
            VisionOverlayCallback overlay = input.VisionOverlay;
            if (visionMask != 0 && overlay != null)
            {
                try
                {
                    overlay(pixels, input.AreaX, input.AreaY, width, height, visionMask);
                }
                catch
                {
                    Interlocked.Increment(ref _overlayErrors);
                }
            }

            if (_shutdownRequested || jobGen != Volatile.Read(ref _generation))
                return;

            int nextSeq = Interlocked.Increment(ref _sequenceCounter);
            if (nextSeq == 0)
                nextSeq = Interlocked.Increment(ref _sequenceCounter);

            output.AreaX = input.AreaX;
            output.AreaY = input.AreaY;
            output.Width = width;
            output.Height = height;
            output.Generation = jobGen;
            output.Sequence = nextSeq;

            // Publish completed buffer into the lock-free mailbox before updating the sequence tag.
            int prevMailbox = Interlocked.Exchange(ref _mailboxOutSlot, _workerOutSlot);
            _workerOutSlot = prevMailbox;

            if (!_shutdownRequested && jobGen == Volatile.Read(ref _generation))
            {
                Interlocked.Increment(ref _completedFrames);
                long genSeq = ((long)jobGen << 32) | (uint)nextSeq;
                Interlocked.Exchange(ref _latestPublishedGenSeq, genSeq);
            }
        }
    }
}
