namespace FrontEndSuite.PdfPlatform.Imaging;

/// <summary>
/// Decoded 8-bit pixels held in memory: rows top-down, channels interleaved. <see cref="Channels"/>
/// is 1 (gray), 3 (RGB) or 4 (RGBA with straight, non-premultiplied alpha). Decoders return the
/// smallest of those that holds the image; <see cref="ToRgba"/> widens on demand.
/// </summary>
public sealed class RasterImage
{
    public RasterImage(int width, int height, int channels)
        : this(width, height, channels, null)
    {
    }

    public RasterImage(int width, int height, int channels, byte[]? pixels)
    {
        if (width <= 0 || height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), $"Image dimensions must be positive (got {width}x{height}).");
        }

        if (channels is not (1 or 3 or 4))
        {
            throw new ArgumentOutOfRangeException(nameof(channels), channels, "Channels must be 1 (gray), 3 (RGB) or 4 (RGBA).");
        }

        var length = (long)width * height * channels;
        if (length > Array.MaxLength)
        {
            throw new InvalidDataException($"A {width}x{height} image is too large to hold in memory.");
        }

        if (pixels != null && pixels.LongLength != length)
        {
            throw new ArgumentException(
                $"Expected {length} bytes of pixel data for a {width}x{height}x{channels} image, got {pixels.LongLength}.",
                nameof(pixels));
        }

        Width = width;
        Height = height;
        Channels = channels;
        Pixels = pixels ?? new byte[length];
    }

    public int Width { get; }

    public int Height { get; }

    /// <summary>1 = gray, 3 = RGB, 4 = RGBA.</summary>
    public int Channels { get; }

    /// <summary>Row-major pixel bytes, <see cref="Stride"/> bytes per row.</summary>
    public byte[] Pixels { get; }

    public int Stride => Width * Channels;

    /// <summary>True when the image has an alpha channel and any pixel is less than fully opaque.</summary>
    public bool HasTransparency()
    {
        if (Channels != 4)
        {
            return false;
        }

        var pixels = Pixels;
        for (var i = 3; i < pixels.Length; i += 4)
        {
            if (pixels[i] != 255)
            {
                return true;
            }
        }

        return false;
    }

    public RasterImage Clone()
    {
        return new RasterImage(Width, Height, Channels, (byte[])Pixels.Clone());
    }

    /// <summary>This image as RGBA; returns this instance when it already is.</summary>
    public RasterImage ToRgba()
    {
        if (Channels == 4)
        {
            return this;
        }

        var result = new RasterImage(Width, Height, 4);
        var source = Pixels;
        var target = result.Pixels;
        var count = Width * Height;

        if (Channels == 1)
        {
            for (int i = 0, t = 0; i < count; i++, t += 4)
            {
                var value = source[i];
                target[t] = value;
                target[t + 1] = value;
                target[t + 2] = value;
                target[t + 3] = 255;
            }
        }
        else
        {
            for (int s = 0, t = 0; t < target.Length; s += 3, t += 4)
            {
                target[t] = source[s];
                target[t + 1] = source[s + 1];
                target[t + 2] = source[s + 2];
                target[t + 3] = 255;
            }
        }

        return result;
    }

    /// <summary>
    /// This image as RGB; returns this instance when it already is. Alpha is dropped as-is (not
    /// composited over a background), gray is replicated into R, G and B.
    /// </summary>
    public RasterImage ToRgb()
    {
        if (Channels == 3)
        {
            return this;
        }

        var result = new RasterImage(Width, Height, 3);
        var source = Pixels;
        var target = result.Pixels;

        if (Channels == 1)
        {
            for (int i = 0, t = 0; i < source.Length; i++, t += 3)
            {
                var value = source[i];
                target[t] = value;
                target[t + 1] = value;
                target[t + 2] = value;
            }
        }
        else
        {
            for (int s = 0, t = 0; t < target.Length; s += 4, t += 3)
            {
                target[t] = source[s];
                target[t + 1] = source[s + 1];
                target[t + 2] = source[s + 2];
            }
        }

        return result;
    }

    /// <summary>
    /// This image as 1-channel gray; returns this instance when it already is. Color uses the JPEG
    /// (BT.601) luma weights 0.299 R + 0.587 G + 0.114 B in libjpeg's fixed point; alpha is dropped.
    /// </summary>
    public RasterImage ToGray()
    {
        if (Channels == 1)
        {
            return this;
        }

        var result = new RasterImage(Width, Height, 1);
        var source = Pixels;
        var target = result.Pixels;
        for (int s = 0, t = 0; t < target.Length; s += Channels, t++)
        {
            target[t] = (byte)((19595 * source[s] + 38470 * source[s + 1] + 7471 * source[s + 2] + 32768) >> 16);
        }

        return result;
    }
}
