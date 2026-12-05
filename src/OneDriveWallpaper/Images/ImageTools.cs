// SPDX-License-Identifier: GPL-2.0-or-later
using SkiaSharp;

namespace OneDriveWallpaper.Images;

public static class ImageTools
{
    /// <summary>Oriented pixel size of the image, or null when the data cannot be decoded (e.g. HEIC).</summary>
    public static (int W, int H)? Probe(byte[] data)
    {
        try
        {
            using var codec = SKCodec.Create(new SKMemoryStream(data));
            if (codec is null) return null;
            var info = codec.Info;
            return Swaps(codec.EncodedOrigin) ? (info.Height, info.Width) : (info.Width, info.Height);
        }
        catch (Exception) { return null; }
    }

    /// <summary>Smallest size covering the target with the photo's aspect ratio; never upscales.</summary>
    public static (int W, int H) CoverSize(int srcW, int srcH, int targetW, int targetH)
    {
        if (srcW <= 0 || srcH <= 0 || targetW <= 0 || targetH <= 0)
            throw new ArgumentOutOfRangeException(nameof(srcW), "Dimensions must be positive.");
        var s = Math.Min(1.0, Math.Max((double)targetW / srcW, (double)targetH / srcH));
        return ((int)Math.Ceiling(srcW * s), (int)Math.Ceiling(srcH * s));
    }

    /// <summary>Decodes, applies the EXIF orientation, resizes to exactly (w, h) and encodes as JPEG. Returns null when the data cannot be fully decoded.</summary>
    public static byte[]? ResizeToJpeg(byte[] data, int w, int h, int quality = 90)
    {
        try
        {
            using var codec = SKCodec.Create(new SKMemoryStream(data));
            if (codec is null) return null;
            using var bitmap = new SKBitmap(codec.Info);
            if (codec.GetPixels(bitmap.Info, bitmap.GetPixels()) != SKCodecResult.Success) return null;
            using var upright = Orient(bitmap, codec.EncodedOrigin);
            using var resized = upright.Resize(new SKImageInfo(w, h), new SKSamplingOptions(SKCubicResampler.Mitchell));
            if (resized is null) return null;
            using var image = SKImage.FromBitmap(resized);
            using var encoded = image.Encode(SKEncodedImageFormat.Jpeg, quality);
            return encoded?.ToArray();
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or InvalidDataException) { return null; }
    }

    private static bool Swaps(SKEncodedOrigin o) =>
        o is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;

    private static SKBitmap Orient(SKBitmap src, SKEncodedOrigin origin)
    {
        if (origin is SKEncodedOrigin.TopLeft or SKEncodedOrigin.Default) return src.Copy();
        var swap = Swaps(origin);
        var dst = new SKBitmap(swap ? src.Height : src.Width, swap ? src.Width : src.Height);
        using var canvas = new SKCanvas(dst);
        var w = src.Width;
        var h = src.Height;
        // Matrix maps source pixels to their upright position.
        var m = origin switch
        {
            SKEncodedOrigin.TopRight => new SKMatrix(-1, 0, w, 0, 1, 0, 0, 0, 1),
            SKEncodedOrigin.BottomRight => new SKMatrix(-1, 0, w, 0, -1, h, 0, 0, 1),
            SKEncodedOrigin.BottomLeft => new SKMatrix(1, 0, 0, 0, -1, h, 0, 0, 1),
            SKEncodedOrigin.LeftTop => new SKMatrix(0, 1, 0, 1, 0, 0, 0, 0, 1),
            SKEncodedOrigin.RightTop => new SKMatrix(0, -1, h, 1, 0, 0, 0, 0, 1),
            SKEncodedOrigin.RightBottom => new SKMatrix(0, -1, h, -1, 0, w, 0, 0, 1),
            SKEncodedOrigin.LeftBottom => new SKMatrix(0, 1, 0, -1, 0, w, 0, 0, 1),
            _ => SKMatrix.Identity,
        };
        canvas.SetMatrix(m);
        using var image = SKImage.FromBitmap(src);
        canvas.DrawImage(image, 0, 0, new SKSamplingOptions(), null);
        return dst;
    }
}
