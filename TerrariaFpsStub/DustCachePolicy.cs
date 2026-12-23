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
        public const int MaxCachedSprites = 4096;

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
