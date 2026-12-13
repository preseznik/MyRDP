using System;

namespace MyRDP;

internal static class PictureCheck
{
    // Both sides use BGRX. Ignore alpha, JPEG noise and a few bright samples.
    internal static bool Blank(int width, int height, Func<int, int, int> pixel)
    {
        int dx = Math.Max(1, width / 64), dy = Math.Max(1, height / 36), lit = 0;
        for (int y = dy / 2; y < height; y += dy)
            for (int x = dx / 2; x < width; x += dx)
            {
                int rgb = pixel(x, y);
                if (((rgb & 255) > 12 || ((rgb >> 8) & 255) > 12 || ((rgb >> 16) & 255) > 12) && ++lit > 4)
                    return false;
            }
        return true;
    }
}
