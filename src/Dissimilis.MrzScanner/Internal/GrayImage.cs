namespace Dissimilis.MrzScanner.Internal;

/// <summary>An 8 bit grayscale image, the working format of the whole pipeline.</summary>
internal sealed class GrayImage
{
    public GrayImage(int width, int height)
    {
        Width = width;
        Height = height;
        Pixels = new byte[width * height];
    }

    internal static GrayImage FromGrayAlpha(byte[] pixels, int width, int height)
    {
        var gray = new GrayImage(width, height);
        for (int p = 0; p < gray.Pixels.Length; p++)
        {
            int alpha = pixels[p * 2 + 1];
            gray.Pixels[p] = (byte)((pixels[p * 2] * alpha + 255 * (255 - alpha)) / 255);
        }
        return gray;
    }

    public int Width { get; }
    public int Height { get; }

    /// <summary>Row major, tightly packed.</summary>
    public byte[] Pixels { get; }

    public byte At(int x, int y) => Pixels[y * Width + x];

    /// <summary>Converts caller supplied pixels of any supported layout.</summary>
    public static GrayImage FromMrzImage(MrzImage source)
    {
        if (source.Layout is not (MrzImage.PixelLayout.Grayscale8 or MrzImage.PixelLayout.Rgb24
            or MrzImage.PixelLayout.Bgr24 or MrzImage.PixelLayout.Rgba32 or MrzImage.PixelLayout.Bgra32))
        {
            // A layout added to the enum without a conversion arm below would
            // otherwise return a silent all-black image.
            throw new ArgumentOutOfRangeException(nameof(source), source.Layout, "Unsupported pixel layout.");
        }
        var gray = new GrayImage(source.Width, source.Height);
        byte[] src = source.Pixels;
        byte[] dst = gray.Pixels;
        int width = source.Width;
        int height = source.Height;
        int stride = source.Stride;

        for (int y = 0; y < height; y++)
        {
            int rowStart = y * stride;
            int dstRow = y * width;
            switch (source.Layout)
            {
                case MrzImage.PixelLayout.Grayscale8:
                    Array.Copy(src, rowStart, dst, dstRow, width);
                    break;
                case MrzImage.PixelLayout.Rgb24:
                    for (int x = 0; x < width; x++)
                    {
                        int i = rowStart + x * 3;
                        dst[dstRow + x] = Luma(src[i], src[i + 1], src[i + 2]);
                    }
                    break;
                case MrzImage.PixelLayout.Bgr24:
                    for (int x = 0; x < width; x++)
                    {
                        int i = rowStart + x * 3;
                        dst[dstRow + x] = Luma(src[i + 2], src[i + 1], src[i]);
                    }
                    break;
                case MrzImage.PixelLayout.Rgba32:
                    for (int x = 0; x < width; x++)
                    {
                        int i = rowStart + x * 4;
                        dst[dstRow + x] = LumaOverWhite(src[i], src[i + 1], src[i + 2], src[i + 3]);
                    }
                    break;
                case MrzImage.PixelLayout.Bgra32:
                    for (int x = 0; x < width; x++)
                    {
                        int i = rowStart + x * 4;
                        dst[dstRow + x] = LumaOverWhite(src[i + 2], src[i + 1], src[i], src[i + 3]);
                    }
                    break;
            }
        }
        return source.RotationDegrees switch
        {
            90 => gray.Rotate90(),
            180 => gray.Rotate180(),
            270 => gray.Rotate270(),
            _ => gray,
        };
    }

    /// <summary>Converts tightly packed RGBA (the decoder output format).</summary>
    public static GrayImage FromRgba(byte[] rgba, int width, int height)
    {
        var gray = new GrayImage(width, height);
        byte[] dst = gray.Pixels;
        int pixelCount = width * height;
        for (int p = 0; p < pixelCount; p++)
        {
            int i = p * 4;
            dst[p] = LumaOverWhite(rgba[i], rgba[i + 1], rgba[i + 2], rgba[i + 3]);
        }
        return gray;
    }

    private static byte Luma(byte r, byte g, byte b) => (byte)((r * 77 + g * 150 + b * 29) >> 8);

    /// <summary>
    /// Luma with the pixel composited over a white background, so transparent
    /// regions of PNGs do not read as solid black.
    /// </summary>
    private static byte LumaOverWhite(byte r, byte g, byte b, byte a)
    {
        if (a == 255)
            return Luma(r, g, b);
        int luma = (r * 77 + g * 150 + b * 29) >> 8;
        return (byte)((luma * a + 255 * (255 - a)) / 255);
    }

    /// <summary>
    /// Downscales with area averaging so the longer side does not exceed
    /// <paramref name="maxDimension" />. Returns this instance when small enough.
    /// </summary>
    public GrayImage DownscaleTo(int maxDimension)
    {
        int longSide = Math.Max(Width, Height);
        if (longSide <= maxDimension)
            return this;

        double scale = (double)maxDimension / longSide;
        int newWidth = Math.Max(1, (int)Math.Round(Width * scale));
        int newHeight = Math.Max(1, (int)Math.Round(Height * scale));
        var result = new GrayImage(newWidth, newHeight);

        for (int y = 0; y < newHeight; y++)
        {
            int srcY0 = (int)((long)y * Height / newHeight);
            int srcY1 = Math.Max(srcY0 + 1, (int)((long)(y + 1) * Height / newHeight));
            for (int x = 0; x < newWidth; x++)
            {
                int srcX0 = (int)((long)x * Width / newWidth);
                int srcX1 = Math.Max(srcX0 + 1, (int)((long)(x + 1) * Width / newWidth));
                long sum = 0;
                for (int sy = srcY0; sy < srcY1; sy++)
                {
                    int row = sy * Width;
                    for (int sx = srcX0; sx < srcX1; sx++)
                        sum += Pixels[row + sx];
                }
                result.Pixels[y * newWidth + x] = (byte)(sum / ((long)(srcY1 - srcY0) * (srcX1 - srcX0)));
            }
        }
        return result;
    }

    /// <summary>Bicubic (Catmull-Rom) resize. Preserves stroke edges and inter-glyph gaps when upscaling tiny MRZ crops.</summary>
    public GrayImage Resize(int newWidth, int newHeight)
    {
        var result = new GrayImage(newWidth, newHeight);
        double scaleX = Width / (double)newWidth;
        double scaleY = Height / (double)newHeight;
        int maxX = Width - 1;
        int maxY = Height - 1;
        byte[] src = Pixels;
        byte[] dst = result.Pixels;

        var ix = new int[newWidth * 4];
        var wx = new float[newWidth * 4];
        for (int x = 0; x < newWidth; x++)
        {
            double sx = (x + 0.5) * scaleX - 0.5;
            int baseX = (int)Math.Floor(sx);
            float fx = (float)(sx - baseX);
            int o = x * 4;
            ix[o] = Clamp(baseX - 1, 0, maxX);
            ix[o + 1] = Clamp(baseX, 0, maxX);
            ix[o + 2] = Clamp(baseX + 1, 0, maxX);
            ix[o + 3] = Clamp(baseX + 2, 0, maxX);
            CatmullRomWeights(fx, out wx[o], out wx[o + 1], out wx[o + 2], out wx[o + 3]);
        }

        for (int y = 0; y < newHeight; y++)
        {
            double sy = (y + 0.5) * scaleY - 0.5;
            int baseY = (int)Math.Floor(sy);
            float fy = (float)(sy - baseY);
            int row0 = Clamp(baseY - 1, 0, maxY) * Width;
            int row1 = Clamp(baseY, 0, maxY) * Width;
            int row2 = Clamp(baseY + 1, 0, maxY) * Width;
            int row3 = Clamp(baseY + 2, 0, maxY) * Width;
            CatmullRomWeights(fy, out float wy0, out float wy1, out float wy2, out float wy3);
            int dstRow = y * newWidth;
            for (int x = 0; x < newWidth; x++)
            {
                int o = x * 4;
                int x0 = ix[o], x1 = ix[o + 1], x2 = ix[o + 2], x3 = ix[o + 3];
                float w0 = wx[o], w1 = wx[o + 1], w2 = wx[o + 2], w3 = wx[o + 3];
                float v0 = src[row0 + x0] * w0 + src[row0 + x1] * w1 + src[row0 + x2] * w2 + src[row0 + x3] * w3;
                float v1 = src[row1 + x0] * w0 + src[row1 + x1] * w1 + src[row1 + x2] * w2 + src[row1 + x3] * w3;
                float v2 = src[row2 + x0] * w0 + src[row2 + x1] * w1 + src[row2 + x2] * w2 + src[row2 + x3] * w3;
                float v3 = src[row3 + x0] * w0 + src[row3 + x1] * w1 + src[row3 + x2] * w2 + src[row3 + x3] * w3;
                int rounded = (int)Math.Round(v0 * wy0 + v1 * wy1 + v2 * wy2 + v3 * wy3);
                dst[dstRow + x] = (byte)(rounded < 0 ? 0 : (rounded > 255 ? 255 : rounded));
            }
        }
        return result;
    }

    private static int Clamp(int v, int min, int max) => v < min ? min : (v > max ? max : v);

    private static void CatmullRomWeights(float t, out float w0, out float w1, out float w2, out float w3)
    {
        // Keys cubic with a = -0.75 (crisp stroke preservation on upscaled small crops).
        const float a = -0.75f;
        float t2 = t * t;
        float t3 = t2 * t;
        w0 = a * (t3 - 2f * t2 + t);
        w1 = (a + 2f) * t3 - (a + 3f) * t2 + 1f;
        w2 = -(a + 2f) * t3 + (2f * a + 3f) * t2 - a * t;
        w3 = a * (-t3 + t2);
    }

    /// <summary>
    /// Returns a same size copy rotated by a small angle around the center,
    /// bilinear sampled. Pixels mapping outside the source clamp to its edge,
    /// which extends the band background instead of introducing dark corners.
    /// </summary>
    public GrayImage RotateBy(double degrees)
    {
        double radians = degrees * Math.PI / 180;
        double cos = Math.Cos(radians);
        double sin = Math.Sin(radians);
        double cx = (Width - 1) / 2.0;
        double cy = (Height - 1) / 2.0;
        var result = new GrayImage(Width, Height);
        for (int y = 0; y < Height; y++)
        {
            double dy = y - cy;
            for (int x = 0; x < Width; x++)
            {
                double dx = x - cx;
                double sx = cx + dx * cos - dy * sin;
                double sy = cy + dx * sin + dy * cos;
                int ix = (int)Math.Floor(sx);
                double fx = sx - ix;
                int iy = (int)Math.Floor(sy);
                double fy = sy - iy;
                int x0 = Math.Max(0, Math.Min(Width - 1, ix));
                int x1 = Math.Max(0, Math.Min(Width - 1, ix + 1));
                int y0 = Math.Max(0, Math.Min(Height - 1, iy));
                int y1 = Math.Max(0, Math.Min(Height - 1, iy + 1));
                double value =
                    Pixels[y0 * Width + x0] * (1 - fx) * (1 - fy) +
                    Pixels[y0 * Width + x1] * fx * (1 - fy) +
                    Pixels[y1 * Width + x0] * (1 - fx) * fy +
                    Pixels[y1 * Width + x1] * fx * fy;
                result.Pixels[y * Width + x] = (byte)Math.Round(value);
            }
        }
        return result;
    }

    /// <summary>Returns a copy rotated by 180 degrees.</summary>
    public GrayImage Rotate180()
    {
        var result = new GrayImage(Width, Height);
        int n = Pixels.Length;
        for (int i = 0; i < n; i++)
            result.Pixels[n - 1 - i] = Pixels[i];
        return result;
    }

    /// <summary>Returns a copy rotated 90 degrees counterclockwise.</summary>
    public GrayImage Rotate270()
    {
        var result = new GrayImage(Height, Width);
        for (int y = 0; y < Height; y++)
        {
            int row = y * Width;
            for (int x = 0; x < Width; x++)
                result.Pixels[(Width - 1 - x) * Height + y] = Pixels[row + x];
        }
        return result;
    }

    /// <summary>Returns a copy rotated 90 degrees clockwise.</summary>
    public GrayImage Rotate90()
    {
        var result = new GrayImage(Height, Width);
        for (int y = 0; y < Height; y++)
        {
            int row = y * Width;
            int targetX = Height - 1 - y;
            for (int x = 0; x < Width; x++)
                result.Pixels[x * Height + targetX] = Pixels[row + x];
        }
        return result;
    }
}
