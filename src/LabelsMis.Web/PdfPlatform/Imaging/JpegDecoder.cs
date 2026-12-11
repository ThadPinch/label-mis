using System.Buffers.Binary;

namespace FrontEndSuite.PdfPlatform.Imaging;

/// <summary>
/// JPEG decoder for 8-bit Huffman-coded images: baseline and extended sequential (SOF0/SOF1) and
/// progressive (SOF2), any sampling factors, restart intervals. Gray images decode to 1 channel,
/// YCbCr/RGB images to 3; CMYK/YCCK are converted to RGB with an unmanaged formula (no ICC).
/// It follows libjpeg's default decompression (accurate integer IDCT, "fancy" triangle upsampling
/// for 2x chroma, the same fixed-point YCbCr to RGB tables), so output matches djpeg to rounding.
/// Arithmetic-coded, lossless, hierarchical and 12-bit JPEGs throw <see cref="NotSupportedException"/>.
/// EXIF orientation is not applied.
/// </summary>
public static class JpegDecoder
{
    public static bool IsJpeg(ReadOnlySpan<byte> data)
    {
        return data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF;
    }

    public static RasterImage Decode(byte[] data)
    {
        if (data.Length < 4 || data[0] != 0xFF || data[1] != 0xD8)
        {
            throw new InvalidDataException("The data is not a JPEG image (missing SOI marker).");
        }

        var decoder = new FrameDecoder(data);
        decoder.ReadSegments();
        return decoder.BuildImage();
    }

    private sealed class Component
    {
        public int Id;
        public int H;
        public int V;
        public int QuantTableId;
        public int[]? Quant;
        public int Width;
        public int Height;
        public int BlocksPerLine;
        public int BlocksPerColumn;
        public int BlockStride;
        public short[] Coefficients = Array.Empty<short>();
        public int Predictor;
        public HuffmanTable? DcTable;
        public HuffmanTable? AcTable;
    }

    private sealed class FrameDecoder
    {
        private readonly byte[] _data;
        private readonly int[]?[] _quantTables = new int[]?[4];
        private readonly HuffmanTable?[] _dcTables = new HuffmanTable?[4];
        private readonly HuffmanTable?[] _acTables = new HuffmanTable?[4];
        private readonly List<Component> _components = new();
        private bool _haveFrame;
        private bool _progressive;
        private int _width;
        private int _height;
        private int _maxH;
        private int _maxV;
        private int _mcusPerLine;
        private int _mcusPerColumn;
        private int _restartInterval;
        private bool _sawJfif;
        private bool _sawAdobe;
        private int _adobeTransform = -1;
        private int _scansDecoded;

        public FrameDecoder(byte[] data)
        {
            _data = data;
        }

        public void ReadSegments()
        {
            var position = 2;
            while (position < _data.Length)
            {
                if (_data[position] != 0xFF)
                {
                    position++; // stray byte between segments
                    continue;
                }

                if (position + 1 >= _data.Length)
                {
                    break;
                }

                var marker = _data[position + 1];
                position += 2;

                if (marker == 0xFF)
                {
                    position--; // fill byte; the next 0xFF starts the marker
                    continue;
                }

                if (marker == 0xD9)
                {
                    break; // EOI
                }

                if (marker is 0x00 or 0x01 or 0xD8 or (>= 0xD0 and <= 0xD7))
                {
                    continue; // standalone markers carry no length
                }

                if (position + 2 > _data.Length)
                {
                    break;
                }

                var length = BinaryPrimitives.ReadUInt16BigEndian(_data.AsSpan(position));
                if (length < 2 || position + length > _data.Length)
                {
                    if (marker == 0xDA || !_haveFrame)
                    {
                        throw new InvalidDataException($"JPEG segment 0x{marker:X2} runs past the end of the file.");
                    }

                    break; // truncated trailing segment after the image data
                }

                var segment = _data.AsSpan(position + 2, length - 2);
                switch (marker)
                {
                    case 0xC0:
                    case 0xC1:
                        ReadFrame(segment, progressive: false);
                        break;
                    case 0xC2:
                        ReadFrame(segment, progressive: true);
                        break;
                    case 0xC3:
                        throw new NotSupportedException("Lossless JPEG images are not supported.");
                    case >= 0xC5 and <= 0xC7:
                    case >= 0xCD and <= 0xCF:
                        throw new NotSupportedException("Hierarchical JPEG images are not supported.");
                    case >= 0xC9 and <= 0xCB:
                        throw new NotSupportedException("Arithmetic-coded JPEG images are not supported.");
                    case 0xC4:
                        ReadHuffmanTables(segment);
                        break;
                    case 0xDB:
                        ReadQuantTables(segment);
                        break;
                    case 0xDD:
                        _restartInterval = segment.Length >= 2 ? BinaryPrimitives.ReadUInt16BigEndian(segment) : 0;
                        break;
                    case 0xE0:
                        if (segment.Length >= 5 && segment[..5].SequenceEqual("JFIF\0"u8))
                        {
                            _sawJfif = true;
                        }

                        break;
                    case 0xEE:
                        if (segment.Length >= 12 && segment[..5].SequenceEqual("Adobe"u8))
                        {
                            _sawAdobe = true;
                            _adobeTransform = segment[11];
                        }

                        break;
                    case 0xDA:
                        position = DecodeScan(segment, position + length);
                        continue;
                }

                position += length;
            }

            if (!_haveFrame)
            {
                throw new InvalidDataException("JPEG has no frame header (SOF marker).");
            }

            if (_scansDecoded == 0)
            {
                throw new InvalidDataException("JPEG has no image data (SOS marker).");
            }
        }

        private void ReadFrame(ReadOnlySpan<byte> segment, bool progressive)
        {
            if (_haveFrame)
            {
                throw new InvalidDataException("JPEG has more than one frame header.");
            }

            if (segment.Length < 6)
            {
                throw new InvalidDataException("JPEG frame header is too short.");
            }

            var precision = segment[0];
            if (precision != 8)
            {
                throw new NotSupportedException($"{precision}-bit JPEG images are not supported (only 8-bit).");
            }

            _height = BinaryPrimitives.ReadUInt16BigEndian(segment[1..]);
            _width = BinaryPrimitives.ReadUInt16BigEndian(segment[3..]);
            var count = segment[5];
            if (_width == 0 || _height == 0)
            {
                throw new NotSupportedException("JPEG images whose height is set by a DNL marker are not supported.");
            }

            if (count is not (1 or 3 or 4) || segment.Length < 6 + count * 3)
            {
                throw new NotSupportedException($"JPEG images with {count} color components are not supported.");
            }

            for (var i = 0; i < count; i++)
            {
                var entry = segment[(6 + i * 3)..];
                var component = new Component
                {
                    Id = entry[0],
                    H = entry[1] >> 4,
                    V = entry[1] & 15,
                    QuantTableId = entry[2] & 3
                };

                if (component.H is < 1 or > 4 || component.V is < 1 or > 4)
                {
                    throw new InvalidDataException("JPEG component has invalid sampling factors.");
                }

                _components.Add(component);
            }

            _maxH = _components.Max(c => c.H);
            _maxV = _components.Max(c => c.V);
            _mcusPerLine = DivideRoundUp(_width, 8 * _maxH);
            _mcusPerColumn = DivideRoundUp(_height, 8 * _maxV);

            foreach (var component in _components)
            {
                component.Width = DivideRoundUp(_width * component.H, _maxH);
                component.Height = DivideRoundUp(_height * component.V, _maxV);
                component.BlocksPerLine = DivideRoundUp(component.Width, 8);
                component.BlocksPerColumn = DivideRoundUp(component.Height, 8);
                component.BlockStride = _mcusPerLine * component.H;
                var blockRows = _mcusPerColumn * component.V;
                var coefficientCount = (long)component.BlockStride * blockRows * 64;
                if (coefficientCount > Array.MaxLength)
                {
                    throw new InvalidDataException($"A {_width}x{_height} JPEG is too large to decode in memory.");
                }

                component.Coefficients = new short[coefficientCount];
            }

            _progressive = progressive;
            _haveFrame = true;
        }

        private void ReadQuantTables(ReadOnlySpan<byte> segment)
        {
            var offset = 0;
            while (offset < segment.Length)
            {
                var precision = segment[offset] >> 4;
                var id = segment[offset] & 15;
                offset++;
                var size = precision == 0 ? 64 : 128;
                if (id > 3 || offset + size > segment.Length)
                {
                    throw new InvalidDataException("JPEG quantization table is invalid.");
                }

                var table = new int[64];
                for (var k = 0; k < 64; k++)
                {
                    table[JpegZigZag.Natural[k]] = precision == 0
                        ? segment[offset + k]
                        : BinaryPrimitives.ReadUInt16BigEndian(segment[(offset + k * 2)..]);
                }

                _quantTables[id] = table;
                offset += size;
            }
        }

        private void ReadHuffmanTables(ReadOnlySpan<byte> segment)
        {
            var offset = 0;
            while (offset + 17 <= segment.Length)
            {
                var tableClass = segment[offset] >> 4;
                var id = segment[offset] & 15;
                var counts = segment.Slice(offset + 1, 16);
                var total = 0;
                foreach (var count in counts)
                {
                    total += count;
                }

                offset += 17;
                if (id > 3 || tableClass > 1 || total > 256 || offset + total > segment.Length)
                {
                    throw new InvalidDataException("JPEG Huffman table is invalid.");
                }

                var table = new HuffmanTable(counts, segment.Slice(offset, total));
                if (tableClass == 0)
                {
                    _dcTables[id] = table;
                }
                else
                {
                    _acTables[id] = table;
                }

                offset += total;
            }
        }

        private int DecodeScan(ReadOnlySpan<byte> header, int dataStart)
        {
            if (!_haveFrame)
            {
                throw new InvalidDataException("JPEG scan appears before the frame header.");
            }

            var count = header.Length > 0 ? header[0] : 0;
            if (count is < 1 or > 4 || header.Length < 4 + count * 2)
            {
                throw new InvalidDataException("JPEG scan header is invalid.");
            }

            var components = new Component[count];
            for (var i = 0; i < count; i++)
            {
                var id = header[1 + i * 2];
                var tables = header[2 + i * 2];
                var component = _components.FirstOrDefault(c => c.Id == id)
                    ?? throw new InvalidDataException($"JPEG scan references unknown component {id}.");
                component.DcTable = _dcTables[tables >> 4 & 3];
                component.AcTable = _acTables[tables & 3];
                component.Quant ??= _quantTables[component.QuantTableId]
                    ?? throw new InvalidDataException($"JPEG component {id} uses an undefined quantization table.");
                components[i] = component;
            }

            var spectralStart = header[1 + count * 2];
            var spectralEnd = header[2 + count * 2];
            var approximationHigh = header[3 + count * 2] >> 4;
            var approximationLow = header[3 + count * 2] & 15;

            if (!_progressive)
            {
                spectralStart = 0;
                spectralEnd = 63;
                approximationHigh = 0;
                approximationLow = 0;
            }
            else if (spectralEnd > 63 || spectralStart > spectralEnd || (spectralStart == 0 && spectralEnd != 0) || (spectralStart > 0 && count != 1))
            {
                throw new InvalidDataException("JPEG progressive scan parameters are invalid.");
            }

            // Sequential scans need both tables; progressive DC-first needs DC, AC scans need AC, DC refinement needs neither.
            var needsDc = !_progressive || (spectralStart == 0 && approximationHigh == 0);
            var needsAc = !_progressive || spectralStart > 0;
            foreach (var component in components)
            {
                if ((needsDc && component.DcTable == null) || (needsAc && component.AcTable == null))
                {
                    throw new InvalidDataException("JPEG scan uses an undefined Huffman table.");
                }

                component.Predictor = 0;
            }

            var scan = new ScanDecoder(new BitReader(_data, dataStart), spectralStart, spectralEnd, approximationLow);

            Action<Component, int> decodeBlock = !_progressive
                ? scan.DecodeBaseline
                : spectralStart == 0
                    ? approximationHigh == 0 ? scan.DecodeDcFirst : scan.DecodeDcRefine
                    : approximationHigh == 0 ? scan.DecodeAcFirst : scan.DecodeAcRefine;

            var single = components.Length == 1;
            var single0 = components[0];
            var totalMcus = single
                ? single0.BlocksPerLine * single0.BlocksPerColumn
                : _mcusPerLine * _mcusPerColumn;
            var interval = _restartInterval > 0 ? _restartInterval : totalMcus;

            var mcu = 0;
            while (mcu < totalMcus)
            {
                for (var n = 0; n < interval && mcu < totalMcus; n++, mcu++)
                {
                    if (single)
                    {
                        var row = mcu / single0.BlocksPerLine;
                        var column = mcu % single0.BlocksPerLine;
                        decodeBlock(single0, (row * single0.BlockStride + column) * 64);
                        continue;
                    }

                    var mcuRow = mcu / _mcusPerLine;
                    var mcuColumn = mcu % _mcusPerLine;
                    foreach (var component in components)
                    {
                        for (var v = 0; v < component.V; v++)
                        {
                            var row = mcuRow * component.V + v;
                            for (var h = 0; h < component.H; h++)
                            {
                                var column = mcuColumn * component.H + h;
                                decodeBlock(component, (row * component.BlockStride + column) * 64);
                            }
                        }
                    }
                }

                if (mcu < totalMcus)
                {
                    if (!scan.Reader.SkipRestartMarker())
                    {
                        break; // corrupt: missing RSTn, keep what decoded so far
                    }

                    scan.ResetForRestart();
                    foreach (var component in components)
                    {
                        component.Predictor = 0;
                    }
                }
            }

            _scansDecoded++;
            return scan.Reader.FindNextMarker();
        }

        public RasterImage BuildImage()
        {
            var planes = new byte[_components.Count][];
            for (var i = 0; i < _components.Count; i++)
            {
                planes[i] = Upsample(_components[i], RenderComponent(_components[i]));
                _components[i].Coefficients = Array.Empty<short>(); // free as we go on large images
            }

            var pixelCount = _width * _height;
            if (_components.Count == 1)
            {
                return new RasterImage(_width, _height, 1, planes[0]);
            }

            var image = new RasterImage(_width, _height, 3);
            var output = image.Pixels;

            if (_components.Count == 3)
            {
                if (IsRgbColorSpace())
                {
                    for (int i = 0, t = 0; i < pixelCount; i++, t += 3)
                    {
                        output[t] = planes[0][i];
                        output[t + 1] = planes[1][i];
                        output[t + 2] = planes[2][i];
                    }
                }
                else
                {
                    for (int i = 0, t = 0; i < pixelCount; i++, t += 3)
                    {
                        YccToRgb(planes[0][i], planes[1][i], planes[2][i], output, t);
                    }
                }

                return image;
            }

            // Four components: CMYK, or YCCK when the Adobe marker says so. Adobe CMYK is stored
            // inverted (255 = no ink), which is the convention every modern writer follows.
            var ycck = _sawAdobe && _adobeTransform != 0;
            var inverted = _sawAdobe;
            var scratch = new byte[3];
            for (int i = 0, t = 0; i < pixelCount; i++, t += 3)
            {
                int c;
                int m;
                int y;
                if (ycck)
                {
                    YccToRgb(planes[0][i], planes[1][i], planes[2][i], scratch, 0);
                    c = 255 - scratch[0];
                    m = 255 - scratch[1];
                    y = 255 - scratch[2];
                }
                else
                {
                    c = planes[0][i];
                    m = planes[1][i];
                    y = planes[2][i];
                }

                int k = planes[3][i];
                if (!inverted)
                {
                    c = 255 - c;
                    m = 255 - m;
                    y = 255 - y;
                    k = 255 - k;
                }

                // Stored (inverted) values: c = 255 - C, so R = (1 - C)(1 - K) = c * k.
                output[t] = (byte)((c * k + 127) / 255);
                output[t + 1] = (byte)((m * k + 127) / 255);
                output[t + 2] = (byte)((y * k + 127) / 255);
            }

            return image;
        }

        /// <summary>libjpeg's rule for three-component images: JFIF means YCbCr, Adobe transform 0 or 'R','G','B' ids mean RGB.</summary>
        private bool IsRgbColorSpace()
        {
            if (_sawJfif)
            {
                return false;
            }

            if (_sawAdobe)
            {
                return _adobeTransform == 0;
            }

            return _components[0].Id == 'R' && _components[1].Id == 'G' && _components[2].Id == 'B';
        }

        /// <summary>Dequantizes and inverse-transforms every block of a component into a sample plane.</summary>
        private static byte[] RenderComponent(Component component)
        {
            var stride = component.BlocksPerLine * 8;
            var plane = new byte[(long)stride * component.BlocksPerColumn * 8];
            var quant = component.Quant;
            if (quant == null)
            {
                return plane; // component never appeared in a scan: leave it mid-black
            }

            var workspace = new int[64];
            for (var row = 0; row < component.BlocksPerColumn; row++)
            {
                for (var column = 0; column < component.BlocksPerLine; column++)
                {
                    var offset = (row * component.BlockStride + column) * 64;
                    JpegIdct.Transform(component.Coefficients, offset, quant, workspace, plane, row * 8 * stride + column * 8, stride);
                }
            }

            return plane;
        }

        /// <summary>
        /// Brings a component to full image size. 2x horizontal and/or vertical chroma uses libjpeg's
        /// triangle ("fancy") filter; any other ratio replicates samples.
        /// </summary>
        private byte[] Upsample(Component component, byte[] plane)
        {
            var stride = component.BlocksPerLine * 8;
            var output = new byte[_width * _height];
            var sameWidth = component.H == _maxH;
            var sameHeight = component.V == _maxV;

            if (sameWidth && sameHeight)
            {
                for (var y = 0; y < _height; y++)
                {
                    Buffer.BlockCopy(plane, y * stride, output, y * _width, _width);
                }

                return output;
            }

            var twiceWidth = component.H * 2 == _maxH;
            var twiceHeight = component.V * 2 == _maxV;
            var fancy = component.Width > 2; // libjpeg applies this to the h2 filters only

            if (twiceWidth && sameHeight && fancy)
            {
                var row = new byte[component.Width * 2];
                for (var y = 0; y < _height; y++)
                {
                    FancyRowH2(plane, y * stride, component.Width, row);
                    Buffer.BlockCopy(row, 0, output, y * _width, _width);
                }

                return output;
            }

            if (sameWidth && twiceHeight)
            {
                for (var inRow = 0; inRow < component.Height; inRow++)
                {
                    for (var v = 0; v < 2; v++)
                    {
                        var outRow = inRow * 2 + v;
                        if (outRow >= _height)
                        {
                            break;
                        }

                        var far = v == 0 ? Math.Max(inRow - 1, 0) : Math.Min(inRow + 1, component.Height - 1);
                        var bias = v == 0 ? 1 : 2;
                        var near = inRow * stride;
                        var other = far * stride;
                        var target = outRow * _width;
                        for (var x = 0; x < _width; x++)
                        {
                            output[target + x] = (byte)((plane[near + x] * 3 + plane[other + x] + bias) >> 2);
                        }
                    }
                }

                return output;
            }

            if (twiceWidth && twiceHeight && fancy)
            {
                var row = new byte[component.Width * 2];
                var columnSums = new int[component.Width];
                for (var inRow = 0; inRow < component.Height; inRow++)
                {
                    for (var v = 0; v < 2; v++)
                    {
                        var outRow = inRow * 2 + v;
                        if (outRow >= _height)
                        {
                            break;
                        }

                        var far = v == 0 ? Math.Max(inRow - 1, 0) : Math.Min(inRow + 1, component.Height - 1);
                        var near = inRow * stride;
                        var other = far * stride;
                        for (var x = 0; x < component.Width; x++)
                        {
                            columnSums[x] = plane[near + x] * 3 + plane[other + x];
                        }

                        FancyColumnSumsH2(columnSums, component.Width, row);
                        Buffer.BlockCopy(row, 0, output, outRow * _width, _width);
                    }
                }

                return output;
            }

            // Replication, which also covers non-integral sampling ratios.
            for (var y = 0; y < _height; y++)
            {
                var sourceRow = Math.Min(y * component.V / _maxV, component.Height - 1) * stride;
                var target = y * _width;
                for (var x = 0; x < _width; x++)
                {
                    output[target + x] = plane[sourceRow + Math.Min(x * component.H / _maxH, component.Width - 1)];
                }
            }

            return output;
        }

        /// <summary>libjpeg h2v1_fancy_upsample: each output sample is 3/4 nearer + 1/4 further input sample.</summary>
        private static void FancyRowH2(byte[] plane, int offset, int width, byte[] row)
        {
            int value = plane[offset];
            row[0] = (byte)value;
            row[1] = (byte)((value * 3 + plane[offset + 1] + 2) >> 2);
            var o = 2;
            for (var x = 1; x < width - 1; x++)
            {
                value = plane[offset + x] * 3;
                row[o++] = (byte)((value + plane[offset + x - 1] + 1) >> 2);
                row[o++] = (byte)((value + plane[offset + x + 1] + 2) >> 2);
            }

            value = plane[offset + width - 1];
            row[o++] = (byte)((value * 3 + plane[offset + width - 2] + 1) >> 2);
            row[o] = (byte)value;
        }

        /// <summary>libjpeg h2v2_fancy_upsample, horizontal half: works on 3*near + far column sums.</summary>
        private static void FancyColumnSumsH2(int[] sums, int width, byte[] row)
        {
            var current = sums[0];
            var next = sums[1];
            row[0] = (byte)((current * 4 + 8) >> 4);
            row[1] = (byte)((current * 3 + next + 7) >> 4);
            var last = current;
            current = next;
            var o = 2;
            for (var x = 2; x < width; x++)
            {
                next = sums[x];
                row[o++] = (byte)((current * 3 + last + 8) >> 4);
                row[o++] = (byte)((current * 3 + next + 7) >> 4);
                last = current;
                current = next;
            }

            row[o++] = (byte)((current * 3 + last + 8) >> 4);
            row[o] = (byte)((current * 4 + 7) >> 4);
        }

        private static void YccToRgb(int y, int cb, int cr, byte[] output, int offset)
        {
            output[offset] = Clamp(y + ColorTables.CrToR[cr]);
            output[offset + 1] = Clamp(y + ((ColorTables.CbToG[cb] + ColorTables.CrToG[cr]) >> 16));
            output[offset + 2] = Clamp(y + ColorTables.CbToB[cb]);
        }

        private static byte Clamp(int value)
        {
            return (byte)(value < 0 ? 0 : value > 255 ? 255 : value);
        }

        private static int DivideRoundUp(int value, int divisor)
        {
            return (value + divisor - 1) / divisor;
        }
    }

    /// <summary>Entropy decoding for one scan; the block methods follow libjpeg's jdhuff.c / jdphuff.c.</summary>
    private sealed class ScanDecoder
    {
        private readonly int _spectralStart;
        private readonly int _spectralEnd;
        private readonly int _approximationLow;
        private int _endOfBandRun;

        public ScanDecoder(BitReader reader, int spectralStart, int spectralEnd, int approximationLow)
        {
            Reader = reader;
            _spectralStart = spectralStart;
            _spectralEnd = spectralEnd;
            _approximationLow = approximationLow;
        }

        public BitReader Reader { get; }

        public void ResetForRestart()
        {
            _endOfBandRun = 0;
        }

        public void DecodeBaseline(Component component, int offset)
        {
            var coefficients = component.Coefficients;
            var size = DecodeSymbol(component.DcTable!);
            var difference = size == 0 ? 0 : Extend(Reader.ReadBits(size), size);
            component.Predictor += difference;
            coefficients[offset] = (short)component.Predictor;

            var ac = component.AcTable!;
            for (var k = 1; k < 64; k++)
            {
                var symbol = DecodeSymbol(ac);
                var run = symbol >> 4;
                size = symbol & 15;
                if (size == 0)
                {
                    if (run != 15)
                    {
                        break; // end of block
                    }

                    k += 15;
                    continue;
                }

                k += run;
                if (k > 63)
                {
                    break;
                }

                coefficients[offset + JpegZigZag.Natural[k]] = (short)Extend(Reader.ReadBits(size), size);
            }
        }

        public void DecodeDcFirst(Component component, int offset)
        {
            var size = DecodeSymbol(component.DcTable!);
            var difference = size == 0 ? 0 : Extend(Reader.ReadBits(size), size);
            component.Predictor += difference;
            component.Coefficients[offset] = (short)(component.Predictor << _approximationLow);
        }

        public void DecodeDcRefine(Component component, int offset)
        {
            if (Reader.ReadBits(1) != 0)
            {
                component.Coefficients[offset] |= (short)(1 << _approximationLow);
            }
        }

        public void DecodeAcFirst(Component component, int offset)
        {
            if (_endOfBandRun > 0)
            {
                _endOfBandRun--;
                return;
            }

            var coefficients = component.Coefficients;
            var ac = component.AcTable!;
            for (var k = _spectralStart; k <= _spectralEnd; k++)
            {
                var symbol = DecodeSymbol(ac);
                var run = symbol >> 4;
                var size = symbol & 15;
                if (size != 0)
                {
                    k += run;
                    if (k > 63)
                    {
                        break;
                    }

                    coefficients[offset + JpegZigZag.Natural[k]] = (short)(Extend(Reader.ReadBits(size), size) * (1 << _approximationLow));
                }
                else if (run == 15)
                {
                    k += 15;
                }
                else
                {
                    _endOfBandRun = (1 << run) - 1;
                    if (run > 0)
                    {
                        _endOfBandRun += Reader.ReadBits(run);
                    }

                    break;
                }
            }
        }

        public void DecodeAcRefine(Component component, int offset)
        {
            var coefficients = component.Coefficients;
            var positive = 1 << _approximationLow;
            var negative = -1 << _approximationLow;
            var k = _spectralStart;

            if (_endOfBandRun == 0)
            {
                var ac = component.AcTable!;
                for (; k <= _spectralEnd; k++)
                {
                    var symbol = DecodeSymbol(ac);
                    var run = symbol >> 4;
                    var size = symbol & 15;
                    var value = 0;
                    if (size != 0)
                    {
                        // A newly nonzero coefficient always has magnitude 1 at this bit position.
                        value = Reader.ReadBits(1) != 0 ? positive : negative;
                    }
                    else if (run != 15)
                    {
                        _endOfBandRun = 1 << run;
                        if (run > 0)
                        {
                            _endOfBandRun += Reader.ReadBits(run);
                        }

                        break;
                    }

                    // Skip already-nonzero coefficients (refining each) and `run` still-zero ones.
                    while (k <= _spectralEnd)
                    {
                        var index = offset + JpegZigZag.Natural[k];
                        if (coefficients[index] != 0)
                        {
                            RefineNonZero(coefficients, index, positive, negative);
                        }
                        else
                        {
                            if (--run < 0)
                            {
                                break;
                            }
                        }

                        k++;
                    }

                    if (value != 0 && k <= 63)
                    {
                        coefficients[offset + JpegZigZag.Natural[k]] = (short)value;
                    }
                }
            }

            if (_endOfBandRun > 0)
            {
                for (; k <= _spectralEnd; k++)
                {
                    var index = offset + JpegZigZag.Natural[k];
                    if (coefficients[index] != 0)
                    {
                        RefineNonZero(coefficients, index, positive, negative);
                    }
                }

                _endOfBandRun--;
            }
        }

        private void RefineNonZero(short[] coefficients, int index, int positive, int negative)
        {
            if (Reader.ReadBits(1) != 0 && (coefficients[index] & positive) == 0)
            {
                coefficients[index] = (short)(coefficients[index] + (coefficients[index] >= 0 ? positive : negative));
            }
        }

        private int DecodeSymbol(HuffmanTable table)
        {
            var bits = Reader.Peek16();
            var entry = table.Lookup[bits >> (16 - HuffmanTable.LookupBits)];
            if (entry != 0)
            {
                Reader.Skip(entry >> 8);
                return entry & 0xFF;
            }

            for (var length = HuffmanTable.LookupBits + 1; length <= 16; length++)
            {
                var code = bits >> (16 - length);
                if (code <= table.MaxCode[length])
                {
                    Reader.Skip(length);
                    return table.Values[code + table.ValueOffset[length]];
                }
            }

            // Corrupt data: libjpeg fakes a zero symbol and carries on.
            Reader.Skip(16);
            return 0;
        }

        private static int Extend(int value, int size)
        {
            return value < 1 << (size - 1) ? value - (1 << size) + 1 : value;
        }
    }

    private sealed class HuffmanTable
    {
        public const int LookupBits = 9;

        public HuffmanTable(ReadOnlySpan<byte> counts, ReadOnlySpan<byte> values)
        {
            Values = values.ToArray();
            var code = 0;
            var k = 0;
            for (var length = 1; length <= 16; length++)
            {
                ValueOffset[length] = k - code;
                for (var i = 0; i < counts[length - 1]; i++)
                {
                    if (length <= LookupBits)
                    {
                        var shift = LookupBits - length;
                        var start = code << shift;
                        var end = Math.Min(start + (1 << shift), Lookup.Length);
                        for (var j = start; j < end; j++)
                        {
                            Lookup[j] = (ushort)(length << 8 | Values[k]);
                        }
                    }

                    code++;
                    k++;
                }

                MaxCode[length] = counts[length - 1] > 0 ? code - 1 : -1;
                code <<= 1;
            }
        }

        /// <summary>Entry = length &lt;&lt; 8 | symbol for codes of at most <see cref="LookupBits"/> bits; 0 = longer code.</summary>
        public ushort[] Lookup { get; } = new ushort[1 << LookupBits];

        public int[] MaxCode { get; } = new int[18];

        public int[] ValueOffset { get; } = new int[18];

        public byte[] Values { get; }
    }

    /// <summary>Entropy-coded segment reader: removes 0xFF00 stuffing and feeds zeros once a marker is reached.</summary>
    private sealed class BitReader
    {
        private readonly byte[] _data;
        private int _position;
        private ulong _buffer;
        private int _count;
        private bool _atMarker;

        public BitReader(byte[] data, int position)
        {
            _data = data;
            _position = position;
        }

        public int Peek16()
        {
            if (_count < 16)
            {
                Fill();
            }

            return (int)(_buffer >> (_count - 16)) & 0xFFFF;
        }

        public void Skip(int bits)
        {
            _count -= bits;
        }

        public int ReadBits(int bits)
        {
            if (bits == 0)
            {
                return 0;
            }

            if (_count < bits)
            {
                Fill();
            }

            _count -= bits;
            return (int)(_buffer >> _count) & ((1 << bits) - 1);
        }

        /// <summary>Drops leftover bits and steps over the RSTn marker expected at a restart boundary.</summary>
        public bool SkipRestartMarker()
        {
            _count = 0;
            _buffer = 0;
            _atMarker = false;
            var position = FindNextMarker();
            if (position + 1 < _data.Length && _data[position + 1] is >= 0xD0 and <= 0xD7)
            {
                _position = position + 2;
                return true;
            }

            _position = position;
            return false;
        }

        /// <summary>Position of the next marker (0xFF not followed by 0x00) at or after the read position.</summary>
        public int FindNextMarker()
        {
            var position = _position;
            while (position + 1 < _data.Length)
            {
                if (_data[position] == 0xFF && _data[position + 1] != 0x00 && _data[position + 1] != 0xFF)
                {
                    return position;
                }

                position++;
            }

            return _data.Length;
        }

        private void Fill()
        {
            while (_count <= 48)
            {
                var value = 0;
                if (!_atMarker && _position < _data.Length)
                {
                    value = _data[_position];
                    if (value == 0xFF)
                    {
                        var next = _position + 1 < _data.Length ? _data[_position + 1] : 0xD9;
                        if (next == 0x00)
                        {
                            _position += 2;
                        }
                        else
                        {
                            _atMarker = true;
                            value = 0;
                        }
                    }
                    else
                    {
                        _position++;
                    }
                }

                _buffer = (_buffer << 8) | (uint)value;
                _count += 8;
            }
        }
    }

    /// <summary>libjpeg's jdcolor.c fixed-point YCbCr to RGB tables (16 fractional bits).</summary>
    private static class ColorTables
    {
        public static readonly int[] CrToR = new int[256];
        public static readonly int[] CbToB = new int[256];
        public static readonly int[] CrToG = new int[256];
        public static readonly int[] CbToG = new int[256];

        static ColorTables()
        {
            const int half = 1 << 15;
            for (var i = 0; i < 256; i++)
            {
                var x = i - 128;
                CrToR[i] = (Fix(1.40200) * x + half) >> 16;
                CbToB[i] = (Fix(1.77200) * x + half) >> 16;
                CrToG[i] = -Fix(0.71414) * x;
                CbToG[i] = -Fix(0.34414) * x + half;
            }
        }

        private static int Fix(double value)
        {
            return (int)(value * 65536 + 0.5);
        }
    }
}

/// <summary>Zigzag scan position to natural (row-major) coefficient index, padded so corrupt runs stay in bounds.</summary>
internal static class JpegZigZag
{
    public static readonly int[] Natural =
    {
        0, 1, 8, 16, 9, 2, 3, 10,
        17, 24, 32, 25, 18, 11, 4, 5,
        12, 19, 26, 33, 40, 48, 41, 34,
        27, 20, 13, 6, 7, 14, 21, 28,
        35, 42, 49, 56, 57, 50, 43, 36,
        29, 22, 15, 23, 30, 37, 44, 51,
        58, 59, 52, 45, 38, 31, 39, 46,
        53, 60, 61, 54, 47, 55, 62, 63,
        63, 63, 63, 63, 63, 63, 63, 63,
        63, 63, 63, 63, 63, 63, 63, 63
    };
}

/// <summary>
/// libjpeg's accurate integer inverse DCT (jidctint.c, "ISLOW"): 13-bit fixed-point constants,
/// 2 extra bits of precision between the column and row passes, 64-bit intermediates (JLONG).
/// </summary>
internal static class JpegIdct
{
    private const int ConstBits = 13;
    private const int Pass1Bits = 2;
    private const long Fix0_298631336 = 2446;
    private const long Fix0_390180644 = 3196;
    private const long Fix0_541196100 = 4433;
    private const long Fix0_765366865 = 6270;
    private const long Fix0_899976223 = 7373;
    private const long Fix1_175875602 = 9633;
    private const long Fix1_501321110 = 12299;
    private const long Fix1_847759065 = 15137;
    private const long Fix1_961570560 = 16069;
    private const long Fix2_053119869 = 16819;
    private const long Fix2_562915447 = 20995;
    private const long Fix3_072711026 = 25172;

    public static void Transform(short[] coefficients, int offset, int[] quant, int[] workspace, byte[] output, int outputOffset, int stride)
    {
        // Pass 1: columns from the input, results scaled up by 2^Pass1Bits into the workspace.
        for (var column = 0; column < 8; column++)
        {
            var c = offset + column;
            if (coefficients[c + 8] == 0 && coefficients[c + 16] == 0 && coefficients[c + 24] == 0 && coefficients[c + 32] == 0
                && coefficients[c + 40] == 0 && coefficients[c + 48] == 0 && coefficients[c + 56] == 0)
            {
                var dc = (int)((long)coefficients[c] * quant[column] << Pass1Bits);
                for (var row = 0; row < 8; row++)
                {
                    workspace[row * 8 + column] = dc;
                }

                continue;
            }

            long z2 = coefficients[c + 16] * (long)quant[16 + column];
            long z3 = coefficients[c + 48] * (long)quant[48 + column];
            var z1 = (z2 + z3) * Fix0_541196100;
            var tmp2 = z1 + z3 * -Fix1_847759065;
            var tmp3 = z1 + z2 * Fix0_765366865;

            z2 = coefficients[c] * (long)quant[column];
            z3 = coefficients[c + 32] * (long)quant[32 + column];
            var tmp0 = (z2 + z3) << ConstBits;
            var tmp1 = (z2 - z3) << ConstBits;

            var tmp10 = tmp0 + tmp3;
            var tmp13 = tmp0 - tmp3;
            var tmp11 = tmp1 + tmp2;
            var tmp12 = tmp1 - tmp2;

            tmp0 = coefficients[c + 56] * (long)quant[56 + column];
            tmp1 = coefficients[c + 40] * (long)quant[40 + column];
            tmp2 = coefficients[c + 24] * (long)quant[24 + column];
            tmp3 = coefficients[c + 8] * (long)quant[8 + column];
            OddPart(ref tmp0, ref tmp1, ref tmp2, ref tmp3);

            const int shift = ConstBits - Pass1Bits;
            workspace[column] = (int)Descale(tmp10 + tmp3, shift);
            workspace[56 + column] = (int)Descale(tmp10 - tmp3, shift);
            workspace[8 + column] = (int)Descale(tmp11 + tmp2, shift);
            workspace[48 + column] = (int)Descale(tmp11 - tmp2, shift);
            workspace[16 + column] = (int)Descale(tmp12 + tmp1, shift);
            workspace[40 + column] = (int)Descale(tmp12 - tmp1, shift);
            workspace[24 + column] = (int)Descale(tmp13 + tmp0, shift);
            workspace[32 + column] = (int)Descale(tmp13 - tmp0, shift);
        }

        // Pass 2: rows from the workspace, descaled by 2^(ConstBits + Pass1Bits + 3), level-shifted by 128.
        for (var row = 0; row < 8; row++)
        {
            var w = row * 8;
            var o = outputOffset + row * stride;
            if (workspace[w + 1] == 0 && workspace[w + 2] == 0 && workspace[w + 3] == 0 && workspace[w + 4] == 0
                && workspace[w + 5] == 0 && workspace[w + 6] == 0 && workspace[w + 7] == 0)
            {
                var value = RangeLimit(Descale(workspace[w], Pass1Bits + 3));
                for (var i = 0; i < 8; i++)
                {
                    output[o + i] = value;
                }

                continue;
            }

            long z2 = workspace[w + 2];
            long z3 = workspace[w + 6];
            var z1 = (z2 + z3) * Fix0_541196100;
            var tmp2 = z1 + z3 * -Fix1_847759065;
            var tmp3 = z1 + z2 * Fix0_765366865;

            var tmp0 = ((long)workspace[w] + workspace[w + 4]) << ConstBits;
            var tmp1 = ((long)workspace[w] - workspace[w + 4]) << ConstBits;

            var tmp10 = tmp0 + tmp3;
            var tmp13 = tmp0 - tmp3;
            var tmp11 = tmp1 + tmp2;
            var tmp12 = tmp1 - tmp2;

            tmp0 = workspace[w + 7];
            tmp1 = workspace[w + 5];
            tmp2 = workspace[w + 3];
            tmp3 = workspace[w + 1];
            OddPart(ref tmp0, ref tmp1, ref tmp2, ref tmp3);

            const int shift = ConstBits + Pass1Bits + 3;
            output[o] = RangeLimit(Descale(tmp10 + tmp3, shift));
            output[o + 7] = RangeLimit(Descale(tmp10 - tmp3, shift));
            output[o + 1] = RangeLimit(Descale(tmp11 + tmp2, shift));
            output[o + 6] = RangeLimit(Descale(tmp11 - tmp2, shift));
            output[o + 2] = RangeLimit(Descale(tmp12 + tmp1, shift));
            output[o + 5] = RangeLimit(Descale(tmp12 - tmp1, shift));
            output[o + 3] = RangeLimit(Descale(tmp13 + tmp0, shift));
            output[o + 4] = RangeLimit(Descale(tmp13 - tmp0, shift));
        }
    }

    private static void OddPart(ref long tmp0, ref long tmp1, ref long tmp2, ref long tmp3)
    {
        var z1 = tmp0 + tmp3;
        var z2 = tmp1 + tmp2;
        var z3 = tmp0 + tmp2;
        var z4 = tmp1 + tmp3;
        var z5 = (z3 + z4) * Fix1_175875602;

        tmp0 *= Fix0_298631336;
        tmp1 *= Fix2_053119869;
        tmp2 *= Fix3_072711026;
        tmp3 *= Fix1_501321110;
        z1 *= -Fix0_899976223;
        z2 *= -Fix2_562915447;
        z3 = z3 * -Fix1_961570560 + z5;
        z4 = z4 * -Fix0_390180644 + z5;

        tmp0 += z1 + z3;
        tmp1 += z2 + z4;
        tmp2 += z2 + z3;
        tmp3 += z1 + z4;
    }

    private static long Descale(long value, int shift)
    {
        return (value + (1L << (shift - 1))) >> shift;
    }

    private static byte RangeLimit(long value)
    {
        value += 128;
        return (byte)(value < 0 ? 0 : value > 255 ? 255 : value);
    }
}
