using System;
using System.Collections.Generic;

#nullable disable

namespace TerrariaFpsStub
{
    /// <summary>
    /// Zero-allocation, order-preserving 2-pass partitioner for NextNatureRenderer._entries.
    /// Moves all glowmask entries after all base nature entries while preserving the exact
    /// relative draw order within each group. In biomes with alternating base/glowmask entries
    /// (such as Ash Wood forests and Ash Vines in the Underworld), this collapses hundreds of
    /// per-tile SpriteBatch texture flushes down to a handful of batched draw calls.
    /// </summary>
    internal sealed class NatureEntryPartitioner<TEntry>
    {
        private readonly Func<TEntry, bool> _isGlowMask;
        private TEntry[] _glowScratch;

        public NatureEntryPartitioner(Func<TEntry, bool> isGlowMask, int initialCapacity = 256)
        {
            _isGlowMask = isGlowMask ?? throw new ArgumentNullException(nameof(isGlowMask));
            _glowScratch = new TEntry[initialCapacity > 0 ? initialCapacity : 256];
        }

        /// <summary>
        /// Stably partitions <paramref name="entries"/> in-place so all non-glowmask entries
        /// precede all glowmask entries. Returns the number of glowmask entries moved, or 0
        /// if the list was already partitioned or contained no glowmasks.
        /// </summary>
        public int Partition(List<TEntry> entries)
        {
            if (entries == null) return 0;

            int count = entries.Count;
            if (count <= 1) return 0;

            // Fast scan: find the first glowmask entry. Normal biomes with no glowmasks
            // exit here without writing a single element.
            int firstGlow = -1;
            for (int i = 0; i < count; i++)
            {
                if (_isGlowMask(entries[i]))
                {
                    firstGlow = i;
                    break;
                }
            }

            if (firstGlow < 0 || firstGlow == count - 1)
            {
                return 0;
            }

            int writeIdx = firstGlow;
            int glowCount = 0;

            if (_glowScratch.Length == 0)
            {
                _glowScratch = new TEntry[256];
            }
            _glowScratch[glowCount++] = entries[firstGlow];

            for (int i = firstGlow + 1; i < count; i++)
            {
                TEntry item = entries[i];
                if (_isGlowMask(item))
                {
                    if (glowCount == _glowScratch.Length)
                    {
                        Array.Resize(ref _glowScratch, _glowScratch.Length * 2);
                    }
                    _glowScratch[glowCount++] = item;
                }
                else
                {
                    entries[writeIdx++] = item;
                }
            }

            // If no non-glowmask entries appeared after firstGlow, the list was already partitioned.
            if (writeIdx == firstGlow)
            {
                return 0;
            }

            for (int k = 0; k < glowCount; k++)
            {
                entries[writeIdx + k] = _glowScratch[k];
            }

            return glowCount;
        }
    }
}
