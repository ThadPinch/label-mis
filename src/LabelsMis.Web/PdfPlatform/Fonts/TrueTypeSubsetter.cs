using System.Buffers.Binary;

namespace FrontEndSuite.PdfPlatform.Fonts;

/// <summary>
/// Cuts a TrueType font program down to the glyphs a document shows. Glyph ids are kept (the
/// outlines of every other glyph are emptied), so text already written with Identity-H codes
/// stays valid. Only the tables a PDF viewer needs for a CIDFontType2 program are kept:
/// glyf, loca, head, hhea, hmtx, maxp and the hinting tables cvt, fpgm and prep.
/// </summary>
internal static class TrueTypeSubsetter
{
    private static readonly string[] KeptTables = { "cvt ", "fpgm", "glyf", "head", "hhea", "hmtx", "loca", "maxp", "prep" };

    /// <summary>
    /// The subset font program, or null when the font cannot be subset (no glyf outlines, or a
    /// table that does not read as it should): the caller then embeds the whole font.
    /// </summary>
    /// <param name="glyphs">The glyph ids shown. Glyph 0 and the parts of composite glyphs are added.</param>
    public static byte[]? Subset(byte[] font, IEnumerable<int> glyphs)
    {
        try
        {
            return SubsetCore(font, glyphs);
        }
        catch (Exception exception) when (exception is ArgumentOutOfRangeException or IndexOutOfRangeException or InvalidDataException or OverflowException)
        {
            return null;
        }
    }

    private static byte[]? SubsetCore(byte[] font, IEnumerable<int> glyphs)
    {
        var span = font.AsSpan();
        var numTables = BinaryPrimitives.ReadUInt16BigEndian(span[4..]);
        var tables = new Dictionary<string, (int Offset, int Length)>(StringComparer.Ordinal);
        for (var i = 0; i < numTables; i++)
        {
            var record = span.Slice(12 + i * 16, 16);
            var tag = System.Text.Encoding.ASCII.GetString(record[..4]);
            var offset = checked((int)BinaryPrimitives.ReadUInt32BigEndian(record[8..]));
            var length = checked((int)BinaryPrimitives.ReadUInt32BigEndian(record[12..]));
            _ = span.Slice(offset, length); // throws when the table lies outside the file
            tables[tag] = (offset, length);
        }

        if (!tables.TryGetValue("glyf", out var glyf) || !tables.TryGetValue("loca", out var loca) ||
            !tables.TryGetValue("head", out var head) || !tables.TryGetValue("maxp", out var maxp) ||
            !tables.ContainsKey("hhea") || !tables.ContainsKey("hmtx") || head.Length < 54 || maxp.Length < 6)
        {
            return null;
        }

        var longOffsets = BinaryPrimitives.ReadInt16BigEndian(span[(head.Offset + 50)..]) != 0;
        var numGlyphs = BinaryPrimitives.ReadUInt16BigEndian(span[(maxp.Offset + 4)..]);
        if (loca.Length < (numGlyphs + 1) * (longOffsets ? 4 : 2))
        {
            return null;
        }

        var offsets = new int[numGlyphs + 1];
        for (var i = 0; i <= numGlyphs; i++)
        {
            offsets[i] = longOffsets
                ? checked((int)BinaryPrimitives.ReadUInt32BigEndian(span[(loca.Offset + i * 4)..]))
                : BinaryPrimitives.ReadUInt16BigEndian(span[(loca.Offset + i * 2)..]) * 2;
            if (offsets[i] > glyf.Length || (i > 0 && offsets[i] < offsets[i - 1]))
            {
                return null;
            }
        }

        // The glyphs shown, glyph 0, and every glyph a composite among them is built from.
        var keep = new bool[numGlyphs];
        var pending = new Stack<int>();
        pending.Push(0);
        foreach (var glyph in glyphs)
        {
            if (glyph > 0 && glyph < numGlyphs)
            {
                pending.Push(glyph);
            }
        }

        while (pending.Count > 0)
        {
            var glyph = pending.Pop();
            if (keep[glyph])
            {
                continue;
            }

            keep[glyph] = true;
            var start = glyf.Offset + offsets[glyph];
            var length = offsets[glyph + 1] - offsets[glyph];
            if (length < 10 || BinaryPrimitives.ReadInt16BigEndian(span[start..]) >= 0)
            {
                continue; // empty or a simple outline
            }

            var position = start + 10;
            var end = start + length;
            while (true)
            {
                if (position + 4 > end)
                {
                    return null;
                }

                var flags = BinaryPrimitives.ReadUInt16BigEndian(span[position..]);
                var component = BinaryPrimitives.ReadUInt16BigEndian(span[(position + 2)..]);
                if (component >= numGlyphs)
                {
                    return null;
                }

                pending.Push(component);
                position += 4 + ((flags & 0x0001) != 0 ? 4 : 2);       // ARG_1_AND_2_ARE_WORDS
                position += (flags & 0x0008) != 0 ? 2                   // WE_HAVE_A_SCALE
                    : (flags & 0x0040) != 0 ? 4                         // WE_HAVE_AN_X_AND_Y_SCALE
                    : (flags & 0x0080) != 0 ? 8 : 0;                    // WE_HAVE_A_TWO_BY_TWO
                if ((flags & 0x0020) == 0)                              // MORE_COMPONENTS
                {
                    break;
                }
            }
        }

        // glyf with only the kept outlines, and a loca that gives every other glyph no length.
        var newGlyf = new MemoryStream();
        var newLoca = new byte[(numGlyphs + 1) * (longOffsets ? 4 : 2)];
        for (var glyph = 0; glyph < numGlyphs; glyph++)
        {
            WriteOffset(newLoca, glyph, (int)newGlyf.Length, longOffsets);
            if (keep[glyph])
            {
                newGlyf.Write(span.Slice(glyf.Offset + offsets[glyph], offsets[glyph + 1] - offsets[glyph]));
                if (!longOffsets && newGlyf.Length % 2 != 0)
                {
                    newGlyf.WriteByte(0);
                }
            }
        }

        WriteOffset(newLoca, numGlyphs, (int)newGlyf.Length, longOffsets);
        if (!longOffsets && newGlyf.Length > 0x1FFFE)
        {
            return null;
        }

        var parts = new List<(string Tag, byte[] Data)>();
        foreach (var tag in KeptTables)
        {
            if (tag == "glyf")
            {
                parts.Add((tag, newGlyf.ToArray()));
            }
            else if (tag == "loca")
            {
                parts.Add((tag, newLoca));
            }
            else if (tables.TryGetValue(tag, out var table))
            {
                var data = span.Slice(table.Offset, table.Length).ToArray();
                if (tag == "head")
                {
                    data.AsSpan(8, 4).Clear(); // checkSumAdjustment, set once the file is put together
                }

                parts.Add((tag, data));
            }
        }

        return Assemble(parts);
    }

    private static void WriteOffset(byte[] loca, int index, int offset, bool longOffsets)
    {
        if (longOffsets)
        {
            BinaryPrimitives.WriteUInt32BigEndian(loca.AsSpan(index * 4), (uint)offset);
        }
        else
        {
            BinaryPrimitives.WriteUInt16BigEndian(loca.AsSpan(index * 2), (ushort)(offset / 2));
        }
    }

    private static byte[] Assemble(List<(string Tag, byte[] Data)> parts)
    {
        var count = parts.Count;
        var entrySelector = 0;
        while (1 << (entrySelector + 1) <= count)
        {
            entrySelector++;
        }

        var searchRange = (1 << entrySelector) * 16;
        var headerLength = 12 + count * 16;
        var total = headerLength + parts.Sum(part => (part.Data.Length + 3) & ~3);
        var file = new byte[total];
        var span = file.AsSpan();
        BinaryPrimitives.WriteUInt32BigEndian(span, 0x00010000);
        BinaryPrimitives.WriteUInt16BigEndian(span[4..], (ushort)count);
        BinaryPrimitives.WriteUInt16BigEndian(span[6..], (ushort)searchRange);
        BinaryPrimitives.WriteUInt16BigEndian(span[8..], (ushort)entrySelector);
        BinaryPrimitives.WriteUInt16BigEndian(span[10..], (ushort)(count * 16 - searchRange));

        var offset = headerLength;
        var headOffset = -1;
        for (var i = 0; i < count; i++)
        {
            var (tag, data) = parts[i];
            data.CopyTo(span[offset..]);
            var record = span.Slice(12 + i * 16, 16);
            System.Text.Encoding.ASCII.GetBytes(tag, record);
            BinaryPrimitives.WriteUInt32BigEndian(record[4..], Checksum(span.Slice(offset, (data.Length + 3) & ~3)));
            BinaryPrimitives.WriteUInt32BigEndian(record[8..], (uint)offset);
            BinaryPrimitives.WriteUInt32BigEndian(record[12..], (uint)data.Length);
            if (tag == "head")
            {
                headOffset = offset;
            }

            offset += (data.Length + 3) & ~3;
        }

        if (headOffset >= 0)
        {
            BinaryPrimitives.WriteUInt32BigEndian(span[(headOffset + 8)..], unchecked(0xB1B0AFBA - Checksum(span)));
        }

        return file;
    }

    private static uint Checksum(ReadOnlySpan<byte> data)
    {
        uint sum = 0;
        var whole = data.Length & ~3;
        for (var i = 0; i < whole; i += 4)
        {
            sum = unchecked(sum + BinaryPrimitives.ReadUInt32BigEndian(data[i..]));
        }

        if (whole < data.Length)
        {
            Span<byte> tail = stackalloc byte[4];
            data[whole..].CopyTo(tail);
            sum = unchecked(sum + BinaryPrimitives.ReadUInt32BigEndian(tail));
        }

        return sum;
    }
}
