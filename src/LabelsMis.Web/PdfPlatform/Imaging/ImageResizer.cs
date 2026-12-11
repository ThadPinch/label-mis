namespace FrontEndSuite.PdfPlatform.Imaging;

/// <summary>
/// Separable Lanczos-3 resampling (the filter ImageSharp's <c>KnownResamplers.Lanczos3</c> used).
/// When shrinking, the kernel widens by the scale factor so every source pixel contributes. Edge
/// taps that fall outside the image are dropped and the remaining weights renormalized. Images
/// with transparency are resampled premultiplied so transparent pixels do not bleed color.
/// </summary>
public static class ImageResizer
{
    private const double Lobes = 3.0;

    public static RasterImage Resize(RasterImage source, int width, int height)
    {
        if (width <= 0 || height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), $"Target size must be positive (got {width}x{height}).");
        }

        if (width == source.Width && height == source.Height)
        {
            return source.Clone();
        }

        var channels = source.Channels;
        var premultiply = channels == 4 && source.HasTransparency();
        var horizontal = BuildKernel(source.Width, width);
        var vertical = BuildKernel(source.Height, height);

        // Horizontal pass into floats (width x source height), then vertical pass to bytes.
        var intermediate = new float[(long)width * source.Height * channels];
        var pixels = source.Pixels;
        var row = new float[source.Width * channels];
        for (var y = 0; y < source.Height; y++)
        {
            var sourceRow = y * source.Stride;
            for (var i = 0; i < row.Length; i++)
            {
                row[i] = pixels[sourceRow + i];
            }

            if (premultiply)
            {
                for (var x = 0; x < source.Width; x++)
                {
                    var alpha = row[x * 4 + 3] / 255f;
                    row[x * 4] *= alpha;
                    row[x * 4 + 1] *= alpha;
                    row[x * 4 + 2] *= alpha;
                }
            }

            var target = (long)y * width * channels;
            for (var x = 0; x < width; x++)
            {
                var start = horizontal.Start[x];
                var weights = horizontal.Weights[x];
                for (var c = 0; c < channels; c++)
                {
                    var sum = 0f;
                    for (var k = 0; k < weights.Length; k++)
                    {
                        sum += weights[k] * row[(start + k) * channels + c];
                    }

                    intermediate[target + x * channels + c] = sum;
                }
            }
        }

        var result = new RasterImage(width, height, channels);
        var output = result.Pixels;
        var accumulator = new float[width * channels];
        for (var y = 0; y < height; y++)
        {
            Array.Clear(accumulator);
            var start = vertical.Start[y];
            var weights = vertical.Weights[y];
            for (var k = 0; k < weights.Length; k++)
            {
                var weight = weights[k];
                var sourceRow = (long)(start + k) * width * channels;
                for (var i = 0; i < accumulator.Length; i++)
                {
                    accumulator[i] += weight * intermediate[sourceRow + i];
                }
            }

            var target = y * result.Stride;
            if (premultiply)
            {
                for (var x = 0; x < width; x++)
                {
                    var alpha = Math.Clamp(accumulator[x * 4 + 3], 0f, 255f);
                    var scale = alpha > 0f ? 255f / alpha : 0f;
                    output[target + x * 4] = ToByte(accumulator[x * 4] * scale);
                    output[target + x * 4 + 1] = ToByte(accumulator[x * 4 + 1] * scale);
                    output[target + x * 4 + 2] = ToByte(accumulator[x * 4 + 2] * scale);
                    output[target + x * 4 + 3] = ToByte(alpha);
                }
            }
            else
            {
                for (var i = 0; i < accumulator.Length; i++)
                {
                    output[target + i] = ToByte(accumulator[i]);
                }
            }
        }

        return result;
    }

    private static byte ToByte(float value)
    {
        return value <= 0f ? (byte)0 : value >= 255f ? (byte)255 : (byte)(value + 0.5f);
    }

    /// <summary>For each target pixel: the first source index and the normalized weights of its taps.</summary>
    private static (int[] Start, float[][] Weights) BuildKernel(int sourceSize, int targetSize)
    {
        var ratio = (double)sourceSize / targetSize;
        var scale = Math.Max(1.0, ratio);
        var support = Lobes * scale;
        var starts = new int[targetSize];
        var weights = new float[targetSize][];

        for (var i = 0; i < targetSize; i++)
        {
            var center = (i + 0.5) * ratio - 0.5;
            var left = Math.Max(0, (int)Math.Ceiling(center - support));
            var right = Math.Min(sourceSize - 1, (int)Math.Floor(center + support));
            if (right < left)
            {
                left = right = Math.Clamp((int)Math.Round(center), 0, sourceSize - 1);
            }

            var taps = new double[right - left + 1];
            var total = 0.0;
            for (var j = left; j <= right; j++)
            {
                var weight = Lanczos((j - center) / scale);
                taps[j - left] = weight;
                total += weight;
            }

            var normalized = new float[taps.Length];
            if (Math.Abs(total) < 1e-12)
            {
                normalized[Math.Clamp((int)Math.Round(center) - left, 0, taps.Length - 1)] = 1f;
            }
            else
            {
                for (var k = 0; k < taps.Length; k++)
                {
                    normalized[k] = (float)(taps[k] / total);
                }
            }

            starts[i] = left;
            weights[i] = normalized;
        }

        return (starts, weights);
    }

    private static double Lanczos(double x)
    {
        x = Math.Abs(x);
        if (x < 1e-9)
        {
            return 1.0;
        }

        if (x >= Lobes)
        {
            return 0.0;
        }

        var px = Math.PI * x;
        return Lobes * Math.Sin(px) * Math.Sin(px / Lobes) / (px * px);
    }
}
