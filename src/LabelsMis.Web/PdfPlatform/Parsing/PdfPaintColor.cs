namespace FrontEndSuite.PdfPlatform.Parsing;

/// <summary>
/// A color as the content stream set it: the color space family, the colorant names of a Separation or DeviceN
/// space, and the operand values. Immutable, so saved graphics states share instances safely.
/// </summary>
public sealed class PdfPaintColor
{
    private static readonly string[] NoColorants = Array.Empty<string>();

    /// <summary>The initial color of every graphics state: DeviceGray black.</summary>
    public static readonly PdfPaintColor Black = new("DeviceGray", NoColorants, new[] { 0f });

    public PdfPaintColor(string family, IReadOnlyList<string> colorants, IReadOnlyList<float> components)
    {
        Family = family;
        Colorants = colorants;
        Components = components;
    }

    /// <summary>
    /// DeviceGray, DeviceRGB, DeviceCMYK, Separation, DeviceN, ICCBased, Indexed, Pattern, CalGray, CalRGB or Lab,
    /// as named by the color space; "Unknown" when the space could not be resolved.
    /// </summary>
    public string Family { get; }

    /// <summary>The colorant names of a Separation (one) or DeviceN space; empty for every other family.</summary>
    public IReadOnlyList<string> Colorants { get; }

    /// <summary>The operand values: a tint for Separation, one value per colorant for DeviceN.</summary>
    public IReadOnlyList<float> Components { get; }

    /// <summary>True when the color paints at least one spot ink (see <see cref="IsSpotColorantName"/>).</summary>
    public bool IsSpot => Colorants.Any(IsSpotColorantName);

    /// <summary>The spot inks this color paints, in color-space order.</summary>
    public IEnumerable<string> SpotColorants => Colorants.Where(IsSpotColorantName);

    /// <summary>
    /// A colorant that is its own ink: not a process ink (Cyan, Magenta, Yellow, Black) and not the reserved
    /// All (registration) or None.
    /// </summary>
    public static bool IsSpotColorantName(string name) =>
        name.Length > 0 && name is not ("All" or "None" or "Cyan" or "Magenta" or "Yellow" or "Black");

    /// <summary>Same family, same colorants (by name) and the same values to within 0.0001.</summary>
    public bool IsSameColor(PdfPaintColor other)
    {
        if (!string.Equals(Family, other.Family, StringComparison.Ordinal)
            || !Colorants.SequenceEqual(other.Colorants, StringComparer.Ordinal)
            || Components.Count != other.Components.Count)
        {
            return false;
        }

        for (var i = 0; i < Components.Count; i++)
        {
            if (Math.Abs(Components[i] - other.Components[i]) > 0.0001f)
            {
                return false;
            }
        }

        return true;
    }

    public override string ToString() =>
        Colorants.Count > 0
            ? $"{Family} [{string.Join(", ", Colorants)}] {string.Join(" ", Components)}"
            : $"{Family} {string.Join(" ", Components)}";
}
