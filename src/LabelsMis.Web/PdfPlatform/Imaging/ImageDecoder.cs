namespace FrontEndSuite.PdfPlatform.Imaging;

/// <summary>
/// Decodes PNG, JPEG, GIF and BMP files by sniffing their signature (file names and MIME types are
/// ignored). Anything else throws <see cref="NotSupportedException"/> naming the format when it is
/// recognizable, e.g. "WebP images are not supported".
/// </summary>
public static class ImageDecoder
{
    public const string SupportedFormats = "PNG, JPEG, GIF and BMP";

    public static RasterImage Decode(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);

        if (PngDecoder.IsPng(data))
        {
            return PngDecoder.Decode(data);
        }

        if (JpegDecoder.IsJpeg(data))
        {
            return JpegDecoder.Decode(data);
        }

        if (GifDecoder.IsGif(data))
        {
            return GifDecoder.Decode(data);
        }

        if (BmpDecoder.IsBmp(data))
        {
            return BmpDecoder.Decode(data);
        }

        throw new NotSupportedException($"{DescribeUnsupported(data)} Supported image formats are {SupportedFormats}.");
    }

    private static string DescribeUnsupported(ReadOnlySpan<byte> data)
    {
        if (data.Length == 0)
        {
            return "The image data is empty.";
        }

        if (data.Length >= 12 && data[..4].SequenceEqual("RIFF"u8) && data.Slice(8, 4).SequenceEqual("WEBP"u8))
        {
            return "WebP images are not supported.";
        }

        if (data.Length >= 4 && (data[..4].SequenceEqual("II*\0"u8) || data[..4].SequenceEqual("MM\0*"u8)))
        {
            return "TIFF images are not supported.";
        }

        if (data.Length >= 12 && data.Slice(4, 4).SequenceEqual("ftyp"u8))
        {
            var brand = data.Slice(8, 4);
            if (brand.SequenceEqual("avif"u8) || brand.SequenceEqual("avis"u8))
            {
                return "AVIF images are not supported.";
            }

            if (brand.SequenceEqual("heic"u8) || brand.SequenceEqual("heix"u8) || brand.SequenceEqual("mif1"u8) || brand.SequenceEqual("msf1"u8))
            {
                return "HEIC/HEIF images are not supported.";
            }
        }

        if (data.Length >= 5 && data[..5].SequenceEqual("%PDF-"u8))
        {
            return "The data is a PDF, not an image.";
        }

        if (data.Length >= 4 && data[0] == 0 && data[1] == 0 && data[2] == 1 && data[3] == 0)
        {
            return "ICO images are not supported.";
        }

        if (data.Length >= 4 && data[..4].SequenceEqual("8BPS"u8))
        {
            return "Photoshop (PSD) files are not supported.";
        }

        var head = System.Text.Encoding.ASCII.GetString(data[..Math.Min(data.Length, 256)]).TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
        if (head.StartsWith("<svg", StringComparison.OrdinalIgnoreCase)
            || (head.StartsWith("<?xml", StringComparison.OrdinalIgnoreCase) && head.Contains("<svg", StringComparison.OrdinalIgnoreCase)))
        {
            return "SVG images are not supported.";
        }

        if (head.StartsWith("<", StringComparison.Ordinal))
        {
            return "The data is HTML/XML text, not an image.";
        }

        return "The data is not a recognized image format.";
    }
}
