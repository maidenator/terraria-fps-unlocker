using System;

#nullable disable

namespace TerrariaFpsStub
{
    /// <summary>
    /// Bounded, zero-allocation-on-hit 2-way set-associative cache for Terraria text layout:
    /// - DynamicSpriteFont.MeasureString(text) keyed by (fontId, text) -> (width, height)
    /// - ChatManager.GetStringSize(font, text, baseScale, maxWidth) keyed by
    ///   (fontId, text, scaleX, scaleY, maxWidth) -> (width, height)
    ///
    /// Pure .NET Framework 4.8 logic with no Harmony or Terraria dependencies so it can be
    /// linked directly into TerrariaFpsUnlocker.Tests. Not thread-safe; callers must restrict
    /// access to the game's main thread.
    /// </summary>
    internal sealed class TextLayoutCache
    {
        public const int DefaultCapacity = 512;
        public const int MaxCachedTextLength = 512;

        private struct MeasureEntry
        {
            public int Hash;
            public int FontId;
            public string Text;
            public float Width;
            public float Height;
        }

        private struct SizeEntry
        {
            public int Hash;
            public int FontId;
            public string Text;
            public float ScaleX;
            public float ScaleY;
            public float MaxWidth;
            public float Width;
            public float Height;
        }

        private readonly int _setMask;
        private readonly MeasureEntry[] _measureEntries;
        private readonly byte[] _measureMru;
        private readonly SizeEntry[] _sizeEntries;
        private readonly byte[] _sizeMru;

        public long MeasureHits { get; private set; }
        public long MeasureMisses { get; private set; }
        public long SizeHits { get; private set; }
        public long SizeMisses { get; private set; }

        public int Capacity { get; }

        public TextLayoutCache(int capacity = DefaultCapacity)
        {
            int cap = NormalizeCapacity(capacity);
            Capacity = cap;
            int setCount = cap >> 1;
            _setMask = setCount - 1;

            _measureEntries = new MeasureEntry[cap];
            _measureMru = new byte[setCount];
            _sizeEntries = new SizeEntry[cap];
            _sizeMru = new byte[setCount];
        }

        /// <summary>
        /// Looks up a cached DynamicSpriteFont.MeasureString(text) result.
        /// Returns true on hit with zero heap allocations.
        /// </summary>
        public bool TryGetMeasure(int fontId, string text, out float width, out float height)
        {
            if (fontId < 0 || string.IsNullOrEmpty(text) || text.Length > MaxCachedTextLength)
            {
                width = 0f;
                height = 0f;
                return false;
            }

            int hash = ComputeMeasureHash(fontId, text);
            int set = hash & _setMask;
            int i0 = set << 1;

            MeasureEntry e0 = _measureEntries[i0];
            if (e0.Text != null && e0.Hash == hash && e0.FontId == fontId &&
                string.Equals(e0.Text, text, StringComparison.Ordinal))
            {
                _measureMru[set] = 0;
                MeasureHits++;
                width = e0.Width;
                height = e0.Height;
                return true;
            }

            int i1 = i0 + 1;
            MeasureEntry e1 = _measureEntries[i1];
            if (e1.Text != null && e1.Hash == hash && e1.FontId == fontId &&
                string.Equals(e1.Text, text, StringComparison.Ordinal))
            {
                _measureMru[set] = 1;
                MeasureHits++;
                width = e1.Width;
                height = e1.Height;
                return true;
            }

            MeasureMisses++;
            width = 0f;
            height = 0f;
            return false;
        }

        /// <summary>
        /// Stores a DynamicSpriteFont.MeasureString(text) result, evicting the LRU way in its set.
        /// </summary>
        public void StoreMeasure(int fontId, string text, float width, float height)
        {
            if (fontId < 0 || string.IsNullOrEmpty(text) || text.Length > MaxCachedTextLength)
                return;

            int hash = ComputeMeasureHash(fontId, text);
            int set = hash & _setMask;
            int i0 = set << 1;
            int i1 = i0 + 1;

            int target;
            if (_measureEntries[i0].Text == null ||
                (_measureEntries[i0].Hash == hash && _measureEntries[i0].FontId == fontId &&
                 string.Equals(_measureEntries[i0].Text, text, StringComparison.Ordinal)))
            {
                target = i0;
            }
            else if (_measureEntries[i1].Text == null ||
                (_measureEntries[i1].Hash == hash && _measureEntries[i1].FontId == fontId &&
                 string.Equals(_measureEntries[i1].Text, text, StringComparison.Ordinal)))
            {
                target = i1;
            }
            else
            {
                // Evict the least-recently-used way in this 2-way set
                target = _measureMru[set] == 0 ? i1 : i0;
            }

            _measureEntries[target].Hash = hash;
            _measureEntries[target].FontId = fontId;
            _measureEntries[target].Text = text;
            _measureEntries[target].Width = width;
            _measureEntries[target].Height = height;
            _measureMru[set] = (byte)(target & 1);
        }

        /// <summary>
        /// Looks up a cached ChatManager.GetStringSize(font, text, baseScale, maxWidth) result.
        /// Skips strings with dynamic-width tags (e.g. [g:...], [i:...], [a:...]).
        /// </summary>
        public bool TryGetStringSize(
            int fontId,
            string text,
            float scaleX,
            float scaleY,
            float maxWidth,
            out float width,
            out float height)
        {
            if (fontId < 0 || !IsCacheableSizeText(text) ||
                float.IsNaN(scaleX) || float.IsNaN(scaleY) || float.IsNaN(maxWidth))
            {
                width = 0f;
                height = 0f;
                return false;
            }

            int hash = ComputeSizeHash(fontId, text, scaleX, scaleY, maxWidth);
            int set = hash & _setMask;
            int i0 = set << 1;

            SizeEntry e0 = _sizeEntries[i0];
            if (e0.Text != null && e0.Hash == hash && e0.FontId == fontId &&
                e0.ScaleX == scaleX && e0.ScaleY == scaleY && e0.MaxWidth == maxWidth &&
                string.Equals(e0.Text, text, StringComparison.Ordinal))
            {
                _sizeMru[set] = 0;
                SizeHits++;
                width = e0.Width;
                height = e0.Height;
                return true;
            }

            int i1 = i0 + 1;
            SizeEntry e1 = _sizeEntries[i1];
            if (e1.Text != null && e1.Hash == hash && e1.FontId == fontId &&
                e1.ScaleX == scaleX && e1.ScaleY == scaleY && e1.MaxWidth == maxWidth &&
                string.Equals(e1.Text, text, StringComparison.Ordinal))
            {
                _sizeMru[set] = 1;
                SizeHits++;
                width = e1.Width;
                height = e1.Height;
                return true;
            }

            SizeMisses++;
            width = 0f;
            height = 0f;
            return false;
        }

        /// <summary>
        /// Stores a ChatManager.GetStringSize result, evicting the LRU way in its set.
        /// </summary>
        public void StoreStringSize(
            int fontId,
            string text,
            float scaleX,
            float scaleY,
            float maxWidth,
            float width,
            float height)
        {
            if (fontId < 0 || !IsCacheableSizeText(text) ||
                float.IsNaN(scaleX) || float.IsNaN(scaleY) || float.IsNaN(maxWidth))
                return;

            int hash = ComputeSizeHash(fontId, text, scaleX, scaleY, maxWidth);
            int set = hash & _setMask;
            int i0 = set << 1;
            int i1 = i0 + 1;

            int target;
            if (_sizeEntries[i0].Text == null ||
                (_sizeEntries[i0].Hash == hash && _sizeEntries[i0].FontId == fontId &&
                 _sizeEntries[i0].ScaleX == scaleX && _sizeEntries[i0].ScaleY == scaleY &&
                 _sizeEntries[i0].MaxWidth == maxWidth &&
                 string.Equals(_sizeEntries[i0].Text, text, StringComparison.Ordinal)))
            {
                target = i0;
            }
            else if (_sizeEntries[i1].Text == null ||
                (_sizeEntries[i1].Hash == hash && _sizeEntries[i1].FontId == fontId &&
                 _sizeEntries[i1].ScaleX == scaleX && _sizeEntries[i1].ScaleY == scaleY &&
                 _sizeEntries[i1].MaxWidth == maxWidth &&
                 string.Equals(_sizeEntries[i1].Text, text, StringComparison.Ordinal)))
            {
                target = i1;
            }
            else
            {
                target = _sizeMru[set] == 0 ? i1 : i0;
            }

            _sizeEntries[target].Hash = hash;
            _sizeEntries[target].FontId = fontId;
            _sizeEntries[target].Text = text;
            _sizeEntries[target].ScaleX = scaleX;
            _sizeEntries[target].ScaleY = scaleY;
            _sizeEntries[target].MaxWidth = maxWidth;
            _sizeEntries[target].Width = width;
            _sizeEntries[target].Height = height;
            _sizeMru[set] = (byte)(target & 1);
        }

        /// <summary>
        /// Returns true if a chat/UI string's measured size depends only on font, scale, maxWidth,
        /// and culture (plain text or static color/name/plain tags). Rejects dynamic-width tags
        /// like [g:...] (gamepad glyph scale/style), [i:...] (item icons), or [a:...] (achievements).
        /// </summary>
        public static bool IsCacheableSizeText(string text)
        {
            if (string.IsNullOrEmpty(text) || text.Length > MaxCachedTextLength)
                return false;

            int idx = text.IndexOf('[');
            if (idx < 0)
                return true;

            int len = text.Length;
            while (idx >= 0)
            {
                int tagStart = idx + 1;
                int scan = tagStart;
                while (scan < len)
                {
                    char ch = text[scan];
                    if (ch == ':' || ch == '/')
                    {
                        // Found a potential chat tag "[tag:..." or "[tag/..."
                        int tagLen = scan - tagStart;
                        if (tagLen == 1)
                        {
                            char t = text[tagStart];
                            if (t != 'c' && t != 'C' && t != 'n' && t != 'N' && t != 'p' && t != 'P')
                                return false;
                        }
                        else if (tagLen > 1)
                        {
                            // Reject multi-character tags (e.g. [color:...], [glyph:...], [item:...], [a:...])
                            // unless it is specifically "color" or "name" or "plain"
                            if (!IsStaticMultiCharTag(text, tagStart, tagLen))
                                return false;
                        }
                        break;
                    }
                    if (ch == ']' || ch == '[')
                        break;
                    scan++;
                }

                idx = scan < len ? text.IndexOf('[', scan == idx ? idx + 1 : scan) : -1;
            }

            return true;
        }

        private static bool IsStaticMultiCharTag(string text, int start, int length)
        {
            if (length == 5)
            {
                return string.Compare(text, start, "color", 0, 5, StringComparison.OrdinalIgnoreCase) == 0
                    || string.Compare(text, start, "plain", 0, 5, StringComparison.OrdinalIgnoreCase) == 0;
            }
            if (length == 4)
            {
                return string.Compare(text, start, "name", 0, 4, StringComparison.OrdinalIgnoreCase) == 0;
            }
            return false;
        }

        public void Clear()
        {
            Array.Clear(_measureEntries, 0, _measureEntries.Length);
            Array.Clear(_measureMru, 0, _measureMru.Length);
            Array.Clear(_sizeEntries, 0, _sizeEntries.Length);
            Array.Clear(_sizeMru, 0, _sizeMru.Length);
        }

        public void ResetStats()
        {
            MeasureHits = 0;
            MeasureMisses = 0;
            SizeHits = 0;
            SizeMisses = 0;
        }

        private static int NormalizeCapacity(int capacity)
        {
            if (capacity < 4) return 4;
            // Round up to next power of two, capped at 4096
            int cap = 4;
            while (cap < capacity && cap < 4096)
                cap <<= 1;
            return cap;
        }

        private static int ComputeMeasureHash(int fontId, string text)
        {
            unchecked
            {
                int h = text.GetHashCode();
                h = (h * 397) ^ fontId;
                h ^= (int)((uint)h >> 16);
                return h;
            }
        }

        private static int ComputeSizeHash(int fontId, string text, float scaleX, float scaleY, float maxWidth)
        {
            unchecked
            {
                int h = text.GetHashCode();
                h = (h * 397) ^ fontId;
                h = (h * 397) ^ scaleX.GetHashCode();
                h = (h * 397) ^ scaleY.GetHashCode();
                h = (h * 397) ^ maxWidth.GetHashCode();
                h ^= (int)((uint)h >> 16);
                return h;
            }
        }
    }
}
