using System.Buffers.Binary;

namespace FrontEndSuite.PdfPlatform.Imaging;

/// <summary>
/// GIF decoder (87a and 89a): global and local color tables, interlacing and the transparent
/// color from the Graphic Control Extension. Only the first frame is decoded, placed on the
/// logical screen; any screen area the frame does not cover is transparent.
/// </summary>
public static class GifDecoder
{
    private const int MaxCodes = 4096;

    public static bool IsGif(ReadOnlySpan<byte> data)
    {
        return data.Length >= 6
            && data[0] == (byte)'G' && data[1] == (byte)'I' && data[2] == (byte)'F'
            && data[3] == (byte)'8' && (data[4] == (byte)'7' || data[4] == (byte)'9') && data[5] == (byte)'a';
    }

    public static RasterImage Decode(byte[] data)
    {
        if (!IsGif(data))
        {
            throw new InvalidDataException("The data is not a GIF image (bad signature).");
        }

        if (data.Length < 13)
        {
            throw new InvalidDataException("GIF is truncated before the logical screen descriptor.");
        }

        var reader = new Reader(data, 6);
        var screenWidth = reader.ReadUInt16();
        var screenHeight = reader.ReadUInt16();
        var screenFlags = reader.ReadByte();
        reader.ReadByte(); // background color index: the canvas starts transparent instead
        reader.ReadByte(); // pixel aspect ratio

        byte[]? globalPalette = null;
        if ((screenFlags & 0x80) != 0)
        {
            globalPalette = reader.ReadBytes(3 * (2 << (screenFlags & 7)));
        }

        var transparentIndex = -1;
        while (!reader.AtEnd)
        {
            var introducer = reader.ReadByte();
            if (introducer == 0x3B)
            {
                break; // trailer
            }

            if (introducer == 0x21)
            {
                var label = reader.ReadByte();
                if (label == 0xF9)
                {
                    var size = reader.ReadByte();
                    var block = reader.ReadBytes(size);
                    if (size >= 4 && (block[0] & 1) != 0)
                    {
                        transparentIndex = block[3];
                    }

                    reader.SkipSubBlocks();
                }
                else
                {
                    reader.SkipSubBlocks();
                }

                continue;
            }

            if (introducer != 0x2C)
            {
                throw new InvalidDataException($"GIF contains an unknown block type 0x{introducer:X2}.");
            }

            return DecodeFrame(ref reader, screenWidth, screenHeight, globalPalette, transparentIndex);
        }

        throw new InvalidDataException("GIF contains no image.");
    }

    private static RasterImage DecodeFrame(ref Reader reader, int screenWidth, int screenHeight, byte[]? globalPalette, int transparentIndex)
    {
        var left = reader.ReadUInt16();
        var top = reader.ReadUInt16();
        var width = reader.ReadUInt16();
        var height = reader.ReadUInt16();
        var flags = reader.ReadByte();

        var palette = globalPalette;
        if ((flags & 0x80) != 0)
        {
            palette = reader.ReadBytes(3 * (2 << (flags & 7)));
        }

        if (palette == null)
        {
            throw new InvalidDataException("GIF image has no color table.");
        }

        if (width == 0 || height == 0)
        {
            throw new InvalidDataException("GIF image has zero size.");
        }

        var minimumCodeSize = reader.ReadByte();
        if (minimumCodeSize is < 1 or > 11)
        {
            throw new InvalidDataException($"GIF uses an invalid LZW code size {minimumCodeSize}.");
        }

        var pixelCount = (long)width * height;
        if (pixelCount > Array.MaxLength)
        {
            throw new InvalidDataException($"A {width}x{height} GIF frame is too large to decode in memory.");
        }

        var indices = DecompressLzw(reader.ReadSubBlocks(), minimumCodeSize, (int)pixelCount);
        var interlaced = (flags & 0x40) != 0;

        // A zero or undersized logical screen is treated as just the frame.
        if (screenWidth == 0 || screenHeight == 0)
        {
            screenWidth = left + width;
            screenHeight = top + height;
        }

        var image = new RasterImage(screenWidth, screenHeight, 4);
        var pixels = image.Pixels;
        var paletteCount = palette.Length / 3;
        var covered = 0L;

        var sourceRow = 0;
        foreach (var y in RowOrder(height, interlaced))
        {
            var screenY = top + y;
            var rowStart = sourceRow * width;
            sourceRow++;
            if (screenY >= screenHeight)
            {
                continue;
            }

            for (var x = 0; x < width; x++)
            {
                var screenX = left + x;
                if (screenX >= screenWidth)
                {
                    break;
                }

                var index = indices[rowStart + x];
                if (index == transparentIndex)
                {
                    continue;
                }

                var target = (screenY * screenWidth + screenX) * 4;
                if (index < paletteCount)
                {
                    pixels[target] = palette[index * 3];
                    pixels[target + 1] = palette[index * 3 + 1];
                    pixels[target + 2] = palette[index * 3 + 2];
                }

                pixels[target + 3] = 255;
                covered++;
            }
        }

        return covered == (long)screenWidth * screenHeight ? image.ToRgb() : image;
    }

    /// <summary>Screen row for each decoded row: sequential, or the four GIF interlace passes.</summary>
    private static IEnumerable<int> RowOrder(int height, bool interlaced)
    {
        if (!interlaced)
        {
            for (var y = 0; y < height; y++)
            {
                yield return y;
            }

            yield break;
        }

        for (var y = 0; y < height; y += 8)
        {
            yield return y;
        }

        for (var y = 4; y < height; y += 8)
        {
            yield return y;
        }

        for (var y = 2; y < height; y += 4)
        {
            yield return y;
        }

        for (var y = 1; y < height; y += 2)
        {
            yield return y;
        }
    }

    /// <summary>
    /// GIF-flavored LZW: codes packed least-significant bit first, widening from minimumCodeSize+1 up to
    /// 12 bits. A full table stops growing until the next clear code (the "deferred clear" encoders use).
    /// Missing data leaves the remaining pixels at index 0.
    /// </summary>
    private static byte[] DecompressLzw(byte[] data, int minimumCodeSize, int pixelCount)
    {
        var output = new byte[pixelCount];
        var prefix = new short[MaxCodes];
        var suffix = new byte[MaxCodes];
        var stack = new byte[MaxCodes + 1];

        var clearCode = 1 << minimumCodeSize;
        var endCode = clearCode + 1;
        for (var code = 0; code < clearCode; code++)
        {
            suffix[code] = (byte)code;
        }

        var codeSize = minimumCodeSize + 1;
        var codeMask = (1 << codeSize) - 1;
        var available = clearCode + 2;
        var oldCode = -1;
        var first = 0;

        var datum = 0;
        var bits = 0;
        var position = 0;
        var written = 0;

        while (written < pixelCount)
        {
            while (bits < codeSize)
            {
                if (position >= data.Length)
                {
                    return output;
                }

                datum |= data[position++] << bits;
                bits += 8;
            }

            var code = datum & codeMask;
            datum >>= codeSize;
            bits -= codeSize;

            if (code == clearCode)
            {
                codeSize = minimumCodeSize + 1;
                codeMask = (1 << codeSize) - 1;
                available = clearCode + 2;
                oldCode = -1;
                continue;
            }

            if (code == endCode)
            {
                break;
            }

            if (oldCode == -1)
            {
                if (code >= clearCode)
                {
                    break; // corrupt: first code after a clear must be a literal
                }

                output[written++] = suffix[code];
                oldCode = code;
                first = code;
                continue;
            }

            if (code > available)
            {
                break; // corrupt: code not yet defined
            }

            var incoming = code;
            var top = 0;
            if (code == available)
            {
                // The code being defined right now: previous string plus its own first byte.
                stack[top++] = (byte)first;
                code = oldCode;
            }

            while (code > endCode)
            {
                stack[top++] = suffix[code];
                code = prefix[code];
            }

            first = suffix[code];
            stack[top++] = (byte)first;

            if (available < MaxCodes)
            {
                prefix[available] = (short)oldCode;
                suffix[available] = (byte)first;
                available++;
                if ((available & codeMask) == 0 && available < MaxCodes)
                {
                    codeSize++;
                    codeMask = (1 << codeSize) - 1;
                }
            }

            oldCode = incoming;
            while (top > 0 && written < pixelCount)
            {
                output[written++] = stack[--top];
            }
        }

        return output;
    }

    private struct Reader
    {
        private readonly byte[] _data;
        private int _position;

        public Reader(byte[] data, int position)
        {
            _data = data;
            _position = position;
        }

        public bool AtEnd => _position >= _data.Length;

        public byte ReadByte()
        {
            if (_position >= _data.Length)
            {
                throw new InvalidDataException("GIF data ended unexpectedly.");
            }

            return _data[_position++];
        }

        public int ReadUInt16()
        {
            if (_position + 2 > _data.Length)
            {
                throw new InvalidDataException("GIF data ended unexpectedly.");
            }

            var value = BinaryPrimitives.ReadUInt16LittleEndian(_data.AsSpan(_position));
            _position += 2;
            return value;
        }

        public byte[] ReadBytes(int count)
        {
            if (_position + count > _data.Length)
            {
                throw new InvalidDataException("GIF data ended unexpectedly.");
            }

            var bytes = _data.AsSpan(_position, count).ToArray();
            _position += count;
            return bytes;
        }

        public void SkipSubBlocks()
        {
            while (_position < _data.Length)
            {
                var size = _data[_position++];
                if (size == 0)
                {
                    return;
                }

                _position += size;
            }
        }

        /// <summary>Concatenates data sub-blocks up to the terminator; a truncated file yields what is present.</summary>
        public byte[] ReadSubBlocks()
        {
            using var output = new MemoryStream();
            while (_position < _data.Length)
            {
                var size = _data[_position++];
                if (size == 0)
                {
                    break;
                }

                var available = Math.Min(size, _data.Length - _position);
                output.Write(_data, _position, available);
                _position += available;
            }

            return output.ToArray();
        }
    }
}
