using System;

#nullable disable

namespace TerrariaFpsStub
{
    /// <summary>
    /// Pure cache-eligibility logic for same-tick dust SpriteBatch replay.
    /// Compiled into both net48 (TerrariaFpsStub) and net8.0-windows tests.
    /// </summary>
    internal static class DustCachePolicy
    {
        public const float MaxCameraDeltaPx = 96f;
        // Also the ceiling for GpuSpriteVertexCache: 8192 quads * 4 vertices is the most a signed 16-bit index can address.
        public const int MaxCachedSprites = 8192;

        /// <summary>
        /// Interpolation fraction used whenever dust is drawn into the cache. Replays show the captured
        /// positions for the whole tick, so capturing at the live fraction would bake a different offset
        /// into every tick. Halfway keeps cached dust closest, on average, to live-interpolated entities.
        /// </summary>
        public const float CaptureFraction = 0.5f;

        public static float DrawFraction(float liveFraction, bool drawIsCached) =>
            drawIsCached ? CaptureFraction : liveFraction;

        public static bool CanReplay(
            bool cacheValid,
            bool isInMenu,
            uint cachedTick,
            uint currentTick,
            int cachedWidth,
            int cachedHeight,
            int currentWidth,
            int currentHeight,
            int cachedGeneration,
            int currentGeneration,
            float cachedScreenX,
            float cachedScreenY,
            float currentScreenX,
            float currentScreenY)
        {
            if (!cacheValid || isInMenu) return false;
            if (cachedTick != currentTick) return false;
            if (cachedWidth != currentWidth || cachedHeight != currentHeight) return false;
            if (cachedGeneration != currentGeneration) return false;

            float dx = currentScreenX - cachedScreenX;
            float dy = currentScreenY - cachedScreenY;
            if (dx < -MaxCameraDeltaPx || dx > MaxCameraDeltaPx) return false;
            if (dy < -MaxCameraDeltaPx || dy > MaxCameraDeltaPx) return false;
            return true;
        }
    }
}
