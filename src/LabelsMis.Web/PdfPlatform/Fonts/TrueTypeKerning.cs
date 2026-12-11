using System.Buffers.Binary;
using System.Text;

namespace FrontEndSuite.PdfPlatform.Fonts;

/// <summary>
/// Pair kerning read from a TrueType/OpenType font: the GPOS 'kern' feature (pair adjustment
/// lookups, formats 1 and 2, directly or through extension lookups) when the font has one,
/// otherwise the legacy 'kern' table (format 0). Values are in font units and keyed by glyph id.
/// Only the horizontal advance of the first glyph is read, which is what Latin pair kerning uses.
/// </summary>
internal sealed class TrueTypeKerning
{
    private readonly List<List<IPairSubtable>> _lookups = new();
    private readonly Dictionary<uint, short> _kernTablePairs = new();
    private readonly Dictionary<uint, int> _cache = new();

    private TrueTypeKerning()
    {
    }

    public bool IsEmpty => _lookups.Count == 0 && _kernTablePairs.Count == 0;

    public static TrueTypeKerning Parse(byte[] fontBytes)
    {
        var kerning = new TrueTypeKerning();
        try
        {
            var font = fontBytes.AsSpan();
            var numTables = BinaryPrimitives.ReadUInt16BigEndian(font[4..]);
            int gpos = -1, kern = -1, kernLength = 0;
            for (var i = 0; i < numTables; i++)
            {
                var record = font[(12 + i * 16)..];
                var tag = Encoding.ASCII.GetString(record[..4]);
                var offset = (int)BinaryPrimitives.ReadUInt32BigEndian(record[8..]);
                if (tag == "GPOS")
                {
                    gpos = offset;
                }
                else if (tag == "kern")
                {
                    kern = offset;
                    kernLength = (int)BinaryPrimitives.ReadUInt32BigEndian(record[12..]);
                }
            }

            if (gpos >= 0)
            {
                kerning.ParseGpos(font, gpos);
            }

            if (kerning._lookups.Count == 0 && kern >= 0)
            {
                kerning.ParseKernTable(font, kern, kernLength);
            }
        }
        catch (Exception ex) when (ex is ArgumentOutOfRangeException or IndexOutOfRangeException or InvalidDataException)
        {
            // A damaged kerning table must not stop the font from setting text: fall back to none.
            kerning._lookups.Clear();
            kerning._kernTablePairs.Clear();
        }

        return kerning;
    }

    /// <summary>The adjustment to the first glyph's advance, in font units.</summary>
    public int GetAdjustment(int leftGlyph, int rightGlyph)
    {
        if (IsEmpty || leftGlyph <= 0 || rightGlyph <= 0)
        {
            return 0;
        }

        var key = ((uint)leftGlyph << 16) | (uint)rightGlyph;
        lock (_cache)
        {
            if (_cache.TryGetValue(key, out var cached))
            {
                return cached;
            }
        }

        var total = 0;
        if (_lookups.Count > 0)
        {
            foreach (var lookup in _lookups)
            {
                foreach (var subtable in lookup)
                {
                    if (subtable.TryGet(leftGlyph, rightGlyph, out var value))
                    {
                        total += value;
                        break; // the first subtable that covers the pair ends this lookup
                    }
                }
            }
        }
        else if (_kernTablePairs.TryGetValue(key, out var pairValue))
        {
            total = pairValue;
        }

        lock (_cache)
        {
            _cache[key] = total;
        }

        return total;
    }

    // ---- legacy 'kern' table ----

    private void ParseKernTable(ReadOnlySpan<byte> font, int offset, int length)
    {
        if (length < 4 || U16(font, offset) != 0)
        {
            return; // version 1 (Apple) tables are not read
        }

        var subtableCount = U16(font, offset + 2);
        var position = offset + 4;
        for (var i = 0; i < subtableCount && position + 6 <= offset + length; i++)
        {
            var subtableLength = U16(font, position + 2);
            var coverage = U16(font, position + 4);
            var format = coverage >> 8;
            var horizontal = (coverage & 0x1) != 0;
            var minimum = (coverage & 0x2) != 0;
            var crossStream = (coverage & 0x4) != 0;

            if (format == 0 && horizontal && !minimum && !crossStream)
            {
                var pairCount = U16(font, position + 6);
                var pairs = position + 14;
                for (var p = 0; p < pairCount; p++)
                {
                    var entry = pairs + p * 6;
                    var key = ((uint)U16(font, entry) << 16) | (uint)U16(font, entry + 2);
                    _kernTablePairs[key] = S16(font, entry + 4);
                }
            }

            if (subtableLength == 0)
            {
                break;
            }

            position += subtableLength;
        }
    }

    // ---- GPOS ----

    private void ParseGpos(ReadOnlySpan<byte> font, int gpos)
    {
        var featureList = gpos + U16(font, gpos + 6);
        var lookupList = gpos + U16(font, gpos + 8);

        // Every 'kern' feature, whichever script and language it hangs under: their lookups are
        // applied once each, in lookup-list order.
        var lookupIndices = new SortedSet<int>();
        var featureCount = U16(font, featureList);
        for (var i = 0; i < featureCount; i++)
        {
            var record = featureList + 2 + i * 6;
            if (Encoding.ASCII.GetString(font.Slice(record, 4)) != "kern")
            {
                continue;
            }

            var feature = featureList + U16(font, record + 4);
            var indexCount = U16(font, feature + 2);
            for (var k = 0; k < indexCount; k++)
            {
                lookupIndices.Add(U16(font, feature + 4 + k * 2));
            }
        }

        var lookupCount = U16(font, lookupList);
        foreach (var index in lookupIndices)
        {
            if (index >= lookupCount)
            {
                continue;
            }

            var lookup = lookupList + U16(font, lookupList + 2 + index * 2);
            var lookupType = U16(font, lookup);
            var subtableCount = U16(font, lookup + 4);
            var subtables = new List<IPairSubtable>();
            for (var s = 0; s < subtableCount; s++)
            {
                var subtable = lookup + U16(font, lookup + 6 + s * 2);
                var type = lookupType;
                if (type == 9)
                {
                    // Extension: the real subtable sits behind a 32-bit offset.
                    type = U16(font, subtable + 2);
                    subtable += (int)BinaryPrimitives.ReadUInt32BigEndian(font[(subtable + 4)..]);
                }

                if (type != 2)
                {
                    continue;
                }

                var parsed = ParsePairPos(font, subtable);
                if (parsed != null)
                {
                    subtables.Add(parsed);
                }
            }

            if (subtables.Count > 0)
            {
                _lookups.Add(subtables);
            }
        }
    }

    private static IPairSubtable? ParsePairPos(ReadOnlySpan<byte> font, int subtable)
    {
        var format = U16(font, subtable);
        var coverage = ParseCoverage(font, subtable + U16(font, subtable + 2));
        var valueFormat1 = U16(font, subtable + 4);
        var valueFormat2 = U16(font, subtable + 6);
        var size1 = ValueRecordSize(valueFormat1);
        var size2 = ValueRecordSize(valueFormat2);

        if (format == 1)
        {
            var pairs = new Dictionary<uint, short>();
            var pairSetCount = U16(font, subtable + 8);
            for (var i = 0; i < pairSetCount && i < coverage.Count; i++)
            {
                var first = coverage[i];
                var pairSet = subtable + U16(font, subtable + 10 + i * 2);
                var pairValueCount = U16(font, pairSet);
                var recordSize = 2 + size1 + size2;
                for (var p = 0; p < pairValueCount; p++)
                {
                    var record = pairSet + 2 + p * recordSize;
                    var second = U16(font, record);
                    var advance = ReadXAdvance(font, record + 2, valueFormat1);
                    pairs[((uint)first << 16) | (uint)second] = advance;
                }
            }

            return new GlyphPairs(new HashSet<int>(coverage), pairs);
        }

        if (format == 2)
        {
            var classDef1 = ParseClassDef(font, subtable + U16(font, subtable + 8));
            var classDef2 = ParseClassDef(font, subtable + U16(font, subtable + 10));
            var class1Count = U16(font, subtable + 12);
            var class2Count = U16(font, subtable + 14);
            var values = new short[class1Count * class2Count];
            var recordSize = size1 + size2;
            var any = false;
            for (var c1 = 0; c1 < class1Count; c1++)
            {
                for (var c2 = 0; c2 < class2Count; c2++)
                {
                    var record = subtable + 16 + (c1 * class2Count + c2) * recordSize;
                    var advance = ReadXAdvance(font, record, valueFormat1);
                    values[c1 * class2Count + c2] = advance;
                    any |= advance != 0;
                }
            }

            return any ? new ClassPairs(new HashSet<int>(coverage), classDef1, classDef2, class2Count, values) : null;
        }

        return null;
    }

    private static int ValueRecordSize(int valueFormat)
    {
        var size = 0;
        for (var bit = 0; bit < 8; bit++)
        {
            if ((valueFormat & (1 << bit)) != 0)
            {
                size += 2;
            }
        }

        return size;
    }

    private static short ReadXAdvance(ReadOnlySpan<byte> font, int record, int valueFormat)
    {
        if ((valueFormat & 0x0004) == 0)
        {
            return 0;
        }

        // XPlacement (0x1) and YPlacement (0x2) come before XAdvance when present.
        var offset = record;
        if ((valueFormat & 0x0001) != 0)
        {
            offset += 2;
        }

        if ((valueFormat & 0x0002) != 0)
        {
            offset += 2;
        }

        return S16(font, offset);
    }

    /// <summary>Covered glyph ids in coverage-index order.</summary>
    private static List<int> ParseCoverage(ReadOnlySpan<byte> font, int coverage)
    {
        var glyphs = new List<int>();
        var format = U16(font, coverage);
        var count = U16(font, coverage + 2);
        if (format == 1)
        {
            for (var i = 0; i < count; i++)
            {
                glyphs.Add(U16(font, coverage + 4 + i * 2));
            }
        }
        else if (format == 2)
        {
            for (var i = 0; i < count; i++)
            {
                var range = coverage + 4 + i * 6;
                var start = U16(font, range);
                var end = U16(font, range + 2);
                for (var glyph = start; glyph <= end; glyph++)
                {
                    glyphs.Add(glyph);
                }
            }
        }

        return glyphs;
    }

    private static Dictionary<int, int> ParseClassDef(ReadOnlySpan<byte> font, int classDef)
    {
        var classes = new Dictionary<int, int>();
        var format = U16(font, classDef);
        if (format == 1)
        {
            var startGlyph = U16(font, classDef + 2);
            var count = U16(font, classDef + 4);
            for (var i = 0; i < count; i++)
            {
                var value = U16(font, classDef + 6 + i * 2);
                if (value != 0)
                {
                    classes[startGlyph + i] = value;
                }
            }
        }
        else if (format == 2)
        {
            var count = U16(font, classDef + 2);
            for (var i = 0; i < count; i++)
            {
                var range = classDef + 4 + i * 6;
                var start = U16(font, range);
                var end = U16(font, range + 2);
                var value = U16(font, range + 4);
                if (value == 0)
                {
                    continue;
                }

                for (var glyph = start; glyph <= end; glyph++)
                {
                    classes[glyph] = value;
                }
            }
        }

        return classes;
    }

    private static int U16(ReadOnlySpan<byte> font, int offset) => BinaryPrimitives.ReadUInt16BigEndian(font[offset..]);

    private static short S16(ReadOnlySpan<byte> font, int offset) => BinaryPrimitives.ReadInt16BigEndian(font[offset..]);

    private interface IPairSubtable
    {
        /// <summary>True when this subtable covers the pair (it then ends its lookup, even with a zero value).</summary>
        bool TryGet(int left, int right, out int value);
    }

    private sealed class GlyphPairs : IPairSubtable
    {
        private readonly HashSet<int> _firstGlyphs;
        private readonly Dictionary<uint, short> _pairs;

        public GlyphPairs(HashSet<int> firstGlyphs, Dictionary<uint, short> pairs)
        {
            _firstGlyphs = firstGlyphs;
            _pairs = pairs;
        }

        public bool TryGet(int left, int right, out int value)
        {
            value = 0;
            if (!_firstGlyphs.Contains(left) || !_pairs.TryGetValue(((uint)left << 16) | (uint)right, out var found))
            {
                return false;
            }

            value = found;
            return true;
        }
    }

    private sealed class ClassPairs : IPairSubtable
    {
        private readonly HashSet<int> _firstGlyphs;
        private readonly Dictionary<int, int> _classDef1;
        private readonly Dictionary<int, int> _classDef2;
        private readonly int _class2Count;
        private readonly short[] _values;

        public ClassPairs(HashSet<int> firstGlyphs, Dictionary<int, int> classDef1, Dictionary<int, int> classDef2, int class2Count, short[] values)
        {
            _firstGlyphs = firstGlyphs;
            _classDef1 = classDef1;
            _classDef2 = classDef2;
            _class2Count = class2Count;
            _values = values;
        }

        public bool TryGet(int left, int right, out int value)
        {
            value = 0;
            if (!_firstGlyphs.Contains(left))
            {
                return false;
            }

            var class1 = _classDef1.TryGetValue(left, out var c1) ? c1 : 0;
            var class2 = _classDef2.TryGetValue(right, out var c2) ? c2 : 0;
            var index = class1 * _class2Count + class2;
            if (index >= 0 && index < _values.Length)
            {
                value = _values[index];
            }

            return true;
        }
    }
}
