using System.Buffers.Binary;

namespace FrontEndSuite.PdfPlatform.Imaging;

/// <summary>
/// Baseline JPEG encoder (JFIF, 8-bit, Huffman-coded) with per-image optimized Huffman tables.
/// Gray images encode as one luminance component; color images as YCbCr with 2x2 chroma
/// subsampling (4:2:0). Alpha is dropped. Color conversion, chroma downsampling, the forward DCT,
/// quality scaling and Huffman table construction follow libjpeg (cjpeg -optimize), so a quality
/// number means the same thing here as in cjpeg and most other tools.
/// </summary>
public static class JpegEncoder
{
    private static readonly byte[] LuminanceTable =
    {
        16, 11, 10, 16, 24, 40, 51, 61,
        12, 12, 14, 19, 26, 58, 60, 55,
        14, 13, 16, 24, 40, 57, 69, 56,
        14, 17, 22, 29, 51, 87, 80, 62,
        18, 22, 37, 56, 68, 109, 103, 77,
        24, 35, 55, 64, 81, 104, 113, 92,
        49, 64, 78, 87, 103, 121, 120, 101,
        72, 92, 95, 98, 112, 100, 103, 99
    };

    private static readonly byte[] ChrominanceTable =
    {
        17, 18, 24, 47, 99, 99, 99, 99,
        18, 21, 26, 66, 99, 99, 99, 99,
        24, 26, 56, 99, 99, 99, 99, 99,
        47, 66, 99, 99, 99, 99, 99, 99,
        99, 99, 99, 99, 99, 99, 99, 99,
        99, 99, 99, 99, 99, 99, 99, 99,
        99, 99, 99, 99, 99, 99, 99, 99,
        99, 99, 99, 99, 99, 99, 99, 99
    };

    /// <summary>Encodes <paramref name="image"/> at <paramref name="quality"/> (1-100, clamped).</summary>
    public static byte[] Encode(RasterImage image, int quality = 90)
    {
        if (image.Width > 65535 || image.Height > 65535)
        {
            throw new NotSupportedException($"JPEG cannot store a {image.Width}x{image.Height} image (65535 pixel limit).");
        }

        quality = Math.Clamp(quality, 1, 100);
        var quantTables = new[] { ScaleTable(LuminanceTable, quality), ScaleTable(ChrominanceTable, quality) };
        var components = image.Channels == 1
            ? BuildGrayComponents(image)
            : BuildColorComponents(image.Channels == 3 ? image : image.ToRgb());

        foreach (var component in components)
        {
            QuantizeComponent(component, quantTables[component.TableIndex]);
        }

        // Luma blocks that exist only to complete the last MCU column/row carry no image. libjpeg
        // codes them as zero AC with the DC repeated (jccoefct.c), the cheapest possible block.
        if (components.Length > 1)
        {
            var luma = components[0];
            FillDummyBlocks(luma, (image.Width + 7) / 8, (image.Height + 7) / 8);
        }

        var mcusWide = components[0].BlocksWide / components[0].H;
        var mcusHigh = components[0].BlocksHigh / components[0].V;

        // Pass 1 gathers symbol statistics, pass 2 writes with the resulting optimal tables.
        var tableCount = components.Length == 1 ? 1 : 2;
        var dcFrequencies = new long[tableCount][];
        var acFrequencies = new long[tableCount][];
        for (var i = 0; i < tableCount; i++)
        {
            dcFrequencies[i] = new long[257];
            acFrequencies[i] = new long[257];
        }

        EncodeScan(components, mcusWide, mcusHigh, new StatisticsSink(dcFrequencies, acFrequencies));

        var dcTables = new HuffmanCode[tableCount];
        var acTables = new HuffmanCode[tableCount];
        for (var i = 0; i < tableCount; i++)
        {
            dcTables[i] = HuffmanCode.BuildOptimal(dcFrequencies[i]);
            acTables[i] = HuffmanCode.BuildOptimal(acFrequencies[i]);
        }

        using var output = new MemoryStream();
        WriteHeaders(output, image.Width, image.Height, components, quantTables, dcTables, acTables);
        var writer = new BitWriter(output);
        EncodeScan(components, mcusWide, mcusHigh, new CodeSink(writer, dcTables, acTables));
        writer.Flush();
        output.WriteByte(0xFF);
        output.WriteByte(0xD9);
        return output.ToArray();
    }

    /// <summary>libjpeg's jpeg_quality_scaling + jpeg_add_quant_table with force_baseline.</summary>
    private static int[] ScaleTable(byte[] basic, int quality)
    {
        var scale = quality < 50 ? 5000 / quality : 200 - quality * 2;
        var table = new int[64];
        for (var i = 0; i < 64; i++)
        {
            table[i] = Math.Clamp((basic[i] * scale + 50) / 100, 1, 255);
        }

        return table;
    }

    private static Component[] BuildGrayComponents(RasterImage image)
    {
        var width = RoundUp(image.Width, 8);
        var height = RoundUp(image.Height, 8);
        var plane = new byte[width * height];
        for (var y = 0; y < height; y++)
        {
            var sourceRow = Math.Min(y, image.Height - 1) * image.Width;
            for (var x = 0; x < width; x++)
            {
                plane[y * width + x] = image.Pixels[sourceRow + Math.Min(x, image.Width - 1)];
            }
        }

        return new[] { new Component(1, 1, 1, 0, plane, width, height) };
    }

    /// <summary>
    /// RGB to YCbCr with libjpeg's fixed-point tables (jccolor.c), edges replicated to whole 16x16
    /// MCUs, then Cb/Cr box-averaged 2x2 with libjpeg's alternating rounding bias (jcsample.c).
    /// </summary>
    private static Component[] BuildColorComponents(RasterImage image)
    {
        var width = RoundUp(image.Width, 16);
        var height = RoundUp(image.Height, 16);
        var luma = new byte[width * height];
        var chromaBlue = new byte[width * height];
        var chromaRed = new byte[width * height];
        var pixels = image.Pixels;

        for (var y = 0; y < height; y++)
        {
            var sourceRow = Math.Min(y, image.Height - 1) * image.Width;
            for (var x = 0; x < width; x++)
            {
                var s = (sourceRow + Math.Min(x, image.Width - 1)) * 3;
                int r = pixels[s];
                int g = pixels[s + 1];
                int b = pixels[s + 2];
                var t = y * width + x;
                luma[t] = (byte)((ColorTables.RY[r] + ColorTables.GY[g] + ColorTables.BY[b]) >> 16);
                chromaBlue[t] = (byte)((ColorTables.RCb[r] + ColorTables.GCb[g] + ColorTables.BCb[b]) >> 16);
                chromaRed[t] = (byte)((ColorTables.BCb[r] + ColorTables.GCr[g] + ColorTables.BCr[b]) >> 16);
            }
        }

        var chromaWidth = width / 2;
        var chromaHeight = height / 2;
        return new[]
        {
            new Component(1, 2, 2, 0, luma, width, height),
            new Component(2, 1, 1, 1, Downsample(chromaBlue, width, chromaWidth, chromaHeight), chromaWidth, chromaHeight),
            new Component(3, 1, 1, 1, Downsample(chromaRed, width, chromaWidth, chromaHeight), chromaWidth, chromaHeight)
        };
    }

    private static byte[] Downsample(byte[] plane, int stride, int width, int height)
    {
        var output = new byte[width * height];
        for (var y = 0; y < height; y++)
        {
            var top = y * 2 * stride;
            var bottom = top + stride;
            var bias = 1;
            for (var x = 0; x < width; x++)
            {
                var sx = x * 2;
                output[y * width + x] = (byte)((plane[top + sx] + plane[top + sx + 1] + plane[bottom + sx] + plane[bottom + sx + 1] + bias) >> 2);
                bias ^= 3;
            }
        }

        return output;
    }

    /// <summary>Forward DCT and quantization of every 8x8 block, stored in natural order.</summary>
    private static void QuantizeComponent(Component component, int[] quant)
    {
        var divisors = new int[64];
        for (var i = 0; i < 64; i++)
        {
            divisors[i] = quant[i] << 3; // the forward DCT leaves results scaled up by 8
        }

        var block = new int[64];
        var blocks = component.Blocks;
        var stride = component.Width;
        for (var by = 0; by < component.BlocksHigh; by++)
        {
            for (var bx = 0; bx < component.BlocksWide; bx++)
            {
                var origin = by * 8 * stride + bx * 8;
                for (var row = 0; row < 8; row++)
                {
                    var source = origin + row * stride;
                    for (var column = 0; column < 8; column++)
                    {
                        block[row * 8 + column] = component.Plane[source + column] - 128;
                    }
                }

                ForwardDct(block);

                var offset = (by * component.BlocksWide + bx) * 64;
                for (var i = 0; i < 64; i++)
                {
                    var value = block[i];
                    var divisor = divisors[i];
                    blocks[offset + i] = (short)(value < 0
                        ? -((-value + (divisor >> 1)) / divisor)
                        : (value + (divisor >> 1)) / divisor);
                }
            }
        }
    }

    private static void FillDummyBlocks(Component component, int realBlocksWide, int realBlocksHigh)
    {
        var blocks = component.Blocks;
        for (var by = 0; by < component.BlocksHigh; by++)
        {
            for (var bx = 0; bx < component.BlocksWide; bx++)
            {
                if (bx < realBlocksWide && by < realBlocksHigh)
                {
                    continue;
                }

                // Right-edge dummies copy the block to their left; bottom dummies copy the last
                // block of the row above within the same MCU (the previous block in MCU order).
                var sourceX = by < realBlocksHigh ? bx - 1 : (bx / component.H) * component.H + component.H - 1;
                var sourceY = by < realBlocksHigh ? by : by - 1;
                var offset = (by * component.BlocksWide + bx) * 64;
                Array.Clear(blocks, offset, 64);
                blocks[offset] = blocks[(sourceY * component.BlocksWide + sourceX) * 64];
            }
        }
    }

    private static void EncodeScan(Component[] components, int mcusWide, int mcusHigh, ISymbolSink sink)
    {
        foreach (var component in components)
        {
            component.Predictor = 0;
        }

        for (var mcuY = 0; mcuY < mcusHigh; mcuY++)
        {
            for (var mcuX = 0; mcuX < mcusWide; mcuX++)
            {
                for (var c = 0; c < components.Length; c++)
                {
                    var component = components[c];
                    for (var v = 0; v < component.V; v++)
                    {
                        for (var h = 0; h < component.H; h++)
                        {
                            var blockY = mcuY * component.V + v;
                            var blockX = mcuX * component.H + h;
                            EncodeBlock(component, (blockY * component.BlocksWide + blockX) * 64, sink);
                        }
                    }
                }
            }
        }
    }

    private static void EncodeBlock(Component component, int offset, ISymbolSink sink)
    {
        var blocks = component.Blocks;
        var table = component.TableIndex;

        var difference = blocks[offset] - component.Predictor;
        component.Predictor = blocks[offset];
        var size = BitLength(difference);
        sink.Dc(table, size, difference);

        var run = 0;
        for (var k = 1; k < 64; k++)
        {
            int value = blocks[offset + JpegZigZag.Natural[k]];
            if (value == 0)
            {
                run++;
                continue;
            }

            while (run > 15)
            {
                sink.Ac(table, 0xF0, 0, 0);
                run -= 16;
            }

            size = BitLength(value);
            sink.Ac(table, (run << 4) | size, size, value);
            run = 0;
        }

        if (run > 0)
        {
            sink.Ac(table, 0x00, 0, 0);
        }
    }

    private static int BitLength(int value)
    {
        var magnitude = value < 0 ? -value : value;
        var bits = 0;
        while (magnitude != 0)
        {
            bits++;
            magnitude >>= 1;
        }

        return bits;
    }

    /// <summary>libjpeg's accurate integer forward DCT (jfdctint.c); output is scaled up by 8.</summary>
    private static void ForwardDct(int[] data)
    {
        const int constBits = 13;
        const int pass1Bits = 2;

        for (var row = 0; row < 64; row += 8)
        {
            long tmp0 = data[row] + data[row + 7];
            long tmp7 = data[row] - data[row + 7];
            long tmp1 = data[row + 1] + data[row + 6];
            long tmp6 = data[row + 1] - data[row + 6];
            long tmp2 = data[row + 2] + data[row + 5];
            long tmp5 = data[row + 2] - data[row + 5];
            long tmp3 = data[row + 3] + data[row + 4];
            long tmp4 = data[row + 3] - data[row + 4];

            var tmp10 = tmp0 + tmp3;
            var tmp13 = tmp0 - tmp3;
            var tmp11 = tmp1 + tmp2;
            var tmp12 = tmp1 - tmp2;

            data[row] = (int)((tmp10 + tmp11) << pass1Bits);
            data[row + 4] = (int)((tmp10 - tmp11) << pass1Bits);

            var z1 = (tmp12 + tmp13) * Fix.F0_541196100;
            data[row + 2] = Descale(z1 + tmp13 * Fix.F0_765366865, constBits - pass1Bits);
            data[row + 6] = Descale(z1 - tmp12 * Fix.F1_847759065, constBits - pass1Bits);

            OddPart(tmp4, tmp5, tmp6, tmp7, out var out7, out var out5, out var out3, out var out1);
            data[row + 7] = Descale(out7, constBits - pass1Bits);
            data[row + 5] = Descale(out5, constBits - pass1Bits);
            data[row + 3] = Descale(out3, constBits - pass1Bits);
            data[row + 1] = Descale(out1, constBits - pass1Bits);
        }

        for (var column = 0; column < 8; column++)
        {
            long tmp0 = data[column] + data[column + 56];
            long tmp7 = data[column] - data[column + 56];
            long tmp1 = data[column + 8] + data[column + 48];
            long tmp6 = data[column + 8] - data[column + 48];
            long tmp2 = data[column + 16] + data[column + 40];
            long tmp5 = data[column + 16] - data[column + 40];
            long tmp3 = data[column + 24] + data[column + 32];
            long tmp4 = data[column + 24] - data[column + 32];

            var tmp10 = tmp0 + tmp3;
            var tmp13 = tmp0 - tmp3;
            var tmp11 = tmp1 + tmp2;
            var tmp12 = tmp1 - tmp2;

            data[column] = Descale(tmp10 + tmp11, pass1Bits);
            data[column + 32] = Descale(tmp10 - tmp11, pass1Bits);

            var z1 = (tmp12 + tmp13) * Fix.F0_541196100;
            data[column + 16] = Descale(z1 + tmp13 * Fix.F0_765366865, constBits + pass1Bits);
            data[column + 48] = Descale(z1 - tmp12 * Fix.F1_847759065, constBits + pass1Bits);

            OddPart(tmp4, tmp5, tmp6, tmp7, out var out7, out var out5, out var out3, out var out1);
            data[column + 56] = Descale(out7, constBits + pass1Bits);
            data[column + 40] = Descale(out5, constBits + pass1Bits);
            data[column + 24] = Descale(out3, constBits + pass1Bits);
            data[column + 8] = Descale(out1, constBits + pass1Bits);
        }
    }

    private static void OddPart(long tmp4, long tmp5, long tmp6, long tmp7, out long out7, out long out5, out long out3, out long out1)
    {
        var z1 = tmp4 + tmp7;
        var z2 = tmp5 + tmp6;
        var z3 = tmp4 + tmp6;
        var z4 = tmp5 + tmp7;
        var z5 = (z3 + z4) * Fix.F1_175875602;

        tmp4 *= Fix.F0_298631336;
        tmp5 *= Fix.F2_053119869;
        tmp6 *= Fix.F3_072711026;
        tmp7 *= Fix.F1_501321110;
        z1 *= -Fix.F0_899976223;
        z2 *= -Fix.F2_562915447;
        z3 = z3 * -Fix.F1_961570560 + z5;
        z4 = z4 * -Fix.F0_390180644 + z5;

        out7 = tmp4 + z1 + z3;
        out5 = tmp5 + z2 + z4;
        out3 = tmp6 + z2 + z3;
        out1 = tmp7 + z1 + z4;
    }

    private static int Descale(long value, int shift)
    {
        return (int)((value + (1L << (shift - 1))) >> shift);
    }

    private static int RoundUp(int value, int multiple)
    {
        return (value + multiple - 1) / multiple * multiple;
    }

    private static void WriteHeaders(
        Stream output,
        int width,
        int height,
        Component[] components,
        int[][] quantTables,
        HuffmanCode[] dcTables,
        HuffmanCode[] acTables)
    {
        output.Write(new byte[] { 0xFF, 0xD8 });

        // APP0 JFIF 1.01, no density information, no thumbnail.
        output.Write(new byte[]
        {
            0xFF, 0xE0, 0x00, 0x10, (byte)'J', (byte)'F', (byte)'I', (byte)'F', 0x00,
            0x01, 0x01, 0x00, 0x00, 0x01, 0x00, 0x01, 0x00, 0x00
        });

        var tableCount = components.Length == 1 ? 1 : 2;
        WriteMarker(output, 0xDB, 65 * tableCount);
        for (var t = 0; t < tableCount; t++)
        {
            output.WriteByte((byte)t);
            for (var k = 0; k < 64; k++)
            {
                output.WriteByte((byte)quantTables[t][JpegZigZag.Natural[k]]);
            }
        }

        WriteMarker(output, 0xC0, 6 + components.Length * 3);
        output.WriteByte(8);
        WriteUInt16(output, height);
        WriteUInt16(output, width);
        output.WriteByte((byte)components.Length);
        foreach (var component in components)
        {
            output.WriteByte((byte)component.Id);
            output.WriteByte((byte)((component.H << 4) | component.V));
            output.WriteByte((byte)component.TableIndex);
        }

        var huffmanLength = 0;
        for (var t = 0; t < tableCount; t++)
        {
            huffmanLength += 17 + dcTables[t].Values.Length + 17 + acTables[t].Values.Length;
        }

        WriteMarker(output, 0xC4, huffmanLength);
        for (var t = 0; t < tableCount; t++)
        {
            WriteHuffmanTable(output, 0x00 | t, dcTables[t]);
            WriteHuffmanTable(output, 0x10 | t, acTables[t]);
        }

        WriteMarker(output, 0xDA, 4 + components.Length * 2);
        output.WriteByte((byte)components.Length);
        foreach (var component in components)
        {
            output.WriteByte((byte)component.Id);
            output.WriteByte((byte)((component.TableIndex << 4) | component.TableIndex));
        }

        output.WriteByte(0);  // spectral start
        output.WriteByte(63); // spectral end
        output.WriteByte(0);  // successive approximation
    }

    private static void WriteHuffmanTable(Stream output, int classAndId, HuffmanCode table)
    {
        output.WriteByte((byte)classAndId);
        for (var length = 1; length <= 16; length++)
        {
            output.WriteByte(table.Counts[length]);
        }

        output.Write(table.Values);
    }

    /// <summary>Writes a marker and the length field for <paramref name="payloadLength"/> bytes of body.</summary>
    private static void WriteMarker(Stream output, byte marker, int payloadLength)
    {
        output.WriteByte(0xFF);
        output.WriteByte(marker);
        WriteUInt16(output, payloadLength + 2);
    }

    private static void WriteUInt16(Stream output, int value)
    {
        Span<byte> bytes = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(bytes, (ushort)value);
        output.Write(bytes);
    }

    private sealed class Component
    {
        public Component(int id, int h, int v, int tableIndex, byte[] plane, int width, int height)
        {
            Id = id;
            H = h;
            V = v;
            TableIndex = tableIndex;
            Plane = plane;
            Width = width;
            BlocksWide = width / 8;
            BlocksHigh = height / 8;
            Blocks = new short[(long)BlocksWide * BlocksHigh * 64];
        }

        public int Id { get; }

        public int H { get; }

        public int V { get; }

        /// <summary>Quantization and Huffman table slot: 0 for luminance, 1 for chrominance.</summary>
        public int TableIndex { get; }

        public byte[] Plane { get; }

        public int Width { get; }

        public int BlocksWide { get; }

        public int BlocksHigh { get; }

        public short[] Blocks { get; }

        public int Predictor { get; set; }
    }

    private interface ISymbolSink
    {
        void Dc(int table, int size, int value);

        void Ac(int table, int symbol, int size, int value);
    }

    private sealed class StatisticsSink : ISymbolSink
    {
        private readonly long[][] _dc;
        private readonly long[][] _ac;

        public StatisticsSink(long[][] dc, long[][] ac)
        {
            _dc = dc;
            _ac = ac;
        }

        public void Dc(int table, int size, int value)
        {
            _dc[table][size]++;
        }

        public void Ac(int table, int symbol, int size, int value)
        {
            _ac[table][symbol]++;
        }
    }

    private sealed class CodeSink : ISymbolSink
    {
        private readonly BitWriter _writer;
        private readonly HuffmanCode[] _dc;
        private readonly HuffmanCode[] _ac;

        public CodeSink(BitWriter writer, HuffmanCode[] dc, HuffmanCode[] ac)
        {
            _writer = writer;
            _dc = dc;
            _ac = ac;
        }

        public void Dc(int table, int size, int value)
        {
            var code = _dc[table];
            _writer.Write(code.Codes[size], code.Lengths[size]);
            WriteValue(size, value);
        }

        public void Ac(int table, int symbol, int size, int value)
        {
            var code = _ac[table];
            _writer.Write(code.Codes[symbol], code.Lengths[symbol]);
            WriteValue(size, value);
        }

        /// <summary>Magnitude bits: the value itself when positive, its ones' complement when negative.</summary>
        private void WriteValue(int size, int value)
        {
            if (size > 0)
            {
                _writer.Write((value < 0 ? value - 1 : value) & ((1 << size) - 1), size);
            }
        }
    }

    /// <summary>A Huffman table as stored in DHT (counts per length + symbols) plus the derived codes.</summary>
    private sealed class HuffmanCode
    {
        private HuffmanCode(byte[] counts, byte[] values)
        {
            Counts = counts;
            Values = values;

            var code = 0;
            var k = 0;
            for (var length = 1; length <= 16; length++)
            {
                for (var i = 0; i < counts[length]; i++)
                {
                    var symbol = values[k++];
                    Codes[symbol] = code++;
                    Lengths[symbol] = length;
                }

                code <<= 1;
            }
        }

        /// <summary>Number of codes of each length; index 1..16.</summary>
        public byte[] Counts { get; }

        public byte[] Values { get; }

        public int[] Codes { get; } = new int[256];

        public int[] Lengths { get; } = new int[256];

        /// <summary>
        /// libjpeg's jpeg_gen_optimal_table (ITU T.81 Annex K.2): Huffman code lengths from the
        /// symbol counts, limited to 16 bits, with a reserved pseudo-symbol so no code is all ones.
        /// </summary>
        public static HuffmanCode BuildOptimal(long[] frequencies)
        {
            const int maxCodeLength = 32;
            var frequency = (long[])frequencies.Clone();
            var codeSize = new int[257];
            var others = new int[257];
            Array.Fill(others, -1);
            frequency[256] = 1;

            while (true)
            {
                var c1 = -1;
                var smallest = long.MaxValue;
                for (var i = 0; i <= 256; i++)
                {
                    if (frequency[i] != 0 && frequency[i] <= smallest)
                    {
                        smallest = frequency[i];
                        c1 = i;
                    }
                }

                var c2 = -1;
                smallest = long.MaxValue;
                for (var i = 0; i <= 256; i++)
                {
                    if (frequency[i] != 0 && frequency[i] <= smallest && i != c1)
                    {
                        smallest = frequency[i];
                        c2 = i;
                    }
                }

                if (c2 < 0)
                {
                    break;
                }

                frequency[c1] += frequency[c2];
                frequency[c2] = 0;

                codeSize[c1]++;
                while (others[c1] >= 0)
                {
                    c1 = others[c1];
                    codeSize[c1]++;
                }

                others[c1] = c2;

                codeSize[c2]++;
                while (others[c2] >= 0)
                {
                    c2 = others[c2];
                    codeSize[c2]++;
                }
            }

            var bits = new int[maxCodeLength + 1];
            for (var i = 0; i <= 256; i++)
            {
                if (codeSize[i] > 0)
                {
                    bits[codeSize[i]]++;
                }
            }

            var length = maxCodeLength;
            for (; length > 16; length--)
            {
                while (bits[length] > 0)
                {
                    var prefix = length - 2;
                    while (bits[prefix] == 0)
                    {
                        prefix--;
                    }

                    bits[length] -= 2;
                    bits[length - 1]++;
                    bits[prefix + 1] += 2;
                    bits[prefix]--;
                }
            }

            while (bits[length] == 0)
            {
                length--;
            }

            bits[length]--; // drop the pseudo-symbol from the longest length

            var counts = new byte[17];
            var total = 0;
            for (var i = 1; i <= 16; i++)
            {
                counts[i] = (byte)bits[i];
                total += bits[i];
            }

            var values = new byte[total];
            var p = 0;
            for (var size = 1; size <= maxCodeLength && p < total; size++)
            {
                for (var symbol = 0; symbol <= 255 && p < total; symbol++)
                {
                    if (codeSize[symbol] == size)
                    {
                        values[p++] = (byte)symbol;
                    }
                }
            }

            return new HuffmanCode(counts, values);
        }
    }

    /// <summary>Entropy-coded output: most significant bit first, 0xFF followed by a stuffed 0x00, padded with 1-bits.</summary>
    private sealed class BitWriter
    {
        private readonly Stream _output;
        private ulong _buffer;
        private int _count;

        public BitWriter(Stream output)
        {
            _output = output;
        }

        public void Write(int bits, int length)
        {
            _buffer = (_buffer << length) | (uint)(bits & ((1 << length) - 1));
            _count += length;
            while (_count >= 8)
            {
                _count -= 8;
                var value = (byte)(_buffer >> _count);
                _output.WriteByte(value);
                if (value == 0xFF)
                {
                    _output.WriteByte(0x00);
                }
            }
        }

        public void Flush()
        {
            if (_count > 0)
            {
                Write(0x7F, 8 - _count);
            }
        }
    }

    /// <summary>libjpeg's jccolor.c RGB to YCbCr tables (16 fractional bits, rounding folded in).</summary>
    private static class ColorTables
    {
        public static readonly int[] RY = new int[256];
        public static readonly int[] GY = new int[256];
        public static readonly int[] BY = new int[256];
        public static readonly int[] RCb = new int[256];
        public static readonly int[] GCb = new int[256];

        /// <summary>B to Cb and R to Cr share one table: 0.5 * x plus the 128 offset and rounding.</summary>
        public static readonly int[] BCb = new int[256];

        public static readonly int[] GCr = new int[256];
        public static readonly int[] BCr = new int[256];

        static ColorTables()
        {
            const int half = 1 << 15;
            const int offset = 128 << 16;
            for (var i = 0; i < 256; i++)
            {
                RY[i] = FixValue(0.29900) * i;
                GY[i] = FixValue(0.58700) * i;
                BY[i] = FixValue(0.11400) * i + half;
                RCb[i] = -FixValue(0.16874) * i;
                GCb[i] = -FixValue(0.33126) * i;
                BCb[i] = FixValue(0.50000) * i + offset + half - 1;
                GCr[i] = -FixValue(0.41869) * i;
                BCr[i] = -FixValue(0.08131) * i;
            }
        }

        private static int FixValue(double value)
        {
            return (int)(value * 65536 + 0.5);
        }
    }

    /// <summary>jfdctint.c constants: FIX(x) with 13 fractional bits.</summary>
    private static class Fix
    {
        public const long F0_298631336 = 2446;
        public const long F0_390180644 = 3196;
        public const long F0_541196100 = 4433;
        public const long F0_765366865 = 6270;
        public const long F0_899976223 = 7373;
        public const long F1_175875602 = 9633;
        public const long F1_501321110 = 12299;
        public const long F1_847759065 = 15137;
        public const long F1_961570560 = 16069;
        public const long F2_053119869 = 16819;
        public const long F2_562915447 = 20995;
        public const long F3_072711026 = 25172;
    }
}
