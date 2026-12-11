using FrontEndSuite.PdfPlatform.Canvas;
using FrontEndSuite.PdfPlatform.Cos;
using FrontEndSuite.PdfPlatform.Document;
using FrontEndSuite.PdfPlatform.Fonts;
using FrontEndSuite.PdfPlatform.Geometry;

namespace FrontEndSuite.PdfPlatform.Layout;

/// <summary>
/// A small flow-layout engine covering the document shapes the suite generates from scratch:
/// paragraphs (single- or mixed-style runs), percent-column tables (headers, colspan, per-side
/// borders, padding, background, vertical alignment, nesting, outer border), images, form
/// XObjects (barcodes), horizontal rules, and URI links — with page breaks, repeated table
/// headers, and a per-page decorator for running footers.
/// Not a general text layout system; it implements what the invoice-style documents need.
/// </summary>
public sealed class FlowDocument
{
    private readonly PdfDocument _pdf;
    private readonly PdfRect _pageSize;
    private readonly float _marginTop;
    private readonly float _marginRight;
    private readonly float _marginBottom;
    private readonly float _marginLeft;

    private PdfCanvas? _canvas;
    private PdfPage? _page;
    private float _cursorY;
    private int _pageCount;

    public FlowDocument(PdfDocument pdf, PdfRect pageSize, float marginTop, float marginRight, float marginBottom, float marginLeft)
    {
        _pdf = pdf;
        _pageSize = pageSize;
        _marginTop = marginTop;
        _marginRight = marginRight;
        _marginBottom = marginBottom;
        _marginLeft = marginLeft;
    }

    public float ContentWidth => _pageSize.Width - _marginLeft - _marginRight;

    public PdfRect PageSize => _pageSize;

    /// <summary>Number of pages started so far (0 until the first element is added).</summary>
    public int PageCount => _pageCount;

    /// <summary>
    /// Invoked once for every page as it is created, after the page's canvas exists. Use it for
    /// running headers/footers; the callback draws with page coordinates on the supplied canvas.
    /// </summary>
    public Action<FlowPageContext>? PageDecorator { get; set; }

    private float BottomLimit => _marginBottom;

    public void Add(FlowElement element)
    {
        EnsurePage();
        if (element is FlowTable table)
        {
            AddTable(table);
            return;
        }

        _cursorY -= element.MarginTop;
        var height = element.Measure(ContentWidth);
        if (_cursorY - height < BottomLimit && height <= _pageSize.Height - _marginTop - _marginBottom)
        {
            NewPage();
        }

        element.Draw(Context(), _marginLeft, _cursorY, ContentWidth);
        _cursorY -= height + element.MarginBottom;
    }

    private void AddTable(FlowTable table)
    {
        _cursorY -= table.MarginTop;
        var widths = table.ResolveColumnWidths(ContentWidth);
        var pageHeight = _pageSize.Height - _marginTop - _marginBottom;

        if (table.KeepTogether)
        {
            var total = table.Measure(ContentWidth);
            if (_cursorY - total < BottomLimit && total <= pageHeight)
            {
                NewPage();
            }
        }

        var segmentTop = _cursorY;

        void CloseSegment()
        {
            if (table.Border is { } border && segmentTop > _cursorY)
            {
                DrawRectStroke(_canvas!, border.Color, border.Width, _marginLeft, _cursorY, ContentWidth, segmentTop - _cursorY);
            }
        }

        void DrawRows(IEnumerable<FlowTable.Row> rows, bool repeatHeaders)
        {
            foreach (var row in rows)
            {
                var rowHeight = table.MeasureRow(row, widths);
                // A row whose only content is a KeepTogether nested table is a "block" the caller
                // wants unsplit: pull it to the next page when it would break here but fits whole.
                var wantsWholePage = rowHeight > pageHeight ? false : RowWantsKeepTogether(row);
                if (_cursorY - rowHeight < BottomLimit && (wantsWholePage || rowHeight <= pageHeight))
                {
                    CloseSegment();
                    NewPage();
                    segmentTop = _cursorY;

                    // Headers repeat above body rows only: a header row that itself starts the new
                    // page is about to be drawn, and repeating it here printed it twice.
                    foreach (var headerRow in repeatHeaders ? table.HeaderRows : [])
                    {
                        var headerHeight = table.MeasureRow(headerRow, widths);
                        table.DrawRow(Context(), headerRow, widths, _marginLeft, _cursorY);
                        _cursorY -= headerHeight;
                    }
                }

                table.DrawRow(Context(), row, widths, _marginLeft, _cursorY);
                _cursorY -= rowHeight;
            }
        }

        DrawRows(table.HeaderRows, repeatHeaders: false);
        DrawRows(table.BodyRows, repeatHeaders: true);
        CloseSegment();
        _cursorY -= table.MarginBottom;
    }

    private static bool RowWantsKeepTogether(FlowTable.Row row) =>
        row.Cells.Count == 1
        && row.Cells[0].Cell.Children.Count == 1
        && row.Cells[0].Cell.Children[0] is FlowTable { KeepTogether: true };

    public void NewPage()
    {
        _page = _pdf.AddPage(_pageSize);
        var resources = new CosDictionary();
        _page.Dictionary.Put(CosNames.Resources, resources);
        _canvas = new PdfCanvas(_page.AddContentStreamAfter(), resources, _pdf);
        _cursorY = _pageSize.Height - _marginTop;
        _pageCount++;
        PageDecorator?.Invoke(new FlowPageContext(_pdf, _page, _canvas, _pageSize, _pageCount));
    }

    private void EnsurePage()
    {
        if (_canvas == null)
        {
            NewPage();
        }
    }

    private FlowContext Context() => new(_pdf, _page!, _canvas!);

    internal static void DrawRectStroke(PdfCanvas canvas, (float R, float G, float B) color, float width, float x, float y, float w, float h)
    {
        canvas.SaveState();
        canvas.SetStrokeRgb(color.R, color.G, color.B);
        canvas.SetLineWidth(width);
        canvas.Rectangle(x, y, w, h);
        canvas.Stroke();
        canvas.RestoreState();
    }
}

public sealed record FlowContext(PdfDocument Document, PdfPage Page, PdfCanvas Canvas);

/// <summary>Handed to <see cref="FlowDocument.PageDecorator"/> for every new page.</summary>
public sealed record FlowPageContext(PdfDocument Document, PdfPage Page, PdfCanvas Canvas, PdfRect PageSize, int PageNumber);

public enum FlowVerticalAlignment
{
    Top,
    Middle,
    Bottom
}

/// <summary>A stroke definition: RGB color + line width. null anywhere means "no line".</summary>
public readonly record struct FlowBorder((float R, float G, float B) Color, float Width);

public abstract class FlowElement
{
    public float MarginTop { get; set; }

    public float MarginBottom { get; set; }

    internal abstract float Measure(float width);

    internal abstract void Draw(FlowContext context, float x, float top, float width);
}

/// <summary>A styled run of text within a paragraph.</summary>
public sealed class FlowText
{
    public FlowText(string text)
    {
        Text = text;
    }

    public string Text { get; }

    public PdfFont? Font { get; set; }

    public float? FontSize { get; set; }

    public (float R, float G, float B)? Color { get; set; }

    public bool Underline { get; set; }

    /// <summary>When set, the drawn text becomes a link annotation to this URI.</summary>
    public string? Uri { get; set; }
}

public sealed class FlowParagraph : FlowElement
{
    private readonly List<FlowText> _runs = new();

    public FlowParagraph()
    {
    }

    public FlowParagraph(string text)
    {
        _runs.Add(new FlowText(text));
    }

    public IReadOnlyList<FlowText> Runs => _runs;

    public TextHorizontalAlignment Alignment { get; set; } = TextHorizontalAlignment.Left;

    /// <summary>Line advance as a multiple of the font size (iText's default is 1.35).</summary>
    public float MultipliedLeading { get; set; } = 1.35f;

    public PdfFont? DefaultFont { get; set; }

    public float? DefaultFontSize { get; set; }

    public (float R, float G, float B)? DefaultColor { get; set; }

    /// <summary>
    /// When set, the paragraph is drawn as a boxed block: a stroked rectangle around the text
    /// with <see cref="BoxPadding"/> inside. The box shrinks to the widest line and is placed by
    /// <see cref="BlockAlignment"/> within the available width (iText's SetBorder + HorizontalAlignment).
    /// </summary>
    public FlowBorder? Border { get; set; }

    public float BoxPadding { get; set; }

    /// <summary>Horizontal placement of a boxed paragraph inside its container. Ignored without Border.</summary>
    public TextHorizontalAlignment BlockAlignment { get; set; } = TextHorizontalAlignment.Left;

    /// <summary>When true the box spans the full available width instead of shrinking to the text.</summary>
    public bool BoxFullWidth { get; set; }

    public FlowParagraph Add(FlowText run)
    {
        _runs.Add(run);
        return this;
    }

    public FlowParagraph WithColor((float R, float G, float B) color)
    {
        DefaultColor = color;
        return this;
    }

    private (PdfFont Font, float Size, (float R, float G, float B)? Color, bool Underline, string? Uri) Style(int runIndex)
    {
        var run = _runs[runIndex];
        return (
            run.Font ?? DefaultFont ?? StandardFont.Helvetica,
            run.FontSize ?? DefaultFontSize ?? 12f,
            run.Color ?? DefaultColor,
            run.Underline,
            run.Uri);
    }

    private bool IsSingleStyle()
    {
        if (_runs.Count <= 1)
        {
            return true;
        }

        var first = Style(0);
        for (var i = 1; i < _runs.Count; i++)
        {
            var s = Style(i);
            if (!ReferenceEquals(s.Font, first.Font) || s.Size != first.Size || s.Color != first.Color || s.Underline != first.Underline || s.Uri != first.Uri)
            {
                return false;
            }
        }

        return true;
    }

    // ---- single-style path (unchanged behavior) ----

    private List<string> WrapAll(float width, out PdfFont font, out float size)
    {
        font = StandardFont.Helvetica;
        size = 12f;
        if (_runs.Count == 0)
        {
            return new List<string>();
        }

        var style = Style(0);
        font = style.Font;
        size = style.Size;
        var text = string.Concat(_runs.Select(r => r.Text));
        return PdfCanvasTextExtensions.WrapLines(font, size, text, Math.Max(1f, width));
    }

    // ---- mixed-style path ----

    private readonly record struct Segment(string Text, int RunIndex);

    private sealed class Line
    {
        public List<Segment> Segments { get; } = new();
        public float Width { get; set; }
        public float MaxSize { get; set; }
        public float Ascent { get; set; }
        public float Descent { get; set; }
    }

    private float SegmentWidth(Segment segment)
    {
        var style = Style(segment.RunIndex);
        return style.Font.GetWidth(segment.Text, style.Size);
    }

    private List<Line> WrapMixed(float width)
    {
        width = Math.Max(1f, width);
        var lines = new List<Line>();
        var current = new Line();

        void Commit()
        {
            lines.Add(current);
            current = new Line();
        }

        void Append(Segment segment)
        {
            var style = Style(segment.RunIndex);
            current.Segments.Add(segment);
            current.Width += SegmentWidth(segment);
            current.MaxSize = Math.Max(current.MaxSize, style.Size);
            current.Ascent = Math.Max(current.Ascent, style.Font.LayoutAscender * style.Size / 1000f);
            current.Descent = Math.Min(current.Descent, style.Font.LayoutDescender * style.Size / 1000f);
        }

        for (var runIndex = 0; runIndex < _runs.Count; runIndex++)
        {
            var text = _runs[runIndex].Text.Replace("\r\n", "\n");
            var paragraphs = text.Split('\n');
            for (var p = 0; p < paragraphs.Length; p++)
            {
                if (p > 0)
                {
                    Commit();
                }

                // Tokenize into words and the spaces between them so spaces stay attached to the
                // preceding word (a trailing space at a line end is harmless).
                var tokens = Tokenize(paragraphs[p]);
                foreach (var token in tokens)
                {
                    var segment = new Segment(token, runIndex);
                    var tokenWidth = SegmentWidth(segment);
                    var isSpace = token == " ";

                    if (current.Segments.Count > 0 && !isSpace && current.Width + tokenWidth > width)
                    {
                        // Drop a trailing space segment before breaking.
                        TrimTrailingSpace(current);
                        Commit();
                    }

                    if (!isSpace && tokenWidth > width)
                    {
                        // Word alone too wide: split by characters.
                        var piece = "";
                        foreach (var c in token)
                        {
                            var candidate = piece + c;
                            if (piece.Length > 0 && Style(runIndex).Font.GetWidth(candidate, Style(runIndex).Size) + current.Width > width)
                            {
                                Append(new Segment(piece, runIndex));
                                Commit();
                                piece = "";
                            }

                            piece += c;
                        }

                        if (piece.Length > 0)
                        {
                            Append(new Segment(piece, runIndex));
                        }

                        continue;
                    }

                    if (isSpace && current.Segments.Count == 0)
                    {
                        continue;
                    }

                    Append(segment);
                }
            }
        }

        TrimTrailingSpace(current);
        if (current.Segments.Count > 0 || lines.Count == 0)
        {
            lines.Add(current);
        }

        return lines;
    }

    private void TrimTrailingSpace(Line line)
    {
        while (line.Segments.Count > 0 && line.Segments[^1].Text == " ")
        {
            line.Width -= SegmentWidth(line.Segments[^1]);
            line.Segments.RemoveAt(line.Segments.Count - 1);
        }
    }

    private static List<string> Tokenize(string text)
    {
        var tokens = new List<string>();
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == ' ')
            {
                if (i > start)
                {
                    tokens.Add(text.Substring(start, i - start));
                }

                tokens.Add(" ");
                start = i + 1;
            }
        }

        if (start < text.Length)
        {
            tokens.Add(text.Substring(start));
        }

        return tokens;
    }

    private float MixedLineHeight(Line line) => (line.MaxSize == 0 ? (DefaultFontSize ?? 12f) : line.MaxSize) * MultipliedLeading;

    // ---- measure / draw ----

    private float InnerWidth(float width) => Border is null ? width : Math.Max(1f, width - BoxPadding * 2f);

    private float ContentHeight(float width)
    {
        var inner = InnerWidth(width);
        if (IsSingleStyle())
        {
            var lines = WrapAll(inner, out _, out var size);
            return lines.Count == 0 ? 0f : lines.Count * size * MultipliedLeading;
        }

        return WrapMixed(inner).Sum(MixedLineHeight);
    }

    private float ContentWidth(float width)
    {
        var inner = InnerWidth(width);
        if (IsSingleStyle())
        {
            var lines = WrapAll(inner, out var font, out var size);
            return lines.Count == 0 ? 0f : lines.Max(l => font.GetWidth(l, size));
        }

        var mixed = WrapMixed(inner);
        return mixed.Count == 0 ? 0f : mixed.Max(l => l.Width);
    }

    internal override float Measure(float width)
    {
        var content = ContentHeight(width);
        if (content == 0f)
        {
            return 0f;
        }

        return Border is null ? content : content + BoxPadding * 2f;
    }

    internal override void Draw(FlowContext context, float x, float top, float width)
    {
        var contentHeight = ContentHeight(width);
        if (contentHeight == 0f)
        {
            return;
        }

        var innerX = x;
        var innerTop = top;
        var innerWidth = width;

        if (Border is { } border)
        {
            var boxWidth = BoxFullWidth ? width : Math.Min(width, ContentWidth(width) + BoxPadding * 2f);
            var boxX = BlockAlignment switch
            {
                TextHorizontalAlignment.Center => x + (width - boxWidth) / 2f,
                TextHorizontalAlignment.Right => x + width - boxWidth,
                _ => x
            };
            var boxHeight = contentHeight + BoxPadding * 2f;
            FlowDocument.DrawRectStroke(context.Canvas, border.Color, border.Width, boxX, top - boxHeight, boxWidth, boxHeight);
            innerX = boxX + BoxPadding;
            innerTop = top - BoxPadding;
            innerWidth = boxWidth - BoxPadding * 2f;
        }

        if (IsSingleStyle())
        {
            DrawSingle(context, innerX, innerTop, innerWidth);
        }
        else
        {
            DrawMixed(context, innerX, innerTop, innerWidth);
        }
    }

    private void DrawSingle(FlowContext context, float x, float top, float width)
    {
        var lines = WrapAll(width, out var font, out var size);
        if (lines.Count == 0)
        {
            return;
        }

        var style = Style(0);
        var lineHeight = size * MultipliedLeading;
        var descent = font.LayoutDescender * size / 1000f;
        var ascent = font.LayoutAscender * size / 1000f;
        var band = ascent - descent;
        var firstBaseline = top - lineHeight - descent;

        var canvas = context.Canvas;
        canvas.SaveState();
        if (style.Color is { } color)
        {
            canvas.SetFillRgb(color.R, color.G, color.B);
            canvas.SetStrokeRgb(color.R, color.G, color.B);
        }

        var baseline = firstBaseline;
        foreach (var line in lines)
        {
            var lineWidth = font.GetWidth(line, size);
            var drawX = Alignment switch
            {
                TextHorizontalAlignment.Center => x + (width - lineWidth) / 2f,
                TextHorizontalAlignment.Right => x + width - lineWidth,
                _ => x
            };

            canvas.BeginText();
            canvas.SetFontAndSize(font, size);
            canvas.SetTextMatrix(1, 0, 0, 1, drawX, baseline);
            canvas.ShowText(line);
            canvas.EndText();

            if (style.Underline)
            {
                canvas.SetLineWidth(Math.Max(0.5f, size / 15f));
                canvas.MoveTo(drawX, baseline - size * 0.12f);
                canvas.LineTo(drawX + lineWidth, baseline - size * 0.12f);
                canvas.Stroke();
            }

            if (!string.IsNullOrEmpty(style.Uri))
            {
                AddLinkAnnotation(context, style.Uri!, drawX, baseline + descent, lineWidth, band);
            }

            baseline -= lineHeight;
        }

        canvas.RestoreState();
    }

    private void DrawMixed(FlowContext context, float x, float top, float width)
    {
        var lines = WrapMixed(width);
        var canvas = context.Canvas;
        var cursorTop = top;

        foreach (var line in lines)
        {
            var lineHeight = MixedLineHeight(line);
            var baseline = cursorTop - lineHeight - line.Descent;
            var drawX = Alignment switch
            {
                TextHorizontalAlignment.Center => x + (width - line.Width) / 2f,
                TextHorizontalAlignment.Right => x + width - line.Width,
                _ => x
            };

            foreach (var segment in line.Segments)
            {
                var style = Style(segment.RunIndex);
                var segmentWidth = style.Font.GetWidth(segment.Text, style.Size);

                canvas.SaveState();
                if (style.Color is { } color)
                {
                    canvas.SetFillRgb(color.R, color.G, color.B);
                    canvas.SetStrokeRgb(color.R, color.G, color.B);
                }

                canvas.BeginText();
                canvas.SetFontAndSize(style.Font, style.Size);
                canvas.SetTextMatrix(1, 0, 0, 1, drawX, baseline);
                canvas.ShowText(segment.Text);
                canvas.EndText();

                if (style.Underline)
                {
                    canvas.SetLineWidth(Math.Max(0.5f, style.Size / 15f));
                    canvas.MoveTo(drawX, baseline - style.Size * 0.12f);
                    canvas.LineTo(drawX + segmentWidth, baseline - style.Size * 0.12f);
                    canvas.Stroke();
                }

                if (!string.IsNullOrEmpty(style.Uri))
                {
                    var segDescent = style.Font.LayoutDescender * style.Size / 1000f;
                    var segBand = style.Font.LayoutAscender * style.Size / 1000f - segDescent;
                    AddLinkAnnotation(context, style.Uri!, drawX, baseline + segDescent, segmentWidth, segBand);
                }

                canvas.RestoreState();
                drawX += segmentWidth;
            }

            cursorTop -= lineHeight;
        }
    }

    private static void AddLinkAnnotation(FlowContext context, string uri, float x, float y, float width, float height)
    {
        var action = new CosDictionary();
        action.Put(new CosName("S"), new CosName("URI"));
        action.Put(new CosName("URI"), new CosString(uri));

        var annotation = new CosDictionary();
        annotation.Put(CosNames.Type, CosNames.Annot);
        annotation.Put(CosNames.Subtype, new CosName("Link"));
        annotation.Put(CosNames.Rect, new PdfRect(x, y, width, height).ToCosArray());
        annotation.Put(new CosName("Border"), new CosArray(new CosObject[]
        {
            new CosNumber(0), new CosNumber(0), new CosNumber(0)
        }));
        annotation.Put(new CosName("A"), action);
        context.Page.AddAnnotation(annotation);
    }
}

public sealed class FlowImage : FlowElement
{
    private readonly PdfImageXObject _image;
    private readonly float _drawWidth;
    private readonly float _drawHeight;

    public FlowImage(PdfImageXObject image, float drawWidth, float drawHeight)
    {
        _image = image;
        _drawWidth = drawWidth;
        _drawHeight = drawHeight;
    }

    /// <summary>Horizontal placement of the image inside the available width.</summary>
    public TextHorizontalAlignment Alignment { get; set; } = TextHorizontalAlignment.Left;

    internal override float Measure(float width) => _drawHeight;

    internal override void Draw(FlowContext context, float x, float top, float width)
    {
        var drawX = Alignment switch
        {
            TextHorizontalAlignment.Center => x + (width - _drawWidth) / 2f,
            TextHorizontalAlignment.Right => x + width - _drawWidth,
            _ => x
        };
        context.Canvas.AddImageFittedIntoRectangle(_image, new PdfRect(drawX, top - _drawHeight, _drawWidth, _drawHeight));
    }
}

/// <summary>
/// Places a form XObject (a barcode, QR code, or any reusable content) scaled to a fixed draw size.
/// The form's BBox is mapped onto the draw rectangle.
/// </summary>
public sealed class FlowFormXObject : FlowElement
{
    private readonly PdfFormXObject _form;
    private readonly float _drawWidth;
    private readonly float _drawHeight;

    public FlowFormXObject(PdfFormXObject form, float drawWidth, float drawHeight)
    {
        _form = form;
        _drawWidth = drawWidth;
        _drawHeight = drawHeight;
    }

    public TextHorizontalAlignment Alignment { get; set; } = TextHorizontalAlignment.Left;

    internal override float Measure(float width) => _drawHeight;

    internal override void Draw(FlowContext context, float x, float top, float width)
    {
        var bbox = _form.BBox ?? new PdfRect(0, 0, 1, 1);
        var drawX = Alignment switch
        {
            TextHorizontalAlignment.Center => x + (width - _drawWidth) / 2f,
            TextHorizontalAlignment.Right => x + width - _drawWidth,
            _ => x
        };
        var sx = _drawWidth / Math.Max(1e-6f, bbox.Width);
        var sy = _drawHeight / Math.Max(1e-6f, bbox.Height);
        context.Canvas.AddFormXObject(_form, sx, 0, 0, sy, drawX - bbox.X * sx, top - _drawHeight - bbox.Y * sy);
    }
}

public sealed class FlowLineSeparator : FlowElement
{
    public float LineWidth { get; set; } = 0.5f;

    public (float R, float G, float B) Color { get; set; } = (0f, 0f, 0f);

    internal override float Measure(float width) => LineWidth;

    internal override void Draw(FlowContext context, float x, float top, float width)
    {
        var canvas = context.Canvas;
        canvas.SaveState();
        canvas.SetStrokeRgb(Color.R, Color.G, Color.B);
        canvas.SetLineWidth(LineWidth);
        canvas.MoveTo(x, top - LineWidth / 2f);
        canvas.LineTo(x + width, top - LineWidth / 2f);
        canvas.Stroke();
        canvas.RestoreState();
    }
}

public sealed class FlowCell
{
    private readonly List<FlowElement> _children = new();

    public FlowCell(int colspan = 1)
    {
        Colspan = Math.Max(1, colspan);
    }

    public int Colspan { get; }

    public IReadOnlyList<FlowElement> Children => _children;

    /// <summary>null = the default 0.5pt black grid border; use NoBorder or per-side borders to override.</summary>
    public ((float R, float G, float B) Color, float Width)? Border { get; set; }

    public bool NoBorder { get; set; }

    /// <summary>
    /// Per-side overrides. When any is set it wins over <see cref="Border"/>/<see cref="NoBorder"/>
    /// for that side; a set-but-null value means "no line on this side".
    /// </summary>
    public FlowBorder? BorderTop { get; set; }

    public FlowBorder? BorderBottom { get; set; }

    public FlowBorder? BorderLeft { get; set; }

    public FlowBorder? BorderRight { get; set; }

    private bool _sidesSet;

    /// <summary>Sets all four sides explicitly; pass null for a side to suppress it.</summary>
    public FlowCell SetBorders(FlowBorder? top, FlowBorder? right, FlowBorder? bottom, FlowBorder? left)
    {
        BorderTop = top;
        BorderRight = right;
        BorderBottom = bottom;
        BorderLeft = left;
        _sidesSet = true;
        return this;
    }

    public float Padding { get; set; } = 2f;

    public float? PaddingTop { get; set; }

    public float? PaddingRight { get; set; }

    public float? PaddingBottom { get; set; }

    public float? PaddingLeft { get; set; }

    internal float PadTop => PaddingTop ?? Padding;

    internal float PadRight => PaddingRight ?? Padding;

    internal float PadBottom => PaddingBottom ?? Padding;

    internal float PadLeft => PaddingLeft ?? Padding;

    public (float R, float G, float B)? Background { get; set; }

    public TextHorizontalAlignment? TextAlignment { get; set; }

    public FlowVerticalAlignment VerticalAlignment { get; set; } = FlowVerticalAlignment.Top;

    public PdfFont? DefaultFont { get; set; }

    public float? DefaultFontSize { get; set; }

    public FlowCell Add(FlowElement child)
    {
        _children.Add(child);
        return this;
    }

    internal void ApplyDefaults()
    {
        foreach (var child in _children)
        {
            if (child is FlowParagraph paragraph)
            {
                paragraph.DefaultFont ??= DefaultFont;
                if (paragraph.DefaultFontSize == null && DefaultFontSize != null)
                {
                    paragraph.DefaultFontSize = DefaultFontSize;
                }

                if (TextAlignment != null && paragraph.Alignment == TextHorizontalAlignment.Left)
                {
                    paragraph.Alignment = TextAlignment.Value;
                }
            }
            else if (child is FlowImage image)
            {
                if (TextAlignment != null && image.Alignment == TextHorizontalAlignment.Left)
                {
                    image.Alignment = TextAlignment.Value;
                }
            }
            else if (child is FlowFormXObject form)
            {
                if (TextAlignment != null && form.Alignment == TextHorizontalAlignment.Left)
                {
                    form.Alignment = TextAlignment.Value;
                }
            }
        }
    }

    internal (FlowBorder? Top, FlowBorder? Right, FlowBorder? Bottom, FlowBorder? Left) ResolveBorders()
    {
        if (_sidesSet)
        {
            return (BorderTop, BorderRight, BorderBottom, BorderLeft);
        }

        FlowBorder? all = NoBorder
            ? null
            : Border is { } b ? new FlowBorder(b.Color, b.Width) : new FlowBorder((0f, 0f, 0f), 0.5f);
        return (BorderTop ?? all, BorderRight ?? all, BorderBottom ?? all, BorderLeft ?? all);
    }
}

public sealed class FlowTable : FlowElement
{
    internal sealed record Row(List<(FlowCell Cell, int ColumnIndex)> Cells);

    private readonly float[] _percentColumns;
    private readonly List<Row> _headerRows = new();
    private readonly List<Row> _bodyRows = new();
    private Row? _openHeaderRow;
    private Row? _openBodyRow;
    private int _headerColumn;
    private int _bodyColumn;

    public FlowTable(float[] percentColumns)
    {
        _percentColumns = percentColumns;
    }

    internal IReadOnlyList<Row> HeaderRows => _headerRows;

    internal IReadOnlyList<Row> BodyRows => _bodyRows;

    /// <summary>Outer border stroked around the whole table (each page segment when it breaks).</summary>
    public FlowBorder? Border { get; set; }

    /// <summary>
    /// When true, the table moves to a new page rather than splitting across pages, provided it
    /// fits on one page by itself. Tables taller than a page still break row by row.
    /// </summary>
    public bool KeepTogether { get; set; }

    public FlowTable AddHeaderCell(FlowCell cell)
    {
        AddToGrid(cell, _headerRows, ref _openHeaderRow, ref _headerColumn);
        return this;
    }

    public FlowTable AddCell(FlowCell cell)
    {
        AddToGrid(cell, _bodyRows, ref _openBodyRow, ref _bodyColumn);
        return this;
    }

    private void AddToGrid(FlowCell cell, List<Row> rows, ref Row? openRow, ref int column)
    {
        cell.ApplyDefaults();
        if (openRow == null || column + cell.Colspan > _percentColumns.Length)
        {
            openRow = new Row(new List<(FlowCell, int)>());
            rows.Add(openRow);
            column = 0;
        }

        openRow.Cells.Add((cell, column));
        column += cell.Colspan;
        if (column >= _percentColumns.Length)
        {
            openRow = null;
            column = 0;
        }
    }

    internal float[] ResolveColumnWidths(float totalWidth)
    {
        var sum = _percentColumns.Sum();
        return _percentColumns.Select(p => totalWidth * p / sum).ToArray();
    }

    private static float CellWidth(float[] widths, int columnIndex, int colspan) =>
        Enumerable.Range(columnIndex, colspan).Sum(i => widths[i]);

    internal float MeasureRow(Row row, float[] widths)
    {
        var height = 0f;
        foreach (var (cell, columnIndex) in row.Cells)
        {
            var innerWidth = CellWidth(widths, columnIndex, cell.Colspan) - cell.PadLeft - cell.PadRight;
            var contentHeight = MeasureCellContent(cell, innerWidth);
            height = Math.Max(height, contentHeight + cell.PadTop + cell.PadBottom);
        }

        return height;
    }

    private static float MeasureCellContent(FlowCell cell, float width)
    {
        var height = 0f;
        foreach (var child in cell.Children)
        {
            if (child is FlowTable nested)
            {
                var nestedWidths = nested.ResolveColumnWidths(width);
                height += child.MarginTop + child.MarginBottom;
                foreach (var nestedRow in nested.HeaderRows.Concat(nested.BodyRows))
                {
                    height += nested.MeasureRow(nestedRow, nestedWidths);
                }
            }
            else
            {
                height += child.MarginTop + child.Measure(width) + child.MarginBottom;
            }
        }

        return height;
    }

    internal void DrawRow(FlowContext context, Row row, float[] widths, float tableX, float top)
    {
        var rowHeight = MeasureRow(row, widths);
        foreach (var (cell, columnIndex) in row.Cells)
        {
            var x = tableX + Enumerable.Range(0, columnIndex).Sum(i => widths[i]);
            var cellWidth = CellWidth(widths, columnIndex, cell.Colspan);
            var canvas = context.Canvas;

            if (cell.Background is { } bg)
            {
                canvas.SaveState();
                canvas.SetFillRgb(bg.R, bg.G, bg.B);
                canvas.Rectangle(x, top - rowHeight, cellWidth, rowHeight);
                canvas.Fill();
                canvas.RestoreState();
            }

            var (bTop, bRight, bBottom, bLeft) = cell.ResolveBorders();
            if (bTop != null && bTop == bRight && bRight == bBottom && bBottom == bLeft)
            {
                FlowDocument.DrawRectStroke(canvas, bTop.Value.Color, bTop.Value.Width, x, top - rowHeight, cellWidth, rowHeight);
            }
            else
            {
                DrawSide(canvas, bTop, x, top, x + cellWidth, top);
                DrawSide(canvas, bBottom, x, top - rowHeight, x + cellWidth, top - rowHeight);
                DrawSide(canvas, bLeft, x, top, x, top - rowHeight);
                DrawSide(canvas, bRight, x + cellWidth, top, x + cellWidth, top - rowHeight);
            }

            var innerX = x + cell.PadLeft;
            var innerWidth = cellWidth - cell.PadLeft - cell.PadRight;
            var contentHeight = MeasureCellContent(cell, innerWidth);
            var available = rowHeight - cell.PadTop - cell.PadBottom;
            var offset = cell.VerticalAlignment switch
            {
                FlowVerticalAlignment.Middle => Math.Max(0f, (available - contentHeight) / 2f),
                FlowVerticalAlignment.Bottom => Math.Max(0f, available - contentHeight),
                _ => 0f
            };
            var childTop = top - cell.PadTop - offset;

            foreach (var child in cell.Children)
            {
                childTop -= child.MarginTop;
                if (child is FlowTable nested)
                {
                    var nestedWidths = nested.ResolveColumnWidths(innerWidth);
                    var nestedTop = childTop;
                    foreach (var nestedRow in nested.HeaderRows.Concat(nested.BodyRows))
                    {
                        var nestedHeight = nested.MeasureRow(nestedRow, nestedWidths);
                        nested.DrawRow(context, nestedRow, nestedWidths, innerX, childTop);
                        childTop -= nestedHeight;
                    }

                    if (nested.Border is { } nb && nestedTop > childTop)
                    {
                        FlowDocument.DrawRectStroke(canvas, nb.Color, nb.Width, innerX, childTop, innerWidth, nestedTop - childTop);
                    }
                }
                else
                {
                    var childHeight = child.Measure(innerWidth);
                    child.Draw(context, innerX, childTop, innerWidth);
                    childTop -= childHeight;
                }

                childTop -= child.MarginBottom;
            }
        }
    }

    private static void DrawSide(PdfCanvas canvas, FlowBorder? border, float x1, float y1, float x2, float y2)
    {
        if (border is not { } b)
        {
            return;
        }

        canvas.SaveState();
        canvas.SetStrokeRgb(b.Color.R, b.Color.G, b.Color.B);
        canvas.SetLineWidth(b.Width);
        canvas.MoveTo(x1, y1);
        canvas.LineTo(x2, y2);
        canvas.Stroke();
        canvas.RestoreState();
    }

    internal override float Measure(float width)
    {
        var widths = ResolveColumnWidths(width);
        return _headerRows.Concat(_bodyRows).Sum(row => MeasureRow(row, widths));
    }

    internal override void Draw(FlowContext context, float x, float top, float width)
    {
        // Tables are paginated row-by-row by FlowDocument; direct Draw renders without breaks.
        var widths = ResolveColumnWidths(width);
        var start = top;
        foreach (var row in _headerRows.Concat(_bodyRows))
        {
            var height = MeasureRow(row, widths);
            DrawRow(context, row, widths, x, top);
            top -= height;
        }

        if (Border is { } border && start > top)
        {
            FlowDocument.DrawRectStroke(context.Canvas, border.Color, border.Width, x, top, width, start - top);
        }
    }
}
