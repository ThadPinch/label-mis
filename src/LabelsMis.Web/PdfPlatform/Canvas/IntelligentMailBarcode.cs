using System.Numerics;
using FrontEndSuite.PdfPlatform.Fonts;

namespace FrontEndSuite.PdfPlatform.Canvas;

/// <summary>
/// The USPS Intelligent Mail barcode (IMb, the 4-state customer barcode of USPS-B-3200): 65 bars
/// that carry a 20-digit tracking code and a routing code (ZIP) of 0, 5, 9 or 11 digits.
/// Encodes digits into bars, reads bars back into digits (checking the barcode's own 11-bit
/// check value), and draws the bars at the dimensions the specification fixes. An IMb is never
/// scaled: its bar width, pitch and heights have narrow tolerances.
/// </summary>
public sealed class IntelligentMailBarcode
{
    public const int BarCount = 65;

    // USPS-B-3200 nominal dimensions, in inches. Tolerances: 20 to 24 bars per inch, bar width
    // 0.015 to 0.025, full bar 0.125 to 0.165, tracker 0.039 to 0.057.
    public const float BarsPerInch = 22f;
    public const float BarWidthInches = 0.020f;
    public const float FullBarHeightInches = 0.145f;
    public const float TrackerHeightInches = 0.048f;

    /// <summary>Nothing else may print within this distance left and right of the bars.</summary>
    public const float ClearZoneSideInches = 0.125f;

    /// <summary>Nothing else may print within this distance above and below the bars.</summary>
    public const float ClearZoneAboveBelowInches = 0.028f;

    private const float PointsPerInch = 72f;

    // USPS-B-3200 Appendix D, Table IV: for each of the 10 characters (13 bits each), which of the
    // 130 bar halves each bit drives. Values 1 to 65 are the descender halves of bars 1 to 65,
    // 66 to 130 the ascender halves.
    private static readonly byte[] BarToCharacter =
    {
        67, 6, 78, 16, 86, 95, 34, 40, 45, 113, 117, 121, 62, 87, 18, 104, 41, 76, 57, 119,
        115, 72, 97, 2, 127, 26, 105, 35, 122, 52, 114, 7, 24, 82, 68, 63, 94, 44, 77, 112,
        70, 100, 39, 30, 107, 15, 125, 85, 10, 65, 54, 88, 20, 106, 46, 66, 8, 116, 29, 61,
        99, 80, 90, 37, 123, 51, 25, 84, 129, 56, 4, 109, 96, 28, 36, 47, 11, 71, 33, 102,
        21, 9, 17, 49, 124, 79, 64, 91, 42, 69, 53, 60, 14, 1, 27, 103, 126, 75, 89, 50,
        120, 19, 32, 110, 92, 111, 130, 59, 31, 12, 81, 43, 55, 5, 74, 22, 101, 128, 58, 118,
        48, 108, 38, 98, 93, 23, 83, 13, 73, 3
    };

    // Codeword to 13-bit character: codewords 0 to 1286 are the 5-of-13 patterns, 1287 to 1364 the 2-of-13.
    private static readonly ushort[] Characters = BuildCharacterTable();
    private static readonly Dictionary<ushort, int> Codewords = Characters
        .Select((character, codeword) => (character, codeword))
        .ToDictionary(pair => pair.character, pair => pair.codeword);

    private IntelligentMailBarcode(string bars, string trackingCode, string routingCode)
    {
        Bars = bars;
        TrackingCode = trackingCode;
        RoutingCode = routingCode;
    }

    /// <summary>The 65 bars, left to right: F full, A ascender, D descender, T tracker.</summary>
    public string Bars { get; }

    /// <summary>20 digits: barcode identifier, service type, Mailer ID, serial number.</summary>
    public string TrackingCode { get; }

    /// <summary>The delivery point ZIP: nothing, 5, 9 or 11 digits.</summary>
    public string RoutingCode { get; }

    public string BarcodeIdentifier => TrackingCode[..2];

    public string ServiceTypeIdentifier => TrackingCode[2..5];

    /// <summary>6 digits, or 9 when it starts with 9 (USPS assigns the 9-digit IDs from 900000000 up).</summary>
    public string MailerId => TrackingCode[5] == '9' ? TrackingCode[5..14] : TrackingCode[5..11];

    public string SerialNumber => TrackingCode[(5 + MailerId.Length)..];

    /// <summary>The digits as they are written under a barcode: 01 234 567094 987654321 01234 5678 91.</summary>
    public string HumanReadable
    {
        get
        {
            var parts = new List<string> { BarcodeIdentifier, ServiceTypeIdentifier, MailerId, SerialNumber };
            if (RoutingCode.Length >= 5)
            {
                parts.Add(RoutingCode[..5]);
            }

            if (RoutingCode.Length >= 9)
            {
                parts.Add(RoutingCode[5..9]);
            }

            if (RoutingCode.Length == 11)
            {
                parts.Add(RoutingCode[9..]);
            }

            return string.Join(' ', parts);
        }
    }

    /// <summary>Width of the 65 bars in points, first bar's left edge to last bar's right edge.</summary>
    public static float WidthPoints => ((BarCount - 1) / BarsPerInch + BarWidthInches) * PointsPerInch;

    /// <summary>Height of a full bar in points.</summary>
    public static float HeightPoints => FullBarHeightInches * PointsPerInch;

    public static float ClearZoneSidePoints => ClearZoneSideInches * PointsPerInch;

    public static float ClearZoneAboveBelowPoints => ClearZoneAboveBelowInches * PointsPerInch;

    /// <summary>
    /// Reads what a mailing list carries for a barcode: the digits (20, 25, 29 or 31 of them;
    /// spaces and hyphens between the parts are fine) or the 65 bar letters presort software
    /// writes for an IMb font. Answers false with a sentence an operator can act on.
    /// </summary>
    public static bool TryCreate(string? input, out IntelligentMailBarcode? barcode, out string? problem)
    {
        barcode = null;
        problem = null;
        if (string.IsNullOrWhiteSpace(input))
        {
            problem = "there is no value.";
            return false;
        }

        var compact = new string(input.Where(c => !char.IsWhiteSpace(c) && c != '-').ToArray());
        if (compact.Length == BarCount && compact.All(c => char.ToUpperInvariant(c) is 'A' or 'D' or 'F' or 'T'))
        {
            var bars = compact.ToUpperInvariant();
            if (!TryDecode(bars, out var tracking, out var routing))
            {
                problem = "the 65 bar letters do not make a valid barcode: its built-in check does not add up, so a letter is wrong or missing.";
                return false;
            }

            barcode = new IntelligentMailBarcode(bars, tracking, routing);
            return true;
        }

        if (compact.All(char.IsAsciiDigit))
        {
            if (compact.Length is not (20 or 25 or 29 or 31))
            {
                problem = $"it has {compact.Length} digits. An Intelligent Mail barcode is a 20-digit tracking code plus a ZIP Code of 0, 5, 9 or 11 digits: 20, 25, 29 or 31 digits in all. Check for leading zeros lost in a spreadsheet.";
                return false;
            }

            if (compact[1] > '4')
            {
                problem = $"its second digit is {compact[1]}. The second digit of the barcode identifier can only be 0 to 4.";
                return false;
            }

            barcode = new IntelligentMailBarcode(Encode(compact[..20], compact[20..]), compact[..20], compact[20..]);
            return true;
        }

        var looksRounded = input.Contains("E+", StringComparison.OrdinalIgnoreCase) && input.Any(char.IsAsciiDigit);
        problem = looksRounded
            ? $"\"{Shorten(input)}\" is a number a spreadsheet has rounded. Export the barcode column as text so all of its digits survive."
            : compact.All(c => char.ToUpperInvariant(c) is 'A' or 'D' or 'F' or 'T')
                ? $"it has {compact.Length} bar letters; an Intelligent Mail barcode has 65."
                : $"\"{Shorten(input)}\" is neither digits (20, 25, 29 or 31 of them) nor 65 bar letters (A, D, F, T).";
        return false;
    }

    /// <summary>The 65 bar letters for a 20-digit tracking code and a routing code of 0, 5, 9 or 11 digits.</summary>
    public static string Encode(string trackingCode, string routingCode)
    {
        if (trackingCode.Length != 20 || !trackingCode.All(char.IsAsciiDigit))
        {
            throw new ArgumentException("The tracking code must be 20 digits.", nameof(trackingCode));
        }

        if (trackingCode[1] > '4')
        {
            throw new ArgumentException("The second digit of the tracking code must be 0 to 4.", nameof(trackingCode));
        }

        if (routingCode.Length is not (0 or 5 or 9 or 11) || !routingCode.All(char.IsAsciiDigit))
        {
            throw new ArgumentException("The routing code must be 0, 5, 9 or 11 digits.", nameof(routingCode));
        }

        // Step 1: routing code and tracking code become one number of up to 102 bits.
        var value = routingCode.Length == 0 ? BigInteger.Zero : BigInteger.Parse(routingCode);
        value += routingCode.Length switch
        {
            5 => 1,
            9 => 100001,
            11 => 1000100001,
            _ => 0
        };
        value = value * 10 + (trackingCode[0] - '0');
        value = value * 5 + (trackingCode[1] - '0');
        foreach (var digit in trackingCode[2..])
        {
            value = value * 10 + (digit - '0');
        }

        // Step 2: the 11-bit frame check sequence over that number.
        var check = FrameCheckSequence(value);

        // Step 3: the number becomes 10 codewords, A to J.
        var codewords = new int[10];
        codewords[9] = (int)(value % 636);
        value /= 636;
        for (var i = 8; i >= 1; i--)
        {
            codewords[i] = (int)(value % 1365);
            value /= 1365;
        }

        codewords[0] = (int)value;

        // Step 4: J carries the orientation, A the eleventh check bit.
        codewords[9] *= 2;
        if ((check & 0x400) != 0)
        {
            codewords[0] += 659;
        }

        // Step 5: codewords become 13-bit characters; the other ten check bits invert them.
        var characters = new ushort[10];
        for (var i = 0; i < 10; i++)
        {
            characters[i] = Characters[codewords[i]];
            if ((check & (1 << i)) != 0)
            {
                characters[i] = (ushort)(~characters[i] & 0x1FFF);
            }
        }

        // Step 6: the 130 bits are spread over the 65 bars, a descender half and an ascender half each.
        var halves = new bool[130];
        for (var i = 0; i < 10; i++)
        {
            for (var bit = 0; bit < 13; bit++)
            {
                halves[BarToCharacter[13 * i + bit] - 1] = ((characters[i] >> bit) & 1) == 1;
            }
        }

        var bars = new char[BarCount];
        for (var i = 0; i < BarCount; i++)
        {
            var descender = halves[i];
            var ascender = halves[i + BarCount];
            bars[i] = ascender ? (descender ? 'F' : 'A') : (descender ? 'D' : 'T');
        }

        return new string(bars);
    }

    /// <summary>
    /// Reads 65 bar letters back into the digits they carry. Answers false when the letters are
    /// not a barcode this encoder could have produced: an unknown character pattern, or a frame
    /// check sequence that does not match the data.
    /// </summary>
    public static bool TryDecode(string bars, out string trackingCode, out string routingCode)
    {
        trackingCode = string.Empty;
        routingCode = string.Empty;
        if (bars.Length != BarCount)
        {
            return false;
        }

        var halves = new bool[130];
        for (var i = 0; i < BarCount; i++)
        {
            var bar = char.ToUpperInvariant(bars[i]);
            if (bar is not ('A' or 'D' or 'F' or 'T'))
            {
                return false;
            }

            halves[i] = bar is 'D' or 'F';
            halves[i + BarCount] = bar is 'A' or 'F';
        }

        var check = 0;
        var codewords = new int[10];
        for (var i = 0; i < 10; i++)
        {
            ushort character = 0;
            for (var bit = 0; bit < 13; bit++)
            {
                if (halves[BarToCharacter[13 * i + bit] - 1])
                {
                    character |= (ushort)(1 << bit);
                }
            }

            if (!Codewords.TryGetValue(character, out codewords[i]))
            {
                if (!Codewords.TryGetValue((ushort)(~character & 0x1FFF), out codewords[i]))
                {
                    return false;
                }

                check |= 1 << i;
            }
        }

        if (codewords[9] % 2 != 0 || codewords[9] / 2 >= 636)
        {
            return false;
        }

        codewords[9] /= 2;
        if (codewords[0] >= 659)
        {
            codewords[0] -= 659;
            check |= 0x400;
        }

        if (codewords[0] >= 659)
        {
            return false;
        }

        BigInteger value = codewords[0];
        for (var i = 1; i <= 8; i++)
        {
            value = value * 1365 + codewords[i];
        }

        value = value * 636 + codewords[9];
        if (FrameCheckSequence(value) != check)
        {
            return false;
        }

        var tracking = new char[20];
        for (var i = 19; i >= 2; i--)
        {
            tracking[i] = (char)('0' + (int)(value % 10));
            value /= 10;
        }

        tracking[1] = (char)('0' + (int)(value % 5));
        value /= 5;
        tracking[0] = (char)('0' + (int)(value % 10));
        value /= 10;

        if (value == 0)
        {
            routingCode = string.Empty;
        }
        else if (value <= 100000)
        {
            routingCode = ((long)(value - 1)).ToString("D5");
        }
        else if (value <= 1000100000)
        {
            routingCode = ((long)(value - 100001)).ToString("D9");
        }
        else if (value <= 101000100000)
        {
            routingCode = ((long)(value - 1000100001)).ToString("D11");
        }
        else
        {
            return false;
        }

        trackingCode = new string(tracking);
        return true;
    }

    /// <summary>
    /// Draws the bars in black at the specification's size. (<paramref name="left"/>,
    /// <paramref name="bottom"/>) is the lower left corner of the bars themselves: the clear zone
    /// around them is the caller's to keep.
    /// </summary>
    public void Draw(PdfCanvas canvas, float left, float bottom)
    {
        var pitch = PointsPerInch / BarsPerInch;
        var barWidth = BarWidthInches * PointsPerInch;
        var full = HeightPoints;
        var tracker = TrackerHeightInches * PointsPerInch;
        var trackerBottom = bottom + (full - tracker) / 2f;

        canvas.SaveState().SetFillCmyk(0, 0, 0, 1);
        for (var i = 0; i < BarCount; i++)
        {
            var x = left + i * pitch;
            var bar = Bars[i];
            var barBottom = bar is 'D' or 'F' ? bottom : trackerBottom;
            var barTop = bar is 'A' or 'F' ? bottom + full : trackerBottom + tracker;
            canvas.Rectangle(x, barBottom, barWidth, barTop - barBottom);
        }

        canvas.Fill().RestoreState();
    }

    /// <summary>Writes <see cref="HumanReadable"/> with its baseline at <paramref name="baseline"/>, starting at the bars' left edge.</summary>
    public void DrawHumanReadable(PdfCanvas canvas, float left, float baseline, float fontSize = 10f)
    {
        canvas.SaveState().SetFillCmyk(0, 0, 0, 1);
        canvas.ShowTextAligned(StandardFont.Helvetica, fontSize, HumanReadable, left, baseline, TextHorizontalAlignment.Left);
        canvas.RestoreState();
    }

    // USPS-B-3200 section 2.2.2: an 11-bit CRC, generator polynomial 0xF35, over the number as 13
    // bytes, skipping the two bits above the 102 that are used.
    private static int FrameCheckSequence(BigInteger value)
    {
        Span<byte> bytes = stackalloc byte[13];
        var remaining = value;
        for (var i = 12; i >= 0; i--)
        {
            bytes[i] = (byte)(remaining & 0xFF);
            remaining >>= 8;
        }

        const int generator = 0x0F35;
        var check = 0x07FF;
        var data = bytes[0] << 5;
        for (var bit = 2; bit < 8; bit++)
        {
            check = ((check ^ data) & 0x400) != 0 ? (check << 1) ^ generator : check << 1;
            check &= 0x7FF;
            data <<= 1;
        }

        for (var index = 1; index < 13; index++)
        {
            data = bytes[index] << 3;
            for (var bit = 0; bit < 8; bit++)
            {
                check = ((check ^ data) & 0x400) != 0 ? (check << 1) ^ generator : check << 1;
                check &= 0x7FF;
                data <<= 1;
            }
        }

        return check;
    }

    // USPS-B-3200 Appendix D, Tables I and II, built the way the specification builds them: every
    // 13-bit pattern with 5 bits set (then with 2), each paired with its mirror image; patterns
    // that are their own mirror fill the table from the end.
    private static ushort[] BuildCharacterTable()
    {
        var table = new ushort[1365];
        FillNOf13(table, 0, 5, 1287);
        FillNOf13(table, 1287, 2, 78);
        return table;
    }

    private static void FillNOf13(ushort[] table, int offset, int bitsSet, int length)
    {
        var lower = 0;
        var upper = length - 1;
        for (var pattern = 0; pattern < 8192; pattern++)
        {
            if (BitOperations.PopCount((uint)pattern) != bitsSet)
            {
                continue;
            }

            var mirror = 0;
            for (var bit = 0; bit < 13; bit++)
            {
                if ((pattern & (1 << bit)) != 0)
                {
                    mirror |= 1 << (12 - bit);
                }
            }

            if (mirror < pattern)
            {
                continue; // already placed as the mirror of an earlier pattern
            }

            if (mirror == pattern)
            {
                table[offset + upper--] = (ushort)pattern;
            }
            else
            {
                table[offset + lower++] = (ushort)pattern;
                table[offset + lower++] = (ushort)mirror;
            }
        }
    }

    private static string Shorten(string text)
    {
        var trimmed = text.Trim();
        return trimmed.Length <= 40 ? trimmed : trimmed[..40] + "\u2026";
    }
}
