using System;

#nullable disable

namespace TerrariaFpsStub
{
    internal struct ScrollCopyPlan
    {
        public bool Valid;
        public int SrcX, SrcY, DstX, DstY, CopyW, CopyH;
        public bool HasStrip1;
        public int Strip1X0, Strip1X1, Strip1Y0, Strip1Y1;
        public bool HasStrip2;
        public int Strip2X0, Strip2X1, Strip2Y0, Strip2Y1;
    }

    internal static class GpuLightingMath
    {
        public static void ComputeLightTransform(
            int targetWidth, int targetHeight,
            float targetPosX, float targetPosY,
            int areaX, int areaY, int lightWidth, int lightHeight,
            out float scaleX, out float scaleY, out float offsetX, out float offsetY)
        {
            if (lightWidth <= 0 || lightHeight <= 0 || targetWidth <= 0 || targetHeight <= 0)
            {
                scaleX = 1f; scaleY = 1f; offsetX = 0f; offsetY = 0f;
                return;
            }
            float invW = 1f / lightWidth;
            float invH = 1f / lightHeight;
            scaleX = (targetWidth * (1f / 16f)) * invW;
            scaleY = (targetHeight * (1f / 16f)) * invH;
            offsetX = (targetPosX * (1f / 16f) - areaX) * invW;
            offsetY = (targetPosY * (1f / 16f) - areaY) * invH;
        }

        /// <summary>World tiles a target can show, padded for sprites that overhang their tile.</summary>
        public static void TargetTileBounds(
            float posX, float posY, int width, int height,
            out int minX, out int maxX, out int minY, out int maxY)
        {
            minX = (int)Math.Floor(posX / 16.0) - 4;
            maxX = (int)Math.Ceiling((posX + width) / 16.0) + 4;
            minY = (int)Math.Floor(posY / 16.0) - 4;
            maxY = (int)Math.Ceiling((posY + height) / 16.0) + 4;
        }

        public const int VisionSpelunker = 1;
        public const int VisionDangerSense = 2;
        public const int VisionBiomeSight = 4;

        public static uint MergeMinRgb(uint pixel, uint minR, uint minG, uint minB)
        {
            uint r = pixel & 0xFFu;
            uint g = (pixel >> 8) & 0xFFu;
            uint b = (pixel >> 16) & 0xFFu;
            if (minR > 255u) minR = 255u;
            if (minG > 255u) minG = 255u;
            if (minB > 255u) minB = 255u;
            if (r < minR) r = minR;
            if (g < minG) g = minG;
            if (b < minB) b = minB;
            return (pixel & 0xFF000000u) | r | (g << 8) | (b << 16);
        }

        public static uint PackRgb(float r, float g, float b, float globalBrightness)
        {
            float scale = globalBrightness * 255f;
            int ri = (int)(r * scale);
            int gi = (int)(g * scale);
            int bi = (int)(b * scale);
            if (ri < 0) ri = 0; else if (ri > 255) ri = 255;
            if (gi < 0) gi = 0; else if (gi > 255) gi = 255;
            if (bi < 0) bi = 0; else if (bi > 255) bi = 255;
            return (uint)ri | ((uint)gi << 8) | ((uint)bi << 16) | 0xFF000000u;
        }

        public static bool CanScrollIncrementally(int dxPixels, int dyPixels, int targetWidth, int targetHeight)
        {
            if (targetWidth <= 128 || targetHeight <= 128) return false;
            int absX = dxPixels < 0 ? -dxPixels : dxPixels;
            int absY = dyPixels < 0 ? -dyPixels : dyPixels;
            if (absX == 0 && absY == 0) return false;
            return absX < (targetWidth / 2) && absY < (targetHeight / 2);
        }

        public static ScrollCopyPlan ComputeScrollCopyPlan(
            float oldPosX, float oldPosY, float newPosX, float newPosY,
            int targetWidth, int targetHeight,
            int fullFirstX, int fullLastXExclusive,
            int fullFirstY, int fullLastYExclusive,
            int marginTiles, int seamOverlapTiles)
        {
            var plan = new ScrollCopyPlan();
            if (fullLastXExclusive <= fullFirstX || fullLastYExclusive <= fullFirstY) return plan;

            int newPosXi = (int)Math.Round(newPosX);
            int newPosYi = (int)Math.Round(newPosY);
            int dx = newPosXi - (int)Math.Round(oldPosX);
            int dy = newPosYi - (int)Math.Round(oldPosY);
            if (!CanScrollIncrementally(dx, dy, targetWidth, targetHeight)) return plan;

            if (marginTiles < 1) marginTiles = 1;
            if (seamOverlapTiles < 0) seamOverlapTiles = 0;
            int marginPx = marginTiles * 16;

            int keepDstX0 = 0, keepDstX1 = targetWidth;
            int keepDstY0 = 0, keepDstY1 = targetHeight;
            int keepTileX0 = fullFirstX, keepTileX1 = fullLastXExclusive;

            if (dx > 0)
            {
                int splitTileX = (int)Math.Floor((newPosXi + targetWidth - dx - marginPx) / 16.0);
                int splitDstX = splitTileX * 16 - newPosXi;
                if (splitDstX <= 0 || splitTileX <= fullFirstX) return plan;
                keepDstX1 = splitDstX;
                keepTileX1 = splitTileX;
                int s1x0 = Math.Max(fullFirstX, splitTileX - seamOverlapTiles);
                if (fullLastXExclusive > s1x0)
                {
                    plan.HasStrip1 = true;
                    plan.Strip1X0 = s1x0; plan.Strip1X1 = fullLastXExclusive;
                    plan.Strip1Y0 = fullFirstY; plan.Strip1Y1 = fullLastYExclusive;
                }
            }
            else if (dx < 0)
            {
                int splitTileX = (int)Math.Ceiling((newPosXi - dx + marginPx) / 16.0);
                int splitDstX = splitTileX * 16 - newPosXi;
                if (splitDstX >= targetWidth || splitTileX >= fullLastXExclusive) return plan;
                keepDstX0 = splitDstX;
                keepTileX0 = splitTileX;
                int s1x1 = Math.Min(fullLastXExclusive, splitTileX + seamOverlapTiles);
                if (s1x1 > fullFirstX)
                {
                    plan.HasStrip1 = true;
                    plan.Strip1X0 = fullFirstX; plan.Strip1X1 = s1x1;
                    plan.Strip1Y0 = fullFirstY; plan.Strip1Y1 = fullLastYExclusive;
                }
            }

            if (dy > 0)
            {
                int splitTileY = (int)Math.Floor((newPosYi + targetHeight - dy - marginPx) / 16.0);
                int splitDstY = splitTileY * 16 - newPosYi;
                if (splitDstY <= 0 || splitTileY <= fullFirstY) return plan;
                keepDstY1 = splitDstY;
                int s2y0 = Math.Max(fullFirstY, splitTileY - seamOverlapTiles);
                int s2x0 = Math.Max(fullFirstX, keepTileX0 - seamOverlapTiles);
                int s2x1 = Math.Min(fullLastXExclusive, keepTileX1 + seamOverlapTiles);
                if (fullLastYExclusive > s2y0 && s2x1 > s2x0)
                {
                    plan.HasStrip2 = true;
                    plan.Strip2X0 = s2x0; plan.Strip2X1 = s2x1;
                    plan.Strip2Y0 = s2y0; plan.Strip2Y1 = fullLastYExclusive;
                }
            }
            else if (dy < 0)
            {
                int splitTileY = (int)Math.Ceiling((newPosYi - dy + marginPx) / 16.0);
                int splitDstY = splitTileY * 16 - newPosYi;
                if (splitDstY >= targetHeight || splitTileY >= fullLastYExclusive) return plan;
                keepDstY0 = splitDstY;
                int s2y1 = Math.Min(fullLastYExclusive, splitTileY + seamOverlapTiles);
                int s2x0 = Math.Max(fullFirstX, keepTileX0 - seamOverlapTiles);
                int s2x1 = Math.Min(fullLastXExclusive, keepTileX1 + seamOverlapTiles);
                if (s2y1 > fullFirstY && s2x1 > s2x0)
                {
                    plan.HasStrip2 = true;
                    plan.Strip2X0 = s2x0; plan.Strip2X1 = s2x1;
                    plan.Strip2Y0 = fullFirstY; plan.Strip2Y1 = s2y1;
                }
            }

            int copyW = keepDstX1 - keepDstX0;
            int copyH = keepDstY1 - keepDstY0;
            int srcX = keepDstX0 + dx;
            int srcY = keepDstY0 + dy;
            if (copyW <= 0 || copyH <= 0) return plan;
            if (srcX < 0 || srcY < 0 || srcX + copyW > targetWidth || srcY + copyH > targetHeight)
                return plan;

            plan.SrcX = srcX; plan.SrcY = srcY;
            plan.DstX = keepDstX0; plan.DstY = keepDstY0;
            plan.CopyW = copyW; plan.CopyH = copyH;
            plan.Valid = plan.HasStrip1 || plan.HasStrip2;
            return plan;
        }
    }
}
