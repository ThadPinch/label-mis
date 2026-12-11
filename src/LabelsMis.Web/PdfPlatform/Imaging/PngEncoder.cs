using System.Buffers.Binary;
using System.IO.Compression;

namespace FrontEndSuite.PdfPlatform.Imaging;

/// <summary>
/// PNG encoder for 8-bit gray, RGB and RGBA images. Each scanline gets the filter with the smallest
/// sum of absolute differences (the libpng heuristic) before zlib compression. Opaque RGBA images are
/// written as RGB unless <c>keepAlpha</c> is set, since the alpha channel carries no information.
/// </summary>
public static class PngEncoder
{
    private static readonly uint[] CrcTable = BuildCrcTable();

    public static byte[] Encode(RasterImage image, CompressionLevel compression = CompressionLevel.Optimal, bool keepAlpha = false)
    {
        var source = image.Channels == 4 && !keepAlpha && !image.HasTransparency() ? image.ToRgb() : image;
        var channels = source.Channels;
        var colorType = channels switch
        {
            1 => (byte)0,
            3 => (byte)2,
            _ => (byte)6
        };

        using var output = new MemoryStream();
        output.Write(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A });

        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, source.Width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), source.Height);
        header[8] = 8; // bit depth
        header[9] = colorType;
        WriteChunk(output, "IHDR", header);

        WriteChunk(output, "IDAT", CompressScanlines(source, compression));
        WriteChunk(output, "IEND", ReadOnlySpan<byte>.Empty);
        return output.ToArray();
    }

    private static byte[] CompressScanlines(RasterImage image, CompressionLevel compression)
    {
        var stride = image.Stride;
        var bytesPerPixel = image.Channels;
        var previous = new byte[stride];
        var candidates = new byte[5][];
        for (var i = 0; i < candidates.Length; i++)
        {
            candidates[i] = new byte[stride + 1];
            candidates[i][0] = (byte)i;
        }

        using var compressed = new MemoryStream();
        using (var deflater = new ZLibStream(compressed, compression, leaveOpen: true))
        {
            for (var y = 0; y < image.Height; y++)
            {
                var row = image.Pixels.AsSpan(y * stride, stride);
                var best = 0;
                var bestScore = long.MaxValue;
                for (var filter = 0; filter < 5; filter++)
                {
                    var score = ApplyFilter(filter, row, previous, candidates[filter].AsSpan(1), bytesPerPixel);
                    if (score < bestScore)
                    {
                        bestScore = score;
                        best = filter;
                    }
                }

                deflater.Write(candidates[best]);
                row.CopyTo(previous);
            }
        }

        return compressed.ToArray();
    }

    /// <summary>Writes the filtered scanline into <paramref name="target"/> and returns its heuristic cost.</summary>
    private static long ApplyFilter(int filter, ReadOnlySpan<byte> row, ReadOnlySpan<byte> previous, Span<byte> target, int bytesPerPixel)
    {
        long score = 0;
        for (var i = 0; i < row.Length; i++)
        {
            var left = i >= bytesPerPixel ? row[i - bytesPerPixel] : 0;
            var up = previous[i];
            var upLeft = i >= bytesPerPixel ? previous[i - bytesPerPixel] : 0;
            var predicted = filter switch
            {
                0 => 0,
                1 => left,
                2 => up,
                3 => (left + up) >> 1,
                _ => Paeth(left, up, upLeft)
            };

            var value = (byte)(row[i] - predicted);
            target[i] = value;
            score += value < 128 ? value : 256 - value;
        }

        return score;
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

    private static void WriteChunk(Stream output, string type, ReadOnlySpan<byte> body)
    {
        Span<byte> prefix = stackalloc byte[8];
        BinaryPrimitives.WriteInt32BigEndian(prefix, body.Length);
        for (var i = 0; i < 4; i++)
        {
            prefix[4 + i] = (byte)type[i];
        }

        output.Write(prefix);
        output.Write(body);

        var crc = UpdateCrc(0xFFFFFFFFu, prefix[4..]);
        crc = UpdateCrc(crc, body) ^ 0xFFFFFFFFu;
        Span<byte> crcBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBytes, crc);
        output.Write(crcBytes);
    }

    private static uint UpdateCrc(uint crc, ReadOnlySpan<byte> data)
    {
        foreach (var value in data)
        {
            crc = CrcTable[(crc ^ value) & 0xFF] ^ (crc >> 8);
        }

        return crc;
    }

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            }

            table[n] = c;
        }

        return table;
    }
}
