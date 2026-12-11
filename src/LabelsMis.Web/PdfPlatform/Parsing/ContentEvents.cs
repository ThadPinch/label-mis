using FrontEndSuite.PdfPlatform.Cos;
using FrontEndSuite.PdfPlatform.Document;
using FrontEndSuite.PdfPlatform.Geometry;

namespace FrontEndSuite.PdfPlatform.Parsing;

/// <summary>
/// Receives render events while a content stream is replayed. Implement only the methods you
/// need; the defaults ignore the event.
/// </summary>
public interface IContentListener
{
    void OnImage(ImageRenderEvent e)
    {
    }

    void OnText(TextRenderEvent e)
    {
    }

    void OnPath(PathRenderEvent e)
    {
    }
}

/// <summary>A marked-content scope (BMC/BDC) an event occurred inside.</summary>
public sealed class MarkedContentTag
{
    public required CosName Role { get; init; }

    /// <summary>The BDC properties: a dictionary, or the resolved /Properties resource entry.</summary>
    public CosObject? Properties { get; init; }
}

public sealed class ImageRenderEvent
{
    public required PdfImageXObject Image { get; init; }

    /// <summary>The CTM at placement; maps the image's unit square to page space.</summary>
    public required PdfMatrix Ctm { get; init; }

    /// <summary>Enclosing marked-content scopes, most recent first.</summary>
    public required IReadOnlyList<MarkedContentTag> Tags { get; init; }

    /// <summary>The image's object number when it is an indirect object; null for inline images.</summary>
    public CosIndirectReference? ImageReference => Image.Stream.IndirectReference;

    public float PlacedWidthPoints => Ctm.ScaleMagnitudeX;

    public float PlacedHeightPoints => Ctm.ScaleMagnitudeY;

    public float DpiX => PlacedWidthPoints > 0.01f ? Image.Width / (PlacedWidthPoints / 72f) : 0f;

    public float DpiY => PlacedHeightPoints > 0.01f ? Image.Height / (PlacedHeightPoints / 72f) : 0f;
}

public sealed class TextRenderEvent
{
    /// <summary>
    /// Best-effort decoded text: Latin-1 for simple fonts, big-endian code pairs for Type0.
    /// Reliable for "is there visible text" checks, not for extraction.
    /// </summary>
    public required string Text { get; init; }

    /// <summary>
    /// The text matrix (Tm chain) alone, without the CTM — matching iText's
    /// TextRenderInfo.GetTextMatrix semantics that existing preflight logic was written against.
    /// </summary>
    public required PdfMatrix TextMatrix { get; init; }

    /// <summary>The text matrix composed with the CTM: true text-space → page-space transform.</summary>
    public required PdfMatrix TextToPageMatrix { get; init; }

    public required float FontSize { get; init; }

    /// <summary>Tr render mode; 3 = invisible (typically OCR layers).</summary>
    public required int RenderMode { get; init; }

    public CosDictionary? Font { get; init; }

    public required IReadOnlyList<MarkedContentTag> Tags { get; init; }
}

[Flags]
public enum PathPaintOperation
{
    NoOp = 0,
    Stroke = 1,
    Fill = 2
}

public sealed class PathRenderEvent
{
    public required PdfPath Path { get; init; }

    public required PathPaintOperation Operation { get; init; }

    /// <summary>The current line width in user space (before CTM scaling).</summary>
    public required float LineWidth { get; init; }

    public required PdfMatrix Ctm { get; init; }

    public required IReadOnlyList<MarkedContentTag> Tags { get; init; }

    /// <summary>True when W or W* made this path a clipping path before it was painted (a clip alone ends with n).</summary>
    public bool IsClip { get; init; }

    /// <summary>The stroking color in effect when the path was painted.</summary>
    public PdfPaintColor StrokeColor { get; init; } = PdfPaintColor.Black;

    /// <summary>The non-stroking (fill) color in effect when the path was painted.</summary>
    public PdfPaintColor FillColor { get; init; } = PdfPaintColor.Black;

    /// <summary>ExtGState /OP: stroking overprints.</summary>
    public bool StrokeOverprint { get; init; }

    /// <summary>ExtGState /op (which defaults to /OP): filling overprints.</summary>
    public bool FillOverprint { get; init; }

    /// <summary>
    /// Page-space bounding box of the clip in effect when the path was painted: the intersection of the boxes of every
    /// clipping path and form BBox around it, or null when nothing clips it. A box, not the exact region, so a curved
    /// or turned clip bounds a little more than it shows. A path's own W applies after it is painted, not to it.
    /// </summary>
    public PdfRect? ClipBounds { get; init; }
}

public readonly record struct PdfPoint(float X, float Y);

/// <summary>One piece of a subpath: a straight line to <see cref="End"/>, or a cubic Bézier curve through two control points.</summary>
public readonly record struct PdfPathSegment(bool IsCurve, PdfPoint Control1, PdfPoint Control2, PdfPoint End);

public sealed class PdfPath
{
    public PdfPath(IReadOnlyList<PdfSubpath> subpaths)
    {
        Subpaths = subpaths;
    }

    public IReadOnlyList<PdfSubpath> Subpaths { get; }
}

public sealed class PdfSubpath
{
    private const int BezierSegments = 12;

    private readonly List<PdfPathSegment> _segments = new();

    internal PdfSubpath(PdfPoint start)
    {
        Start = start;
    }

    public PdfPoint Start { get; }

    public bool IsClosed { get; internal set; }

    /// <summary>The subpath exactly as drawn, from <see cref="Start"/>: lines and cubic curves, before any flattening.</summary>
    public IReadOnlyList<PdfPathSegment> Segments => _segments;

    internal void AddLine(PdfPoint end) => _segments.Add(new PdfPathSegment(false, default, default, end));

    internal void AddCurve(PdfPoint control1, PdfPoint control2, PdfPoint end) =>
        _segments.Add(new PdfPathSegment(true, control1, control2, end));

    /// <summary>The subpath as a polyline, with Bézier segments flattened.</summary>
    public IReadOnlyList<PdfPoint> GetPiecewiseLinearApproximation()
    {
        var points = new List<PdfPoint> { Start };
        var current = Start;
        foreach (var segment in _segments)
        {
            if (!segment.IsCurve)
            {
                points.Add(segment.End);
            }
            else
            {
                for (var i = 1; i <= BezierSegments; i++)
                {
                    var t = i / (float)BezierSegments;
                    var u = 1f - t;
                    var x = u * u * u * current.X
                            + 3f * u * u * t * segment.Control1.X
                            + 3f * u * t * t * segment.Control2.X
                            + t * t * t * segment.End.X;
                    var y = u * u * u * current.Y
                            + 3f * u * u * t * segment.Control1.Y
                            + 3f * u * t * t * segment.Control2.Y
                            + t * t * t * segment.End.Y;
                    points.Add(new PdfPoint(x, y));
                }
            }

            current = segment.End;
        }

        return points;
    }
}
