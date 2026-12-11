using System.Buffers.Binary;
using System.Numerics;

namespace FrontEndSuite.PdfPlatform.Imaging;

/// <summary>
/// BMP/DIB decoder: OS/2 core and Windows v3-v5 headers; 1/2/4/8-bit palette, 16/24/32-bit direct
/// color with default or bitfield masks, RLE4/RLE8, and embedded PNG/JPEG payloads. Bottom-up and
/// top-down row order. A 32-bit BI_RGB file whose fourth bytes are all zero is read as opaque
/// (that byte is officially unused, and most writers leave it 0); otherwise it is used as alpha.
/// Pixels an RLE bitmap skips over are transparent.
/// </summary>
public static class BmpDecoder
{
    private const int BiRgb = 0;
    private const int BiRle8 = 1;
    private const int BiRle4 = 2;
    private const int BiBitfields = 3;
    private const int BiJpeg = 4;
    private const int BiPng = 5;
    private const int BiAlphaBitfields = 6;

    public static bool IsBmp(ReadOnlySpan<byte> data)
    {
        return data.Length >= 18 && data[0] == (byte)'B' && data[1] == (byte)'M';
    }

    public static RasterImage Decode(byte[] data)
    {
        if (!IsBmp(data))
        {
            throw new InvalidDataException("The data is not a BMP image (bad signature).");
        }

        var pixelOffset = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(10));
        var headerSize = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(14));
        if (headerSize < 12 || 14 + headerSize > data.Length)
        {
            throw new InvalidDataException($"BMP has an invalid header size {headerSize}.");
        }

        var header = data.AsSpan(14, headerSize);
        int width;
        int height;
        int bitsPerPixel;
        var compression = BiRgb;
        var colorsUsed = 0;
        var paletteEntrySize = 4;

        if (headerSize == 12)
        {
            width = BinaryPrimitives.ReadUInt16LittleEndian(header[4..]);
            height = BinaryPrimitives.ReadInt16LittleEndian(header[6..]);
            bitsPerPixel = BinaryPrimitives.ReadUInt16LittleEndian(header[10..]);
            paletteEntrySize = 3;
        }
        else
        {
            if (headerSize < 16)
            {
                throw new InvalidDataException($"BMP has an invalid header size {headerSize}.");
            }

            width = BinaryPrimitives.ReadInt32LittleEndian(header[4..]);
            height = BinaryPrimitives.ReadInt32LittleEndian(header[8..]);
            bitsPerPixel = BinaryPrimitives.ReadUInt16LittleEndian(header[14..]);
            if (headerSize >= 20)
            {
                compression = BinaryPrimitives.ReadInt32LittleEndian(header[16..]);
            }

            if (headerSize >= 36)
            {
                colorsUsed = BinaryPrimitives.ReadInt32LittleEndian(header[32..]);
            }

            if (headerSize == 64 && compression is 3 or 4)
            {
                // OS/2 2.x reuses these values for Huffman 1D and RLE24.
                throw new NotSupportedException("OS/2 Huffman and RLE24 compressed BMP images are not supported.");
            }
        }

        var topDown = height < 0;
        height = Math.Abs(height);
        if (width <= 0 || height <= 0)
        {
            throw new InvalidDataException($"BMP has invalid dimensions {width}x{height}.");
        }

        if (compression is BiPng or BiJpeg)
        {
            var payload = data.AsSpan(Math.Clamp(pixelOffset, 0, data.Length)).ToArray();
            return compression == BiPng ? PngDecoder.Decode(payload) : JpegDecoder.Decode(payload);
        }

        // Bitfield masks live in the v2+ header, or right after a 40-byte header.
        var masks = new uint[4];
        var hasMasks = false;
        var masksAfterHeader = 0;
        if (compression is BiBitfields or BiAlphaBitfields)
        {
            hasMasks = true;
            var maskCount = compression == BiAlphaBitfields ? 4 : 3;
            ReadOnlySpan<byte> maskSource;
            if (headerSize >= 52)
            {
                maskSource = header[40..];
                if (headerSize >= 56)
                {
                    maskCount = 4;
                }
            }
            else
            {
                masksAfterHeader = maskCount * 4;
                if (14 + headerSize + masksAfterHeader > data.Length)
                {
                    throw new InvalidDataException("BMP bitfield masks are truncated.");
                }

                maskSource = data.AsSpan(14 + headerSize, masksAfterHeader);
            }

            for (var i = 0; i < maskCount && (i + 1) * 4 <= maskSource.Length; i++)
            {
                masks[i] = BinaryPrimitives.ReadUInt32LittleEndian(maskSource[(i * 4)..]);
            }
        }

        byte[]? palette = null;
        if (bitsPerPixel <= 8)
        {
            var count = colorsUsed > 0 && colorsUsed <= 1 << bitsPerPixel ? colorsUsed : 1 << bitsPerPixel;
            var paletteStart = 14 + headerSize + masksAfterHeader;
            var available = Math.Max(0, Math.Min(count, (data.Length - paletteStart) / paletteEntrySize));
            palette = new byte[256 * 3];
            for (var i = 0; i < available; i++)
            {
                var entry = paletteStart + i * paletteEntrySize;
                palette[i * 3] = data[entry + 2];
                palette[i * 3 + 1] = data[entry + 1];
                palette[i * 3 + 2] = data[entry];
            }
        }

        if (pixelOffset <= 0 || pixelOffset >= data.Length)
        {
            throw new InvalidDataException("BMP pixel data offset is outside the file.");
        }

        return compression switch
        {
            BiRle8 when bitsPerPixel == 8 => DecodeRle(data, pixelOffset, width, height, topDown, palette!, fourBit: false),
            BiRle4 when bitsPerPixel == 4 => DecodeRle(data, pixelOffset, width, height, topDown, palette!, fourBit: true),
            BiRgb or BiBitfields or BiAlphaBitfields => DecodeUncompressed(
                data, pixelOffset, width, height, topDown, bitsPerPixel, palette, hasMasks ? masks : null),
            _ => throw new NotSupportedException($"BMP compression type {compression} with {bitsPerPixel} bits per pixel is not supported.")
        };
    }

    private static RasterImage DecodeUncompressed(
        byte[] data,
        int pixelOffset,
        int width,
        int height,
        bool topDown,
        int bitsPerPixel,
        byte[]? palette,
        uint[]? masks)
    {
        if (bitsPerPixel is not (1 or 2 or 4 or 8 or 16 or 24 or 32))
        {
            throw new NotSupportedException($"BMP with {bitsPerPixel} bits per pixel is not supported.");
        }

        var rowBytes = (int)(((long)width * bitsPerPixel + 31) / 32 * 4);
        if (bitsPerPixel is 16 or 32 && masks == null)
        {
            masks = bitsPerPixel == 16
                ? new uint[] { 0x7C00, 0x03E0, 0x001F, 0 }
                : new uint[] { 0x00FF0000, 0x0000FF00, 0x000000FF, 0 };
        }

        // 32-bit BI_RGB: only treat the spare byte as alpha if a writer actually used it.
        var implicitAlpha = false;
        if (bitsPerPixel == 32 && masks![3] == 0 && masks[0] == 0x00FF0000 && masks[1] == 0x0000FF00 && masks[2] == 0x000000FF)
        {
            implicitAlpha = AnyNonZeroSpareByte(data, pixelOffset, width, height, rowBytes);
            if (implicitAlpha)
            {
                masks[3] = 0xFF000000;
            }
        }

        var hasAlpha = masks != null && masks[3] != 0;
        var channels = hasAlpha ? 4 : 3;
        var image = new RasterImage(width, height, channels);
        var pixels = image.Pixels;
        var fields = masks != null ? masks.Select(mask => new BitField(mask)).ToArray() : null;

        for (var row = 0; row < height; row++)
        {
            var source = pixelOffset + (long)row * rowBytes;
            if (source >= data.Length)
            {
                break; // truncated file: remaining rows stay black
            }

            var y = topDown ? row : height - 1 - row;
            var target = y * image.Stride;
            var rowData = data.AsSpan((int)source, (int)Math.Min(rowBytes, data.Length - source));

            for (var x = 0; x < width; x++)
            {
                var t = target + x * channels;
                switch (bitsPerPixel)
                {
                    case 1:
                    case 2:
                    case 4:
                    case 8:
                    {
                        var bitOffset = x * bitsPerPixel;
                        if ((bitOffset >> 3) >= rowData.Length)
                        {
                            break;
                        }

                        var index = (rowData[bitOffset >> 3] >> (8 - bitsPerPixel - (bitOffset & 7))) & ((1 << bitsPerPixel) - 1);
                        pixels[t] = palette![index * 3];
                        pixels[t + 1] = palette[index * 3 + 1];
                        pixels[t + 2] = palette[index * 3 + 2];
                        break;
                    }

                    case 24:
                    {
                        var s = x * 3;
                        if (s + 2 >= rowData.Length)
                        {
                            break;
                        }

                        pixels[t] = rowData[s + 2];
                        pixels[t + 1] = rowData[s + 1];
                        pixels[t + 2] = rowData[s];
                        break;
                    }

                    default:
                    {
                        var size = bitsPerPixel / 8;
                        var s = x * size;
                        if (s + size > rowData.Length)
                        {
                            break;
                        }

                        var value = size == 2
                            ? BinaryPrimitives.ReadUInt16LittleEndian(rowData[s..])
                            : BinaryPrimitives.ReadUInt32LittleEndian(rowData[s..]);
                        pixels[t] = fields![0].Extract(value);
                        pixels[t + 1] = fields[1].Extract(value);
                        pixels[t + 2] = fields[2].Extract(value);
                        if (hasAlpha)
                        {
                            pixels[t + 3] = fields[3].Extract(value);
                        }

                        break;
                    }
                }
            }
        }

        return image;
    }

    private static bool AnyNonZeroSpareByte(byte[] data, int pixelOffset, int width, int height, int rowBytes)
    {
        for (var row = 0; row < height; row++)
        {
            var start = pixelOffset + (long)row * rowBytes;
            for (var x = 0; x < width; x++)
            {
                var index = start + x * 4 + 3;
                if (index >= data.Length)
                {
                    return false;
                }

                if (data[index] != 0)
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// RLE8/RLE4 (bottom-up unless the height was negative). Escape codes: 0 end of line, 1 end of
    /// bitmap, 2 delta move; 3+ an absolute run padded to 16 bits.
    /// </summary>
    private static RasterImage DecodeRle(byte[] data, int position, int width, int height, bool topDown, byte[] palette, bool fourBit)
    {
        var image = new RasterImage(width, height, 4);
        var pixels = image.Pixels;
        var x = 0;
        var row = 0;
        var complete = true;

        void Put(int index)
        {
            if (x < width && row < height)
            {
                var y = topDown ? row : height - 1 - row;
                var t = (y * width + x) * 4;
                pixels[t] = palette[index * 3];
                pixels[t + 1] = palette[index * 3 + 1];
                pixels[t + 2] = palette[index * 3 + 2];
                pixels[t + 3] = 255;
            }

            x++;
        }

        while (position + 1 < data.Length && row < height)
        {
            int count = data[position++];
            int value = data[position++];
            if (count > 0)
            {
                for (var i = 0; i < count; i++)
                {
                    Put(fourBit ? ((i & 1) == 0 ? value >> 4 : value & 0x0F) : value);
                }

                continue;
            }

            if (value == 0)
            {
                x = 0;
                row++;
            }
            else if (value == 1)
            {
                break;
            }
            else if (value == 2)
            {
                if (position + 1 >= data.Length)
                {
                    break;
                }

                x += data[position++];
                row += data[position++];
            }
            else
            {
                var byteCount = fourBit ? (value + 1) / 2 : value;
                for (var i = 0; i < value; i++)
                {
                    var source = position + (fourBit ? i / 2 : i);
                    if (source >= data.Length)
                    {
                        break;
                    }

                    var index = fourBit ? ((i & 1) == 0 ? data[source] >> 4 : data[source] & 0x0F) : data[source];
                    Put(index);
                }

                position += byteCount + (byteCount & 1);
            }
        }

        for (var i = 3; i < pixels.Length && complete; i += 4)
        {
            complete = pixels[i] == 255;
        }

        return complete ? image.ToRgb() : image;
    }

    /// <summary>One channel mask: shift and width, scaled to 8 bits.</summary>
    private readonly struct BitField
    {
        private readonly uint _mask;
        private readonly int _shift;
        private readonly int _bits;

        public BitField(uint mask)
        {
            _mask = mask;
            _shift = mask == 0 ? 0 : BitOperations.TrailingZeroCount(mask);
            _bits = mask == 0 ? 0 : BitOperations.PopCount(mask >> _shift);
        }

        /// <summary>
        /// Scales the field to 8 bits the way ImageSharp and ImageMagick do: narrower fields repeat
        /// their bit pattern (5-bit 0b10000 becomes 0b10000100), wider fields keep their top 8 bits.
        /// </summary>
        public byte Extract(uint value)
        {
            if (_bits == 0)
            {
                return 0;
            }

            var sample = (value & _mask) >> _shift;
            if (_bits >= 8)
            {
                return (byte)(sample >> (_bits - 8));
            }

            var result = 0u;
            for (var filled = 0; filled < 8; filled += _bits)
            {
                result = (result << _bits) | sample;
            }

            // Drop the surplus low bits from the last repetition.
            var total = ((8 + _bits - 1) / _bits) * _bits;
            return (byte)(result >> (total - 8));
        }
    }
}
