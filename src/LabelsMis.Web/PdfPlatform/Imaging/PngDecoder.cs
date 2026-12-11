using System.Buffers.Binary;
using System.IO.Compression;

namespace FrontEndSuite.PdfPlatform.Imaging;

/// <summary>
/// PNG decoder: every color type (gray, RGB, palette, gray+alpha, RGBA) at every legal bit depth,
/// tRNS transparency and Adam7 interlacing. 16-bit samples are rounded to 8 bits. Ancillary chunks
/// (gamma, ICC, text, APNG frames) are ignored; only the default image is decoded.
/// </summary>
public static class PngDecoder
{
    private static ReadOnlySpan<byte> Signature => new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };

    // Adam7 pass geometry: x start, y start, x step, y step.
    private static readonly int[,] Adam7 =
    {
        { 0, 0, 8, 8 },
        { 4, 0, 8, 8 },
        { 0, 4, 4, 8 },
        { 2, 0, 4, 4 },
        { 0, 2, 2, 4 },
        { 1, 0, 2, 2 },
        { 0, 1, 1, 2 }
    };

    public static bool IsPng(ReadOnlySpan<byte> data)
    {
        return data.Length >= 8 && data[..8].SequenceEqual(Signature);
    }

    public static RasterImage Decode(byte[] data)
    {
        if (!IsPng(data))
        {
            throw new InvalidDataException("The data is not a PNG image (bad signature).");
        }

        var header = default(Header);
        var seenHeader = false;
        byte[]? palette = null;
        byte[]? transparency = null;
        using var compressed = new MemoryStream();

        var position = 8;
        while (position + 8 <= data.Length)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(position));
            var type = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(position + 4));
            position += 8;

            var available = data.Length - position;
            if (length > (uint)available)
            {
                // Truncated final chunk: keep whatever image data is present and stop.
                if (type == ChunkType.IDAT && available > 0)
                {
                    compressed.Write(data, position, available);
                }

                break;
            }

            var body = data.AsSpan(position, (int)length);
            if (type == ChunkType.IHDR)
            {
                header = ReadHeader(body);
                seenHeader = true;
            }
            else if (type == ChunkType.PLTE)
            {
                palette = body.ToArray();
            }
            else if (type == ChunkType.Trns)
            {
                transparency = body.ToArray();
            }
            else if (type == ChunkType.IDAT)
            {
                compressed.Write(body);
            }
            else if (type == ChunkType.IEND)
            {
                break;
            }

            position += (int)length + 4; // chunk body + CRC
        }

        if (!seenHeader)
        {
            throw new InvalidDataException("PNG has no IHDR chunk.");
        }

        if (compressed.Length == 0)
        {
            throw new InvalidDataException("PNG has no image data (IDAT).");
        }

        if (header.ColorType == 3 && palette == null)
        {
            throw new InvalidDataException("Palette PNG has no PLTE chunk.");
        }

        // Deflate cannot expand data more than ~1032:1, so a header claiming far more pixels than the
        // compressed data could hold is rejected before the pixel buffer is allocated.
        var required = RequiredDataLength(header);
        if (required > compressed.Length * 1100L + 1024 || required > Array.MaxLength)
        {
            throw new InvalidDataException(
                $"PNG claims {header.Width}x{header.Height} pixels but has only {compressed.Length} bytes of image data.");
        }

        var raw = Inflate(compressed.ToArray(), required);
        return Reconstruct(header, raw, palette, transparency);
    }

    private static Header ReadHeader(ReadOnlySpan<byte> body)
    {
        if (body.Length < 13)
        {
            throw new InvalidDataException("PNG IHDR chunk is too short.");
        }

        var header = new Header
        {
            Width = BinaryPrimitives.ReadInt32BigEndian(body),
            Height = BinaryPrimitives.ReadInt32BigEndian(body[4..]),
            BitDepth = body[8],
            ColorType = body[9],
            Interlaced = body[12] == 1
        };

        if (header.Width <= 0 || header.Height <= 0)
        {
            throw new InvalidDataException($"PNG has invalid dimensions {header.Width}x{header.Height}.");
        }

        if (body[10] != 0 || body[11] != 0 || body[12] > 1)
        {
            throw new InvalidDataException("PNG uses an unknown compression, filter or interlace method.");
        }

        var validDepth = header.ColorType switch
        {
            0 => header.BitDepth is 1 or 2 or 4 or 8 or 16,
            2 or 4 or 6 => header.BitDepth is 8 or 16,
            3 => header.BitDepth is 1 or 2 or 4 or 8,
            _ => false
        };

        if (!validDepth)
        {
            throw new InvalidDataException($"PNG color type {header.ColorType} with bit depth {header.BitDepth} is not valid.");
        }

        header.SamplesPerPixel = header.ColorType switch
        {
            0 or 3 => 1,
            2 => 3,
            4 => 2,
            _ => 4
        };

        header.BitsPerPixel = header.SamplesPerPixel * header.BitDepth;
        return header;
    }

    /// <summary>
    /// Bytes of filtered scanline data the header implies. Width and height are each below 2^31 and
    /// a row holds at most 8 bytes per pixel, so the product can exceed a long; saturate instead of
    /// overflowing so absurd headers fail the size checks rather than wrapping around.
    /// </summary>
    private static long RequiredDataLength(Header header)
    {
        if (!header.Interlaced)
        {
            return SaturatingMultiply(header.Height, 1 + RowBytes(header, header.Width));
        }

        long total = 0;
        for (var pass = 0; pass < 7; pass++)
        {
            var (passWidth, passHeight) = PassSize(header, pass);
            if (passWidth > 0 && passHeight > 0)
            {
                total = Math.Min(long.MaxValue / 2, total + SaturatingMultiply(passHeight, 1 + RowBytes(header, passWidth)));
            }
        }

        return total;
    }

    private static long SaturatingMultiply(long a, long b)
    {
        return b != 0 && a > (long.MaxValue / 2) / b ? long.MaxValue / 2 : a * b;
    }

    private static long RowBytes(Header header, int width)
    {
        return ((long)width * header.BitsPerPixel + 7) / 8;
    }

    private static (int Width, int Height) PassSize(Header header, int pass)
    {
        var xStart = Adam7[pass, 0];
        var yStart = Adam7[pass, 1];
        var xStep = Adam7[pass, 2];
        var yStep = Adam7[pass, 3];
        var width = header.Width > xStart ? (header.Width - xStart + xStep - 1) / xStep : 0;
        var height = header.Height > yStart ? (header.Height - yStart + yStep - 1) / yStep : 0;
        return (width, height);
    }

    private static byte[] Inflate(byte[] compressed, long required)
    {
        if (required > Array.MaxLength)
        {
            throw new InvalidDataException("PNG image is too large to decode in memory.");
        }

        var output = new byte[required];
        var filled = 0;
        try
        {
            using var input = new MemoryStream(compressed, writable: false);
            using var inflater = new ZLibStream(input, CompressionMode.Decompress);
            while (filled < output.Length)
            {
                var read = inflater.Read(output, filled, output.Length - filled);
                if (read == 0)
                {
                    break;
                }

                filled += read;
            }
        }
        catch (InvalidDataException) when (filled == output.Length)
        {
            // The pixel data is complete; only the trailing checksum is damaged.
        }
        catch (IOException ex)
        {
            // Some corrupt deflate streams surface as ZLibException (an IOException) rather than
            // InvalidDataException; report them the same way as every other damaged file.
            if (filled < output.Length)
            {
                throw new InvalidDataException("PNG image data is corrupt (deflate stream error).", ex);
            }
        }

        if (filled < output.Length)
        {
            throw new InvalidDataException($"PNG image data is truncated ({filled} of {output.Length} bytes).");
        }

        return output;
    }

    private static RasterImage Reconstruct(Header header, byte[] raw, byte[]? palette, byte[]? transparency)
    {
        var converter = new RowConverter(header, palette, transparency);
        var image = new RasterImage(header.Width, header.Height, converter.OutputChannels);
        var channels = converter.OutputChannels;
        var bytesPerPixel = Math.Max(1, header.BitsPerPixel / 8);
        var offset = 0;

        if (!header.Interlaced)
        {
            var rowBytes = (int)RowBytes(header, header.Width);
            var previous = new byte[rowBytes];
            var current = new byte[rowBytes];
            for (var y = 0; y < header.Height; y++)
            {
                Unfilter(raw, offset, current, previous, bytesPerPixel);
                offset += rowBytes + 1;
                converter.Convert(current, header.Width, image.Pixels.AsSpan(y * image.Stride, image.Stride));
                (previous, current) = (current, previous);
            }

            return image;
        }

        var passRow = new byte[header.Width * channels];
        for (var pass = 0; pass < 7; pass++)
        {
            var (passWidth, passHeight) = PassSize(header, pass);
            if (passWidth == 0 || passHeight == 0)
            {
                continue;
            }

            var rowBytes = (int)RowBytes(header, passWidth);
            var previous = new byte[rowBytes];
            var current = new byte[rowBytes];
            var xStart = Adam7[pass, 0];
            var yStart = Adam7[pass, 1];
            var xStep = Adam7[pass, 2];
            var yStep = Adam7[pass, 3];

            for (var row = 0; row < passHeight; row++)
            {
                Unfilter(raw, offset, current, previous, bytesPerPixel);
                offset += rowBytes + 1;
                converter.Convert(current, passWidth, passRow);

                var y = yStart + row * yStep;
                var target = image.Pixels;
                for (var i = 0; i < passWidth; i++)
                {
                    var destination = y * image.Stride + (xStart + i * xStep) * channels;
                    for (var c = 0; c < channels; c++)
                    {
                        target[destination + c] = passRow[i * channels + c];
                    }
                }

                (previous, current) = (current, previous);
            }
        }

        return image;
    }

    /// <summary>Reverses the per-scanline filter (spec section 9.2); <paramref name="raw"/>[offset] is the filter type.</summary>
    private static void Unfilter(byte[] raw, int offset, byte[] current, byte[] previous, int bytesPerPixel)
    {
        var filter = raw[offset];
        var length = current.Length;
        Buffer.BlockCopy(raw, offset + 1, current, 0, length);

        switch (filter)
        {
            case 0:
                break;
            case 1:
                for (var i = bytesPerPixel; i < length; i++)
                {
                    current[i] = (byte)(current[i] + current[i - bytesPerPixel]);
                }

                break;
            case 2:
                for (var i = 0; i < length; i++)
                {
                    current[i] = (byte)(current[i] + previous[i]);
                }

                break;
            case 3:
                for (var i = 0; i < length; i++)
                {
                    var left = i >= bytesPerPixel ? current[i - bytesPerPixel] : 0;
                    current[i] = (byte)(current[i] + ((left + previous[i]) >> 1));
                }

                break;
            case 4:
                for (var i = 0; i < length; i++)
                {
                    var left = i >= bytesPerPixel ? current[i - bytesPerPixel] : 0;
                    var upLeft = i >= bytesPerPixel ? previous[i - bytesPerPixel] : 0;
                    current[i] = (byte)(current[i] + Paeth(left, previous[i], upLeft));
                }

                break;
            default:
                throw new InvalidDataException($"PNG scanline uses unknown filter type {filter}.");
        }
    }

    private static int Paeth(int left, int up, int upLeft)
    {
        var estimate = left + up - upLeft;
        var distanceLeft = Math.Abs(estimate - left);
        var distanceUp = Math.Abs(estimate - up);
        var distanceUpLeft = Math.Abs(estimate - upLeft);
        if (distanceLeft <= distanceUp && distanceLeft <= distanceUpLeft)
        {
            return left;
        }

        return distanceUp <= distanceUpLeft ? up : upLeft;
    }

    /// <summary>Rounds a 16-bit sample to 8 bits: round(v * 255 / 65535), which is round(v / 257).</summary>
    private static byte To8Bit(int value16)
    {
        return (byte)((value16 + 128) / 257);
    }

    /// <summary>Turns unfiltered scanline bytes into 1-, 3- or 4-channel 8-bit output pixels.</summary>
    private sealed class RowConverter
    {
        private readonly Header _header;
        private readonly byte[] _paletteRgba = Array.Empty<byte>();
        private readonly int _paletteCount;
        private readonly int _transparentGray = -1;
        private readonly int _transparentRed = -1;
        private readonly int _transparentGreen = -1;
        private readonly int _transparentBlue = -1;

        public RowConverter(Header header, byte[]? palette, byte[]? transparency)
        {
            _header = header;

            switch (header.ColorType)
            {
                case 0:
                    if (transparency is { Length: >= 2 })
                    {
                        _transparentGray = BinaryPrimitives.ReadUInt16BigEndian(transparency) & ((1 << header.BitDepth) - 1);
                    }

                    OutputChannels = _transparentGray >= 0 ? 4 : 1;
                    break;
                case 2:
                    if (transparency is { Length: >= 6 })
                    {
                        var mask = header.BitDepth == 16 ? 0xFFFF : 0xFF;
                        _transparentRed = BinaryPrimitives.ReadUInt16BigEndian(transparency) & mask;
                        _transparentGreen = BinaryPrimitives.ReadUInt16BigEndian(transparency.AsSpan(2)) & mask;
                        _transparentBlue = BinaryPrimitives.ReadUInt16BigEndian(transparency.AsSpan(4)) & mask;
                    }

                    OutputChannels = _transparentRed >= 0 ? 4 : 3;
                    break;
                case 3:
                    _paletteCount = palette!.Length / 3;
                    _paletteRgba = new byte[256 * 4];
                    var hasAlpha = false;
                    for (var i = 0; i < 256; i++)
                    {
                        if (i < _paletteCount)
                        {
                            _paletteRgba[i * 4] = palette[i * 3];
                            _paletteRgba[i * 4 + 1] = palette[i * 3 + 1];
                            _paletteRgba[i * 4 + 2] = palette[i * 3 + 2];
                        }

                        // Out-of-range indices render opaque black; entries past the tRNS list are opaque.
                        var alpha = transparency != null && i < transparency.Length ? transparency[i] : (byte)255;
                        _paletteRgba[i * 4 + 3] = alpha;
                        if (alpha != 255 && i < _paletteCount)
                        {
                            hasAlpha = true;
                        }
                    }

                    OutputChannels = hasAlpha ? 4 : 3;
                    break;
                default:
                    OutputChannels = 4;
                    break;
            }
        }

        public int OutputChannels { get; }

        public void Convert(byte[] row, int width, Span<byte> output)
        {
            var depth = _header.BitDepth;
            switch (_header.ColorType)
            {
                case 0:
                    ConvertGray(row, width, output, depth);
                    break;
                case 2:
                    ConvertRgb(row, width, output, depth);
                    break;
                case 3:
                    ConvertPalette(row, width, output, depth);
                    break;
                case 4:
                    for (var x = 0; x < width; x++)
                    {
                        byte gray;
                        byte alpha;
                        if (depth == 16)
                        {
                            gray = To8Bit(row[x * 4] << 8 | row[x * 4 + 1]);
                            alpha = To8Bit(row[x * 4 + 2] << 8 | row[x * 4 + 3]);
                        }
                        else
                        {
                            gray = row[x * 2];
                            alpha = row[x * 2 + 1];
                        }

                        output[x * 4] = gray;
                        output[x * 4 + 1] = gray;
                        output[x * 4 + 2] = gray;
                        output[x * 4 + 3] = alpha;
                    }

                    break;
                default:
                    if (depth == 16)
                    {
                        for (var i = 0; i < width * 4; i++)
                        {
                            output[i] = To8Bit(row[i * 2] << 8 | row[i * 2 + 1]);
                        }
                    }
                    else
                    {
                        row.AsSpan(0, width * 4).CopyTo(output);
                    }

                    break;
            }
        }

        private void ConvertGray(byte[] row, int width, Span<byte> output, int depth)
        {
            var withAlpha = OutputChannels == 4;
            var maxValue = (1 << Math.Min(depth, 8)) - 1;
            for (var x = 0; x < width; x++)
            {
                int sample;
                byte gray;
                if (depth == 16)
                {
                    sample = row[x * 2] << 8 | row[x * 2 + 1];
                    gray = To8Bit(sample);
                }
                else if (depth == 8)
                {
                    sample = row[x];
                    gray = (byte)sample;
                }
                else
                {
                    var bitOffset = x * depth;
                    sample = (row[bitOffset >> 3] >> (8 - depth - (bitOffset & 7))) & maxValue;
                    gray = (byte)(sample * 255 / maxValue);
                }

                if (withAlpha)
                {
                    output[x * 4] = gray;
                    output[x * 4 + 1] = gray;
                    output[x * 4 + 2] = gray;
                    output[x * 4 + 3] = sample == _transparentGray ? (byte)0 : (byte)255;
                }
                else
                {
                    output[x] = gray;
                }
            }
        }

        private void ConvertRgb(byte[] row, int width, Span<byte> output, int depth)
        {
            var withAlpha = OutputChannels == 4;
            var channels = OutputChannels;
            for (var x = 0; x < width; x++)
            {
                int red;
                int green;
                int blue;
                if (depth == 16)
                {
                    red = row[x * 6] << 8 | row[x * 6 + 1];
                    green = row[x * 6 + 2] << 8 | row[x * 6 + 3];
                    blue = row[x * 6 + 4] << 8 | row[x * 6 + 5];
                    output[x * channels] = To8Bit(red);
                    output[x * channels + 1] = To8Bit(green);
                    output[x * channels + 2] = To8Bit(blue);
                }
                else
                {
                    red = row[x * 3];
                    green = row[x * 3 + 1];
                    blue = row[x * 3 + 2];
                    output[x * channels] = (byte)red;
                    output[x * channels + 1] = (byte)green;
                    output[x * channels + 2] = (byte)blue;
                }

                if (withAlpha)
                {
                    var transparent = red == _transparentRed && green == _transparentGreen && blue == _transparentBlue;
                    output[x * 4 + 3] = transparent ? (byte)0 : (byte)255;
                }
            }
        }

        private void ConvertPalette(byte[] row, int width, Span<byte> output, int depth)
        {
            var channels = OutputChannels;
            var mask = (1 << depth) - 1;
            for (var x = 0; x < width; x++)
            {
                int index;
                if (depth == 8)
                {
                    index = row[x];
                }
                else
                {
                    var bitOffset = x * depth;
                    index = (row[bitOffset >> 3] >> (8 - depth - (bitOffset & 7))) & mask;
                }

                var entry = index * 4;
                output[x * channels] = _paletteRgba[entry];
                output[x * channels + 1] = _paletteRgba[entry + 1];
                output[x * channels + 2] = _paletteRgba[entry + 2];
                if (channels == 4)
                {
                    output[x * 4 + 3] = _paletteRgba[entry + 3];
                }
            }
        }
    }

    private struct Header
    {
        public int Width;
        public int Height;
        public int BitDepth;
        public int ColorType;
        public bool Interlaced;
        public int SamplesPerPixel;
        public int BitsPerPixel;
    }

    private static class ChunkType
    {
        public const uint IHDR = 0x49484452;
        public const uint PLTE = 0x504C5445;
        public const uint IDAT = 0x49444154;
        public const uint IEND = 0x49454E44;
        public const uint Trns = 0x74524E53; // "tRNS"
    }
}
