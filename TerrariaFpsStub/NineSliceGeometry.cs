using System.Runtime.CompilerServices;

#nullable disable

namespace TerrariaFpsStub
{
    internal static class NineSliceGeometry
    {
        // Vanilla order: top row, middle row, bottom row. The center is 8x8;
        // these are nine separate rectangles, not one interpolated quad.
        internal static readonly int[] X = { 0, 4, 12, 0, 4, 12, 0, 4, 12 };
        internal static readonly int[] Y = { 0, 0, 0, 4, 4, 4, 12, 12, 12 };
        internal static readonly int[] Width = { 4, 8, 4, 4, 8, 4, 4, 8, 4 };
        internal static readonly int[] Height = { 4, 4, 4, 8, 8, 8, 4, 4, 4 };

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint PackColor(float r, float g, float b)
        {
            // Match vanilla's multiply, truncation and upper clamp exactly,
            // including its unchecked behavior for unusual channel values.
            int red = unchecked((int)(r * 255f));
            int green = unchecked((int)(g * 255f));
            int blue = unchecked((int)(b * 255f));
            if (red > 255) red = 255;
            if (green > 255) green = 255;
            if (blue > 255) blue = 255;
            return unchecked((uint)(red | (green << 8) | (blue << 16) | -16777216));
        }
    }
}
