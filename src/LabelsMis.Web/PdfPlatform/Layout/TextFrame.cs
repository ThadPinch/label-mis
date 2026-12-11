using System.Runtime.CompilerServices;
using System.Text;
using FrontEndSuite.PdfPlatform.Canvas;
using FrontEndSuite.PdfPlatform.Document;
using FrontEndSuite.PdfPlatform.Fonts;
using FrontEndSuite.PdfPlatform.Geometry;

namespace FrontEndSuite.PdfPlatform.Layout;

// A rich-text frame: paragraphs of styled runs set into a box. Unlike FlowParagraph (flowing
// documents, RGB, one leading rule) this is the print-typography engine: CMYK and spot color,
// kerning and tracking, justified lines, tab stops, fixed or proportional leading, vertical
// alignment, and a layout that can be measured before it is drawn (for copyfitting).
//
// With every option left at its default, a single-style frame breaks and places lines exactly
// like PdfCanvasTextExtensions.DrawWrappedText with leading 1.0.

public enum TextFrameAlignment
{
    Left,
    Center,
    Right,
    Justify
}

public enum TextFrameVerticalAlignment
{
    Top,
    Middle,
    Bottom
}

public enum TextTabAlignment
{
    Left,
    Center,
    Right,
    Decimal
}

public enum TextBaseline
{
    Normal,
    Superscript,
    Subscript
}

public enum TextLeadingKind
{
    /// <summary>The line's own box: tallest layout ascender to lowest layout descender.</summary>
    Auto,

    /// <summary>A percentage of the largest font size on the line (120 = 120%).</summary>
    PercentOfSize,

    /// <summary>A fixed baseline-to-baseline distance in points.</summary>
    Points
}

public readonly record struct TextLeading(TextLeadingKind Kind, float Value)
{
    public static TextLeading Auto => new(TextLeadingKind.Auto, 1f);

    public static TextLeading Percent(float percent) => new(TextLeadingKind.PercentOfSize, percent);

    public static TextLeading Points(float points) => new(TextLeadingKind.Points, points);
}

/// <summary>A process CMYK color (channels 0-1), or a spot color with a CMYK alternate and a tint.</summary>
public sealed record TextFrameColor(float C, float M, float Y, float K, string? SpotName = null, float Tint = 1f)
{
    public static readonly TextFrameColor Black = new(0f, 0f, 0f, 1f);
}

public sealed record TextRunStyle
{
    public required PdfFont Font { get; init; }

    public float Size { get; init; } = 12f;

    public TextFrameColor Color { get; init; } = TextFrameColor.Black;

    public bool Underline { get; init; }

    /// <summary>Extra space after every glyph, in thousandths of an em (negative tightens).</summary>
    public float Tracking { get; init; }

    /// <summary>Apply the font's pair kerning.</summary>
    public bool Kerning { get; init; }

    public TextBaseline Baseline { get; init; }

    /// <summary>Spaces inside this run are not places to break the line.</summary>
    public bool NoBreak { get; init; }
}

public sealed record TextTabStop(float Position, TextTabAlignment Alignment = TextTabAlignment.Left, string? Leader = null);

public enum TextRunKind
{
    Text,
    Tab,
    LineBreak
}

public sealed class TextRun
{
    private TextRun(TextRunKind kind, string text, TextRunStyle style)
    {
        Kind = kind;
        Text = text;
        Style = style;
    }

    public TextRunKind Kind { get; }

    public string Text { get; }

    public TextRunStyle Style { get; }

    /// <summary>Text in one style. Tab characters inside it act as tabs, line feeds as line breaks.</summary>
    public static TextRun Of(string text, TextRunStyle style) => new(TextRunKind.Text, text, style);

    public static TextRun Tab(TextRunStyle style) => new(TextRunKind.Tab, "\t", style);

    /// <summary>Ends the line without ending the paragraph.</summary>
    public static TextRun LineBreak(TextRunStyle style) => new(TextRunKind.LineBreak, "\n", style);
}

public sealed class TextParagraph
{
    public TextParagraph(TextRunStyle defaultStyle)
    {
        DefaultStyle = defaultStyle;
    }

    /// <summary>Gives an empty paragraph its line height, and the marker its style unless <see cref="MarkerStyle"/> is set.</summary>
    public TextRunStyle DefaultStyle { get; }

    public List<TextRun> Runs { get; } = new();

    public TextFrameAlignment Alignment { get; set; } = TextFrameAlignment.Left;

    public TextLeading Leading { get; set; } = TextLeading.Auto;

    public float SpaceBefore { get; set; }

    public float SpaceAfter { get; set; }

    public float IndentLeft { get; set; }

    public float IndentRight { get; set; }

    /// <summary>Added to <see cref="IndentLeft"/> on the first line only; negative makes a hanging indent.</summary>
    public float IndentFirstLine { get; set; }

    /// <summary>Explicit stops measured from the frame's left edge. Past the last one, stops repeat every <see cref="TextFrame.DefaultTabInterval"/>.</summary>
    public List<TextTabStop> TabStops { get; } = new();

    /// <summary>A bullet or number set to the left of the first line, <see cref="MarkerOffset"/> points left of the text.</summary>
    public string? Marker { get; set; }

    public float MarkerOffset { get; set; } = 18f;

    public TextRunStyle? MarkerStyle { get; set; }

    /// <summary>Flowing through several boxes: never split this paragraph between two of them.</summary>
    public bool KeepTogether { get; set; }

    /// <summary>Flowing through several boxes: never leave this paragraph (a heading) at the foot of a box with the next one starting the following box.</summary>
    public bool KeepWithNext { get; set; }

    public TextParagraph Add(string text, TextRunStyle? style = null)
    {
        Runs.Add(TextRun.Of(text, style ?? DefaultStyle));
        return this;
    }
}

public sealed class TextFrame
{
    public const float DefaultTabInterval = 36f;

    /// <summary>Superscript and subscript are set at this fraction of the run's size.</summary>
    public const float ShiftedSizeFactor = 0.583f;

    public List<TextParagraph> Paragraphs { get; } = new();

    /// <summary>When false every paragraph is set on one line, however wide.</summary>
    public bool Wrap { get; set; } = true;

    /// <summary>Also allow a line to end after a hyphen or dash inside a word.</summary>
    public bool BreakAfterHyphens { get; set; }

    /// <summary>Multiplies every font size, fixed leading and paragraph space (copyfitting).</summary>
    public float Scale { get; set; } = 1f;

    /// <summary>Added to every run's tracking, in thousandths of an em (copyfitting).</summary>
    public float TrackingAdjust { get; set; }

    /// <summary>Multiplies every line's leading (copyfitting).</summary>
    public float LeadingScale { get; set; } = 1f;

    public TextFrameLayout Layout(float width) => TextFrameLayouter.Layout(this, Math.Max(1f, width));

    /// <summary>
    /// Sets the text through a chain of boxes: what does not fit one box continues at the top of
    /// the next, re-broken to that box's width. Whatever is left after the last box stays in the
    /// last box's layout, past its height, for the caller to cut or report.
    /// </summary>
    /// <param name="boxes">Width and height of each box, in reading order.</param>
    /// <param name="keepLines">
    /// The fewest lines of a paragraph that may stand alone at the foot of a box or at the head
    /// of the next (2 keeps single lines from being stranded). 1 breaks anywhere.
    /// </param>
    public TextFlowLayout LayoutFlow(IReadOnlyList<(float Width, float Height)> boxes, int keepLines = 1) =>
        TextFrameLayouter.LayoutFlow(this, boxes, Math.Max(1, keepLines));
}

/// <summary>Text set through a chain of boxes: one layout per box, each measured from its own top.</summary>
public sealed class TextFlowLayout
{
    internal TextFlowLayout(IReadOnlyList<TextFrameLayout> boxes)
    {
        Boxes = boxes;
    }

    /// <summary>One per box given, in order. A box the text never reached has no lines.</summary>
    public IReadOnlyList<TextFrameLayout> Boxes { get; }

    public bool HasSplitWord => Boxes.Any(box => box.HasSplitWord);

    public int LineCount => Boxes.Sum(box => box.Lines.Count);

    /// <summary>The last box that holds any lines (the first box when there is no text at all).</summary>
    public int LastBoxUsed
    {
        get
        {
            for (var i = Boxes.Count - 1; i > 0; i--)
            {
                if (Boxes[i].Lines.Count > 0)
                {
                    return i;
                }
            }

            return 0;
        }
    }
}

/// <summary>One drawn stretch of text in a single style, positioned on its line.</summary>
public sealed class TextFramePiece
{
    internal TextFramePiece(string text, TextRunStyle style, TextFramePieceKind kind)
    {
        Text = text;
        Style = style;
        Kind = kind;
    }

    public string Text { get; internal set; }

    public TextRunStyle Style { get; }

    public TextFramePieceKind Kind { get; }

    /// <summary>Advance width in points (for a tab: the gap it opens).</summary>
    public float Width { get; internal set; }

    /// <summary>Left edge measured from the frame's left edge.</summary>
    public float X { get; internal set; }

    internal long Units { get; set; }

    internal TextTabStop? Stop { get; set; }
}

public enum TextFramePieceKind
{
    Word,
    Space,
    Tab,
    Marker
}

public sealed class TextFrameLine
{
    internal TextFrameLine(TextParagraph paragraph, int paragraphIndex, bool firstOfParagraph)
    {
        Paragraph = paragraph;
        ParagraphIndex = paragraphIndex;
        IsFirstOfParagraph = firstOfParagraph;
    }

    public TextParagraph Paragraph { get; }

    public int ParagraphIndex { get; }

    public bool IsFirstOfParagraph { get; }

    // Where in the paragraph's atoms this line starts (and how far into a word broken across
    // lines): a later box of a flow resumes from here.
    internal int StartAtom { get; set; }

    internal int StartChar { get; set; }

    /// <summary>True for the paragraph's last line and for a line ended by a forced break: such lines are never justified.</summary>
    public bool EndsWithBreak { get; internal set; }

    public List<TextFramePiece> Pieces { get; } = new();

    public float Ascent { get; internal set; }

    /// <summary>Negative: how far the line reaches below its baseline.</summary>
    public float Descent { get; internal set; }

    public float Leading { get; internal set; }

    /// <summary>Width of the set text, without the alignment offset.</summary>
    public float ContentWidth { get; internal set; }

    /// <summary>Room the text had: frame width less the paragraph's indents.</summary>
    public float AvailableWidth { get; internal set; }

    /// <summary>Where the text box starts, from the frame's left edge (the indents).</summary>
    public float StartX { get; internal set; }

    /// <summary>Baseline, measured down from the top of the frame.</summary>
    public float BaselineOffset { get; internal set; }

    /// <summary>Extra advance given to each space on a justified line.</summary>
    public float JustifySpaceExtra { get; internal set; }

    public string Text => string.Concat(Pieces.Where(p => p.Kind is TextFramePieceKind.Word or TextFramePieceKind.Space).Select(p => p.Text));
}

public sealed class TextFrameLayout
{
    private const float Tolerance = 0.01f;

    private static readonly ConditionalWeakTable<PdfDocument, Dictionary<string, PdfSeparationColor>> SpotColors = new();

    private readonly TextFrame _frame;

    internal TextFrameLayout(TextFrame frame, float width, List<TextFrameLine> lines, bool hasSplitWord)
    {
        _frame = frame;
        Width = width;
        Lines = lines;
        HasSplitWord = hasSplitWord;
    }

    public float Width { get; }

    public IReadOnlyList<TextFrameLine> Lines { get; }

    /// <summary>True when a word was wider than the frame and had to be broken mid-word.</summary>
    public bool HasSplitWord { get; }

    /// <summary>Top of the frame to the bottom of the last line.</summary>
    public float Height => HeightOf(Lines.Count);

    /// <summary>Top of the frame to the bottom of line <paramref name="lineCount"/> (1-based count).</summary>
    public float HeightOf(int lineCount)
    {
        if (lineCount <= 0 || Lines.Count == 0)
        {
            return 0f;
        }

        var last = Lines[Math.Min(lineCount, Lines.Count) - 1];
        return last.BaselineOffset - last.Descent;
    }

    /// <summary>How many lines, from the first, sit fully inside a frame this tall.</summary>
    public int CountLinesThatFit(float height)
    {
        var count = 0;
        while (count < Lines.Count && Lines[count].BaselineOffset - Lines[count].Descent <= height + Tolerance)
        {
            count++;
        }

        return count;
    }

    /// <summary>The widest line's set width.</summary>
    public float MaxContentWidth => Lines.Count == 0 ? 0f : Lines.Max(line => line.ContentWidth);

    /// <summary>
    /// Shortens a line from its end until it fits <paramref name="maxWidth"/> with
    /// <paramref name="suffix"/> (an ellipsis, or empty) appended, and returns how many of the
    /// line's characters are left. The line keeps its alignment.
    /// </summary>
    public int TruncateLine(int lineIndex, float maxWidth, string suffix)
    {
        var line = Lines[lineIndex];
        var removable = line.Pieces.Where(p => p.Kind is TextFramePieceKind.Word or TextFramePieceKind.Space).ToList();
        TextFramePiece? suffixPiece = null;

        void Remeasure()
        {
            foreach (var piece in line.Pieces)
            {
                if (piece.Kind is TextFramePieceKind.Word or TextFramePieceKind.Space)
                {
                    TextFrameLayouter.Measure(_frame, piece);
                }
            }

            TextFrameLayouter.PlacePieces(_frame, line);
        }

        bool Fits() => line.ContentWidth <= maxWidth + Tolerance;

        if (suffix.Length > 0)
        {
            var styleSource = removable.LastOrDefault(p => p.Kind == TextFramePieceKind.Word) ?? removable.LastOrDefault();
            suffixPiece = new TextFramePiece(suffix, styleSource?.Style ?? line.Paragraph.DefaultStyle, TextFramePieceKind.Word);
            line.Pieces.Add(suffixPiece);
        }

        Remeasure();
        while (!Fits() && removable.Count > 0)
        {
            var last = removable[^1];
            var cut = last.Text.Length - 1;
            if (cut > 0 && char.IsLowSurrogate(last.Text[cut]) && char.IsHighSurrogate(last.Text[cut - 1]))
            {
                cut--; // never leave half a surrogate pair
            }

            if (cut <= 0)
            {
                line.Pieces.Remove(last);
                removable.RemoveAt(removable.Count - 1);
            }
            else
            {
                last.Text = last.Text[..cut];
            }

            // An ellipsis follows the last letter, not a space.
            while (suffixPiece != null && removable.Count > 0 && removable[^1].Kind == TextFramePieceKind.Space)
            {
                line.Pieces.Remove(removable[^1]);
                removable.RemoveAt(removable.Count - 1);
            }

            Remeasure();
        }

        line.JustifySpaceExtra = 0f;
        return removable.Sum(p => p.Text.Length);
    }

    /// <summary>
    /// Draws the first <paramref name="lineCount"/> lines (all of them when null) into
    /// <paramref name="rect"/>. Lines are placed from the top of the box, or centred or
    /// bottomed as a block per <paramref name="verticalAlignment"/>.
    /// </summary>
    public void Draw(PdfCanvas canvas, PdfRect rect, TextFrameVerticalAlignment verticalAlignment = TextFrameVerticalAlignment.Top, int? lineCount = null)
    {
        var count = Math.Min(lineCount ?? Lines.Count, Lines.Count);
        if (count <= 0)
        {
            return;
        }

        var blockHeight = HeightOf(count);
        var top = verticalAlignment switch
        {
            TextFrameVerticalAlignment.Middle => rect.Top - (rect.Height - blockHeight) / 2f,
            TextFrameVerticalAlignment.Bottom => rect.Top - (rect.Height - blockHeight),
            _ => rect.Top
        };

        var underlines = new List<(float X, float Y, float Width, float Thickness, TextFrameColor Color)>();
        PdfFont? font = null;
        var fontSize = -1f;
        TextFrameColor? color = null;
        var characterSpacing = 0f;
        var parts = new List<(string Text, double AdvanceAfter)>();

        canvas.SaveState();
        canvas.BeginText();
        for (var i = 0; i < count; i++)
        {
            var line = Lines[i];
            var baseline = top - line.BaselineOffset;
            var runStart = 0;
            while (runStart < line.Pieces.Count)
            {
                var first = line.Pieces[runStart];
                if (first.Kind == TextFramePieceKind.Tab && first.Stop?.Leader is not { Length: > 0 })
                {
                    runStart++;
                    continue;
                }

                // Consecutive pieces in one style, with no tab between them, are shown together.
                var runEnd = runStart + 1;
                if (first.Kind is TextFramePieceKind.Word or TextFramePieceKind.Space)
                {
                    while (runEnd < line.Pieces.Count &&
                           line.Pieces[runEnd].Kind is TextFramePieceKind.Word or TextFramePieceKind.Space &&
                           line.Pieces[runEnd].Style == first.Style)
                    {
                        runEnd++;
                    }
                }

                var style = first.Style;
                var size = TextFrameLayouter.EffectiveSize(_frame, style);
                var tracking = TextFrameLayouter.TrackingPoints(_frame, style, size);
                var rise = TextFrameLayouter.Rise(_frame, style);

                if (color != style.Color)
                {
                    SetFill(canvas, style.Color);
                    color = style.Color;
                }

                if (!ReferenceEquals(font, style.Font) || fontSize != size)
                {
                    canvas.SetFontAndSize(style.Font, size);
                    font = style.Font;
                    fontSize = size;
                }

                if (characterSpacing != tracking)
                {
                    canvas.SetCharacterSpacing(tracking);
                    characterSpacing = tracking;
                }

                parts.Clear();
                var x = rect.X + first.X;
                if (first.Kind == TextFramePieceKind.Tab)
                {
                    var leader = BuildLeader(style, size, tracking, first.Stop!.Leader!, first.Width, out var leaderWidth);
                    if (leader.Length == 0)
                    {
                        runStart = runEnd;
                        continue;
                    }

                    x += first.Width - leaderWidth;
                    parts.Add((leader, 0));
                }
                else
                {
                    BuildParts(line, runStart, runEnd, style, size, parts);
                }

                canvas.SetTextMatrix(1, 0, 0, 1, x, baseline + rise);
                if (parts.Count == 1 && parts[0].AdvanceAfter == 0)
                {
                    canvas.ShowText(parts[0].Text);
                }
                else
                {
                    canvas.ShowTextAdjusted(parts, size);
                }

                if (style.Underline && first.Kind != TextFramePieceKind.Tab)
                {
                    var last = line.Pieces[runEnd - 1];
                    var baseSize = style.Size * _frame.Scale;
                    underlines.Add((
                        rect.X + first.X,
                        baseline + style.Font.UnderlinePosition * baseSize / 1000f,
                        last.X + last.Width - first.X,
                        Math.Max(0.25f, style.Font.UnderlineThickness * baseSize / 1000f),
                        style.Color));
                }

                runStart = runEnd;
            }
        }

        canvas.EndText();

        foreach (var underline in underlines)
        {
            if (color != underline.Color)
            {
                SetFill(canvas, underline.Color);
                color = underline.Color;
            }

            canvas.Rectangle(underline.X, underline.Y - underline.Thickness / 2f, underline.Width, underline.Thickness).Fill();
        }

        canvas.RestoreState();
    }

    private void BuildParts(TextFrameLine line, int start, int end, TextRunStyle style, float size, List<(string Text, double AdvanceAfter)> parts)
    {
        var kerning = style.Kerning && style.Font.HasKerning;
        var justify = line.JustifySpaceExtra;
        if (!kerning && justify == 0f)
        {
            var whole = new StringBuilder();
            for (var p = start; p < end; p++)
            {
                whole.Append(line.Pieces[p].Text);
            }

            parts.Add((whole.ToString(), 0));
            return;
        }

        var current = new StringBuilder();
        var previous = '\0';
        var hasPrevious = false;
        for (var p = start; p < end; p++)
        {
            var piece = line.Pieces[p];
            foreach (var c in piece.Text)
            {
                if (hasPrevious && kerning)
                {
                    var pair = style.Font.GetKerning(previous, c);
                    if (pair != 0)
                    {
                        parts.Add((current.ToString(), pair * size / 1000.0));
                        current.Clear();
                    }
                }

                current.Append(c);
                previous = c;
                hasPrevious = true;
            }

            if (piece.Kind == TextFramePieceKind.Space && justify != 0f)
            {
                parts.Add((current.ToString(), justify * piece.Text.Length));
                current.Clear();
            }
        }

        if (current.Length > 0)
        {
            parts.Add((current.ToString(), 0));
        }
    }

    private string BuildLeader(TextRunStyle style, float size, float tracking, string leader, float gap, out float leaderWidth)
    {
        const float padding = 1.5f;
        var unit = style.Font.GetWidth(leader, size) + tracking * leader.Length;
        leaderWidth = 0f;
        if (unit <= 0f)
        {
            return string.Empty;
        }

        var repeats = (int)Math.Floor((gap - 2 * padding) / unit);
        if (repeats <= 0)
        {
            return string.Empty;
        }

        leaderWidth = repeats * unit + padding;
        return string.Concat(Enumerable.Repeat(leader, repeats));
    }

    private static void SetFill(PdfCanvas canvas, TextFrameColor color)
    {
        if (string.IsNullOrWhiteSpace(color.SpotName))
        {
            canvas.SetFillCmyk(color.C, color.M, color.Y, color.K);
            return;
        }

        var perDocument = SpotColors.GetOrCreateValue(canvas.Document);
        var key = FormattableString.Invariant($"{color.SpotName}|{color.C:0.####}|{color.M:0.####}|{color.Y:0.####}|{color.K:0.####}");
        if (!perDocument.TryGetValue(key, out var separation))
        {
            separation = PdfSeparationColor.Create(canvas.Document, color.SpotName!, color.C, color.M, color.Y, color.K);
            perDocument[key] = separation;
        }

        canvas.SetFillSeparation(separation, Math.Clamp(color.Tint, 0f, 1f));
    }
}

internal static class TextFrameLayouter
{
    private const float SuperscriptRise = 0.33f;
    private const float SubscriptRise = -0.15f;

    public static float EffectiveSize(TextFrame frame, TextRunStyle style)
    {
        var size = style.Size * frame.Scale;
        return style.Baseline == TextBaseline.Normal ? size : size * TextFrame.ShiftedSizeFactor;
    }

    public static float TrackingPoints(TextFrame frame, TextRunStyle style, float effectiveSize) =>
        (style.Tracking + frame.TrackingAdjust) * effectiveSize / 1000f;

    public static float Rise(TextFrame frame, TextRunStyle style) => style.Baseline switch
    {
        TextBaseline.Superscript => SuperscriptRise * style.Size * frame.Scale,
        TextBaseline.Subscript => SubscriptRise * style.Size * frame.Scale,
        _ => 0f
    };

    /// <summary>Glyph advances plus pair kerning for the text, in 1000-unit em space.</summary>
    private static long UnitsOf(TextRunStyle style, string text)
    {
        if (text.Length == 0)
        {
            return 0;
        }

        var units = (long)MathF.Round(style.Font.GetWidth(text, 1000f));
        if (style.Kerning && style.Font.HasKerning)
        {
            for (var i = 0; i + 1 < text.Length; i++)
            {
                units += style.Font.GetKerning(text[i], text[i + 1]);
            }
        }

        return units;
    }

    public static void Measure(TextFrame frame, TextFramePiece piece)
    {
        piece.Units = UnitsOf(piece.Style, piece.Text);
        var size = EffectiveSize(frame, piece.Style);
        piece.Width = piece.Units * size / 1000f + TrackingPoints(frame, piece.Style, size) * piece.Text.Length;
    }

    private static TextFramePiece NewPiece(TextFrame frame, string text, TextRunStyle style, TextFramePieceKind kind)
    {
        var piece = new TextFramePiece(text, style, kind);
        Measure(frame, piece);
        return piece;
    }

    // ---- atoms: the units the line breaker moves around ----

    private enum AtomKind
    {
        Word,
        Space,
        Tab,
        Break
    }

    private sealed class Atom
    {
        public AtomKind Kind;
        public List<(string Text, TextRunStyle Style)> Fragments = new();

        /// <summary>For a word: a line may end between the previous atom and this one although no space separates them (after a hyphen).</summary>
        public bool BreakBefore;
    }

    private static bool IsBreakingDash(char c) => c is '-' or '\u2010' or '\u2013' or '\u2014';

    private static List<Atom> Tokenize(TextFrame frame, TextParagraph paragraph)
    {
        var atoms = new List<Atom>();
        Atom? word = null;

        void AddToWord(string text, TextRunStyle style, bool breakBefore = false)
        {
            if (word == null || breakBefore)
            {
                word = new Atom { Kind = AtomKind.Word, BreakBefore = breakBefore };
                atoms.Add(word);
            }

            if (word.Fragments.Count > 0 && word.Fragments[^1].Style == style)
            {
                word.Fragments[^1] = (word.Fragments[^1].Text + text, style);
            }
            else
            {
                word.Fragments.Add((text, style));
            }
        }

        void AddSingle(AtomKind kind, string text, TextRunStyle style)
        {
            word = null;
            var atom = new Atom { Kind = kind };
            atom.Fragments.Add((text, style));
            atoms.Add(atom);
        }

        foreach (var run in paragraph.Runs)
        {
            if (run.Kind == TextRunKind.Tab)
            {
                AddSingle(AtomKind.Tab, "\t", run.Style);
                continue;
            }

            if (run.Kind == TextRunKind.LineBreak)
            {
                AddSingle(AtomKind.Break, "\n", run.Style);
                continue;
            }

            var text = run.Text.Replace("\r\n", "\n").Replace('\r', '\n');
            var start = 0;
            for (var i = 0; i < text.Length; i++)
            {
                var c = text[i];
                var isSpace = c == ' ' && !run.Style.NoBreak;
                var isTab = c == '\t';
                var isBreak = c == '\n';
                var afterDash = frame.BreakAfterHyphens && !run.Style.NoBreak && i > start && IsBreakingDash(text[i - 1]) && char.IsLetterOrDigit(c);

                if (!isSpace && !isTab && !isBreak && !afterDash)
                {
                    continue;
                }

                if (i > start)
                {
                    AddToWord(text[start..i], run.Style);
                }

                if (afterDash)
                {
                    // The rest of the word starts a new atom the line may break before.
                    word = null;
                    AddToWord(string.Empty, run.Style, breakBefore: true);
                    start = i;
                    continue;
                }

                if (isSpace)
                {
                    AddSingle(AtomKind.Space, " ", run.Style);
                }
                else if (isTab)
                {
                    AddSingle(AtomKind.Tab, "\t", run.Style);
                }
                else
                {
                    AddSingle(AtomKind.Break, "\n", run.Style);
                }

                start = i + 1;
            }

            if (start < text.Length)
            {
                AddToWord(text[start..], run.Style);
            }
        }

        // An empty fragment can be left by a dash split at the end of the text.
        foreach (var atom in atoms)
        {
            atom.Fragments.RemoveAll(f => f.Text.Length == 0 && atom.Kind == AtomKind.Word);
        }

        atoms.RemoveAll(a => a.Kind == AtomKind.Word && a.Fragments.Count == 0);
        return atoms;
    }

    // ---- layout ----

    /// <summary>
    /// Sets everything from a position on: paragraph <paramref name="startParagraph"/>, its atom
    /// <paramref name="startAtom"/>, <paramref name="startChar"/> characters into that atom (a
    /// word broken across lines). The start of the text is 0, 0, 0. A paragraph taken up part-way
    /// has no first-line indent and no marker.
    /// </summary>
    public static TextFrameLayout Layout(TextFrame frame, float width, int startParagraph = 0, int startAtom = 0, int startChar = 0)
    {
        var lines = new List<TextFrameLine>();
        var hasSplitWord = false;

        for (var p = startParagraph; p < frame.Paragraphs.Count; p++)
        {
            var paragraph = frame.Paragraphs[p];
            var atoms = Tokenize(frame, paragraph);
            var firstAtom = p == startParagraph ? Math.Min(startAtom, atoms.Count) : 0;
            var firstChar = p == startParagraph ? startChar : 0;
            var continued = firstAtom > 0 || firstChar > 0;
            if (firstChar > 0 && firstAtom < atoms.Count)
            {
                atoms[firstAtom] = TrimStart(atoms[firstAtom], firstChar);
            }

            var paragraphLines = new List<TextFrameLine>();
            var nextStart = (Atom: firstAtom, Char: firstChar);
            TextFrameLine line = NewLine();
            var pendingSpaces = new List<TextFramePiece>();

            TextFrameLine NewLine()
            {
                var created = new TextFrameLine(paragraph, p, paragraphLines.Count == 0 && !continued)
                {
                    StartAtom = nextStart.Atom,
                    StartChar = nextStart.Char
                };
                var indent = paragraph.IndentLeft + (created.IsFirstOfParagraph ? paragraph.IndentFirstLine : 0f);
                created.StartX = Math.Max(0f, indent);
                created.AvailableWidth = Math.Max(1f, width - created.StartX - paragraph.IndentRight);
                return created;
            }

            // nextAtom / nextChar: where the line that follows starts.
            void Commit(bool endsWithBreak, int nextAtom, int nextChar = 0)
            {
                pendingSpaces.Clear();
                line.EndsWithBreak = endsWithBreak;
                paragraphLines.Add(line);
                nextStart = (nextAtom, nextChar);
                line = NewLine();
            }

            float WidthWith(IReadOnlyList<TextFramePiece> extra)
            {
                var all = new List<TextFramePiece>(line.Pieces.Count + pendingSpaces.Count + extra.Count);
                all.AddRange(line.Pieces);
                all.AddRange(pendingSpaces);
                all.AddRange(extra);
                return ContentWidth(frame, all, line.StartX);
            }

            for (var atomIndex = firstAtom; atomIndex < atoms.Count; atomIndex++)
            {
                var atom = atoms[atomIndex];
                switch (atom.Kind)
                {
                    case AtomKind.Break:
                        Commit(endsWithBreak: true, atomIndex + 1);
                        continue;

                    case AtomKind.Space:
                        // A wrapped line never starts with the space it broke at.
                        if (line.Pieces.Count > 0 || pendingSpaces.Count > 0)
                        {
                            pendingSpaces.Add(NewPiece(frame, " ", atom.Fragments[0].Style, TextFramePieceKind.Space));
                        }

                        continue;

                    case AtomKind.Tab:
                    {
                        line.Pieces.AddRange(pendingSpaces);
                        pendingSpaces.Clear();
                        var tab = new TextFramePiece("\t", atom.Fragments[0].Style, TextFramePieceKind.Tab);
                        var origin = line.StartX + ContentWidth(frame, line.Pieces, line.StartX);
                        var stop = NextStop(paragraph, origin);
                        if (frame.Wrap && line.Pieces.Count > 0 && stop.Position > line.StartX + line.AvailableWidth)
                        {
                            Commit(endsWithBreak: false, atomIndex);
                            origin = line.StartX;
                            stop = NextStop(paragraph, origin);
                        }

                        tab.Stop = stop;
                        line.Pieces.Add(tab);
                        continue;
                    }
                }

                var wordPieces = atom.Fragments.Select(f => NewPiece(frame, f.Text, f.Style, TextFramePieceKind.Word)).ToList();
                var lineIsEmpty = line.Pieces.Count == 0;
                var breakAllowed = pendingSpaces.Count > 0 || atom.BreakBefore || (line.Pieces.Count > 0 && line.Pieces[^1].Kind == TextFramePieceKind.Tab);

                if (!frame.Wrap || WidthWith(wordPieces) <= line.AvailableWidth || (!lineIsEmpty && !breakAllowed))
                {
                    line.Pieces.AddRange(pendingSpaces);
                    pendingSpaces.Clear();
                    line.Pieces.AddRange(wordPieces);
                    continue;
                }

                if (!lineIsEmpty)
                {
                    Commit(endsWithBreak: false, atomIndex);
                }

                if (ContentWidth(frame, wordPieces) <= line.AvailableWidth)
                {
                    line.Pieces.AddRange(wordPieces);
                    continue;
                }

                // The word alone is wider than the line: break it between characters.
                hasSplitWord = true;
                var charsDone = atomIndex == firstAtom ? firstChar : 0; // of the whole word, for a later box to resume at
                foreach (var fragment in atom.Fragments)
                {
                    var piece = NewPiece(frame, string.Empty, fragment.Style, TextFramePieceKind.Word);
                    line.Pieces.Add(piece);
                    foreach (var c in fragment.Text)
                    {
                        charsDone++;
                        piece.Text += c;
                        Measure(frame, piece);
                        var alone = line.Pieces.Count == 1 && piece.Text.Length == 1;
                        if (!alone && ContentWidth(frame, line.Pieces, line.StartX) > line.AvailableWidth)
                        {
                            piece.Text = piece.Text[..^1];
                            Measure(frame, piece);
                            if (piece.Text.Length == 0)
                            {
                                line.Pieces.Remove(piece);
                            }

                            Commit(endsWithBreak: false, atomIndex, charsDone - 1);
                            piece = NewPiece(frame, c.ToString(), fragment.Style, TextFramePieceKind.Word);
                            line.Pieces.Add(piece);
                        }
                    }
                }
            }

            // The paragraph's last line (an empty paragraph still makes one line).
            pendingSpaces.Clear();
            line.EndsWithBreak = true;
            paragraphLines.Add(line);

            for (var i = 0; i < paragraphLines.Count; i++)
            {
                var current = paragraphLines[i];
                if (i == 0 && !continued && !string.IsNullOrEmpty(paragraph.Marker))
                {
                    var marker = NewPiece(frame, paragraph.Marker!, paragraph.MarkerStyle ?? paragraph.DefaultStyle, TextFramePieceKind.Marker);
                    current.Pieces.Insert(0, marker);
                }

                FinishLine(frame, current);
            }

            lines.AddRange(paragraphLines);
        }

        PlaceBaselines(frame, lines);
        return new TextFrameLayout(frame, width, lines, hasSplitWord);
    }

    // A word a line was broken inside of, less the characters already set.
    private static Atom TrimStart(Atom atom, int chars)
    {
        var trimmed = new Atom { Kind = atom.Kind, BreakBefore = false };
        foreach (var (text, style) in atom.Fragments)
        {
            if (chars >= text.Length)
            {
                chars -= text.Length;
                continue;
            }

            trimmed.Fragments.Add((text[chars..], style));
            chars = 0;
        }

        return trimmed;
    }

    public static TextFlowLayout LayoutFlow(TextFrame frame, IReadOnlyList<(float Width, float Height)> boxes, int keepLines)
    {
        var layouts = new List<TextFrameLayout>(boxes.Count);
        var start = (Paragraph: 0, Atom: 0, Char: 0);
        var done = boxes.Count == 0;

        for (var b = 0; b < boxes.Count; b++)
        {
            var width = Math.Max(1f, boxes[b].Width);
            if (done)
            {
                layouts.Add(new TextFrameLayout(frame, width, new List<TextFrameLine>(), false));
                continue;
            }

            var rest = Layout(frame, width, start.Paragraph, start.Atom, start.Char);
            var fit = rest.CountLinesThatFit(boxes[b].Height);
            if (b == boxes.Count - 1 || fit >= rest.Lines.Count)
            {
                layouts.Add(rest);
                done = true;
                continue;
            }

            var keep = BreakBefore(rest.Lines, fit, keepLines);
            var next = rest.Lines[keep];
            start = (next.ParagraphIndex, next.StartAtom, next.StartChar);
            layouts.Add(new TextFrameLayout(frame, width, rest.Lines.Take(keep).ToList(), rest.HasSplitWord));
        }

        return new TextFlowLayout(layouts);
    }

    /// <summary>
    /// How many of <paramref name="lines"/> stay in a box that <paramref name="fit"/> of them fit
    /// in, once the keep rules have had their say: a paragraph marked keep-together moves whole, a
    /// keep-with-next paragraph goes with the one after it, and no fewer than
    /// <paramref name="keepLines"/> lines of a paragraph are left behind or carried over. A rule
    /// that would leave the box empty is waived: the text has to go somewhere.
    /// </summary>
    internal static int BreakBefore(IReadOnlyList<TextFrameLine> lines, int fit, int keepLines)
    {
        if (fit <= 0 || fit >= lines.Count)
        {
            return Math.Clamp(fit, 0, lines.Count);
        }

        int FirstLineOf(int paragraphIndex, int from)
        {
            var index = from;
            while (index > 0 && lines[index - 1].ParagraphIndex == paragraphIndex)
            {
                index--;
            }

            return index;
        }

        // A paragraph taken up part-way from the box before cannot be moved whole.
        bool StartsHere(int firstLine) => lines[firstLine].IsFirstOfParagraph;

        var keep = fit;
        while (keep > 0)
        {
            var paragraphIndex = lines[keep].ParagraphIndex;
            var moved = keep;
            if (lines[keep - 1].ParagraphIndex == paragraphIndex)
            {
                // The break falls inside a paragraph.
                var first = FirstLineOf(paragraphIndex, keep);
                var left = keep - first;
                var carried = 0;
                while (keep + carried < lines.Count && lines[keep + carried].ParagraphIndex == paragraphIndex)
                {
                    carried++;
                }

                if (lines[keep].Paragraph.KeepTogether && StartsHere(first))
                {
                    moved = first;
                }
                else
                {
                    if (carried < keepLines)
                    {
                        moved = Math.Max(first, keep - (keepLines - carried));
                        left = moved - first;
                    }

                    if (left > 0 && left < keepLines && StartsHere(first))
                    {
                        moved = first;
                    }
                }
            }
            else if (lines[keep - 1].Paragraph.KeepWithNext)
            {
                // The break falls after a heading: it goes with what follows it.
                var first = FirstLineOf(lines[keep - 1].ParagraphIndex, keep - 1);
                if (StartsHere(first))
                {
                    moved = first;
                }
            }

            if (moved == keep)
            {
                break;
            }

            keep = moved;
        }

        return keep > 0 ? keep : fit;
    }

    private static TextTabStop NextStop(TextParagraph paragraph, float origin)
    {
        foreach (var stop in paragraph.TabStops.OrderBy(s => s.Position))
        {
            if (stop.Position > origin + 0.01f)
            {
                return stop;
            }
        }

        var next = (MathF.Floor((origin + 0.01f) / TextFrame.DefaultTabInterval) + 1f) * TextFrame.DefaultTabInterval;
        return new TextTabStop(next);
    }

    /// <summary>
    /// The set width of a run of pieces. Neighbouring text pieces in one style are measured as
    /// one string (units summed, converted once), so a single-style line measures exactly as
    /// PdfFont.GetWidth of its text does. Tab gaps are resolved along the way.
    /// </summary>
    private static float ContentWidth(TextFrame frame, IReadOnlyList<TextFramePiece> pieces, float lineStart = 0f)
    {
        var total = 0f;
        var i = 0;
        while (i < pieces.Count)
        {
            var piece = pieces[i];
            if (piece.Kind == TextFramePieceKind.Marker)
            {
                i++;
                continue;
            }

            if (piece.Kind == TextFramePieceKind.Tab)
            {
                var fieldEnd = i + 1;
                while (fieldEnd < pieces.Count && pieces[fieldEnd].Kind != TextFramePieceKind.Tab)
                {
                    fieldEnd++;
                }

                var field = GroupWidth(frame, pieces, i + 1, fieldEnd, out var beforeDecimal);
                var stop = piece.Stop!;
                var aligned = stop.Alignment switch
                {
                    TextTabAlignment.Right => field,
                    TextTabAlignment.Center => field / 2f,
                    TextTabAlignment.Decimal => beforeDecimal,
                    _ => 0f
                };
                piece.Width = Math.Max(0f, stop.Position - aligned - (lineStart + total));
                total += piece.Width + field;
                i = fieldEnd;
                continue;
            }

            var end = i + 1;
            while (end < pieces.Count && pieces[end].Kind != TextFramePieceKind.Tab && pieces[end].Kind != TextFramePieceKind.Marker)
            {
                end++;
            }

            total += GroupWidth(frame, pieces, i, end, out _);
            i = end;
        }

        return total;
    }

    private static float GroupWidth(TextFrame frame, IReadOnlyList<TextFramePiece> pieces, int start, int end, out float beforeDecimal)
    {
        var total = 0f;
        beforeDecimal = -1f;
        var i = start;
        while (i < end)
        {
            var style = pieces[i].Style;
            var size = EffectiveSize(frame, style);
            var tracking = TrackingPoints(frame, style, size);
            long units = 0;
            var characters = 0;
            var kerning = style.Kerning && style.Font.HasKerning;
            var j = i;
            while (j < end && pieces[j].Style == style)
            {
                if (kerning && j > i && pieces[j - 1].Text.Length > 0 && pieces[j].Text.Length > 0)
                {
                    units += style.Font.GetKerning(pieces[j - 1].Text[^1], pieces[j].Text[0]);
                }

                if (beforeDecimal < 0f)
                {
                    var dot = pieces[j].Text.IndexOf('.');
                    if (dot >= 0)
                    {
                        var head = pieces[j].Text[..dot];
                        beforeDecimal = total + (units + UnitsOf(style, head)) * size / 1000f + tracking * (characters + head.Length);
                    }
                }

                units += pieces[j].Units;
                characters += pieces[j].Text.Length;
                j++;
            }

            total += units * size / 1000f + tracking * characters;
            i = j;
        }

        if (beforeDecimal < 0f)
        {
            beforeDecimal = total;
        }

        return total;
    }

    private static void FinishLine(TextFrame frame, TextFrameLine line)
    {
        var paragraph = line.Paragraph;
        var ascent = 0f;
        var descent = 0f;
        var maxSize = 0f;
        var any = false;
        foreach (var piece in line.Pieces)
        {
            if (piece.Kind == TextFramePieceKind.Marker)
            {
                continue;
            }

            Include(piece.Style);
        }

        if (!any)
        {
            Include(paragraph.DefaultStyle);
        }

        void Include(TextRunStyle style)
        {
            var size = style.Size * frame.Scale;
            var a = style.Font.LayoutAscender * size / 1000f;
            var d = style.Font.LayoutDescender * size / 1000f;
            ascent = any ? Math.Max(ascent, a) : a;
            descent = any ? Math.Min(descent, d) : d;
            maxSize = Math.Max(maxSize, size);
            any = true;
        }

        line.Ascent = ascent;
        line.Descent = descent;
        line.Leading = paragraph.Leading.Kind switch
        {
            TextLeadingKind.PercentOfSize => maxSize * paragraph.Leading.Value / 100f,
            TextLeadingKind.Points => paragraph.Leading.Value * frame.Scale,
            _ => (ascent - descent) * paragraph.Leading.Value
        } * frame.LeadingScale;

        PlacePieces(frame, line);
    }

    /// <summary>Resolves tab gaps, the alignment offset and each piece's X for a line whose pieces are final.</summary>
    public static void PlacePieces(TextFrame frame, TextFrameLine line)
    {
        var paragraph = line.Paragraph;
        line.ContentWidth = ContentWidth(frame, line.Pieces, line.StartX);
        line.JustifySpaceExtra = 0f;

        var slack = line.AvailableWidth - line.ContentWidth;
        var offset = 0f;
        var lastTab = line.Pieces.FindLastIndex(p => p.Kind == TextFramePieceKind.Tab);
        switch (paragraph.Alignment)
        {
            case TextFrameAlignment.Center when lastTab < 0:
                offset = slack / 2f;
                break;
            case TextFrameAlignment.Right when lastTab < 0:
                offset = slack;
                break;
            case TextFrameAlignment.Justify when !line.EndsWithBreak && lastTab < 0 && slack > 0f:
            {
                var spaces = line.Pieces.Where(p => p.Kind == TextFramePieceKind.Space).Sum(p => p.Text.Length);
                if (spaces > 0)
                {
                    line.JustifySpaceExtra = slack / spaces;
                }

                break;
            }
        }

        // X of each piece: walk style groups so kerning across piece boundaries is placed the way it was measured.
        var x = line.StartX + offset;
        var i = 0;
        while (i < line.Pieces.Count)
        {
            var piece = line.Pieces[i];
            if (piece.Kind == TextFramePieceKind.Marker)
            {
                piece.X = line.StartX - paragraph.MarkerOffset;
                i++;
                continue;
            }

            if (piece.Kind == TextFramePieceKind.Tab)
            {
                piece.X = x;
                x += piece.Width;
                i++;
                continue;
            }

            var style = piece.Style;
            var size = EffectiveSize(frame, style);
            var kerning = style.Kerning && style.Font.HasKerning;
            var groupStart = i;
            while (i < line.Pieces.Count && line.Pieces[i].Kind is TextFramePieceKind.Word or TextFramePieceKind.Space && line.Pieces[i].Style == style)
            {
                var current = line.Pieces[i];
                if (kerning && i > groupStart && line.Pieces[i - 1].Text.Length > 0 && current.Text.Length > 0)
                {
                    x += style.Font.GetKerning(line.Pieces[i - 1].Text[^1], current.Text[0]) * size / 1000f;
                }

                current.X = x;
                x += current.Width;
                if (current.Kind == TextFramePieceKind.Space)
                {
                    x += line.JustifySpaceExtra * current.Text.Length;
                }

                i++;
            }
        }
    }

    private static void PlaceBaselines(TextFrame frame, List<TextFrameLine> lines)
    {
        var baseline = 0f;
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (i == 0)
            {
                baseline = line.Ascent;
            }
            else
            {
                var previous = lines[i - 1];
                if (previous.ParagraphIndex != line.ParagraphIndex)
                {
                    baseline += (previous.Paragraph.SpaceAfter + line.Paragraph.SpaceBefore) * frame.Scale;
                }

                baseline += line.Leading;
            }

            line.BaselineOffset = baseline;
        }
    }
}
