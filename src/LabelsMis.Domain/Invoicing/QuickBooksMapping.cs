using LabelsMis.Domain.Enums;

namespace LabelsMis.Domain.Invoicing;

/// <summary>The kind of QuickBooks line an invoice line becomes (one QB item each).</summary>
public enum QbLineType
{
    Sales = 0,
    Shipping = 1,
    Design = 2,
    Rush = 3,
    DieCreation = 4
}

/// <summary>
/// Setup → QuickBooks mapping: the QB item per line type, the QB class names (three product
/// classes by substrate, and the class the shipping line always gets), the keywords that
/// classify a charge line (charges carry no type, so the description decides — see
/// <see cref="QuickBooksMappingRules.ChargeType"/>), and the substrate code that marks a buyout.
/// Phase 0 stores QB <em>names</em>; Phase 1 adds the ItemRef / ClassRef ids next to them.
/// </summary>
public sealed record QuickBooksMapping(
    string SalesItem,
    string ShippingItem,
    string DesignItem,
    string RushItem,
    string DieCreationItem,
    string RollLabelClass,
    string ShrinkSleevesClass,
    string BuyoutClass,
    string DesignKeywords,
    string RushKeywords,
    string DieCreationKeywords,
    string OutsourcedSubstrateCode,
    string ShippingClass = QuickBooksMapping.DefaultShippingClass)
{
    /// <summary>Hey Lucky (2026-12-16): the shipping line goes to its own Shipping class, never
    /// the product's.</summary>
    public const string DefaultShippingClass = "Shipping";

    public static QuickBooksMapping Default { get; } = new(
        "Sales",
        "Shipping",
        "Design",
        "Rush",
        "Die Creation",
        "Roll Label",
        "Shrink Sleeves",
        "Buyout",
        "design, art, artwork, proof",
        "rush, expedite",
        "die, tooling, plate",
        "OUTSOURCED",
        DefaultShippingClass);

    public string ItemFor(QbLineType type) => type switch
    {
        QbLineType.Shipping => ShippingItem,
        QbLineType.Design => DesignItem,
        QbLineType.Rush => RushItem,
        QbLineType.DieCreation => DieCreationItem,
        _ => SalesItem
    };

    /// <summary>The line type a QuickBooks item name stands for in this mapping (the Design item →
    /// Design, …), or null when the name is none of the mapping's items. How a per-line item
    /// override says what kind of line it is.</summary>
    public QbLineType? TypeOfItem(string? item)
    {
        var name = item?.Trim();
        if (string.IsNullOrEmpty(name))
        {
            return null;
        }

        foreach (var type in new[] { QbLineType.Design, QbLineType.Rush, QbLineType.DieCreation, QbLineType.Shipping, QbLineType.Sales })
        {
            if (string.Equals(ItemFor(type).Trim(), name, StringComparison.OrdinalIgnoreCase))
            {
                return type;
            }
        }

        return null;
    }

    /// <summary>Every QB item name the mapping knows, for the per-line override dropdown.</summary>
    public IReadOnlyList<string> Items =>
        new[] { SalesItem, ShippingItem, DesignItem, RushItem, DieCreationItem }.Distinct().ToList();

    /// <summary>Every QB class name the mapping knows, for the per-line override dropdown.</summary>
    public IReadOnlyList<string> Classes =>
        new[] { RollLabelClass, ShrinkSleevesClass, BuyoutClass, ShippingClass }.Distinct().ToList();
}

/// <summary>What the mapping needs to know about one product (label) line.</summary>
/// <param name="SubstrateCode">The line's substrate (spec stock, else the product's).</param>
/// <param name="SubstrateType">Its stock type; <see cref="StockType.Shrink"/> means shrink sleeves.</param>
/// <param name="IsOutsourced">The line is bought out (has an outsourced item).</param>
public sealed record QbProductFacts(string? SubstrateCode, StockType? SubstrateType, bool IsOutsourced);

/// <summary>The QB item and class for one line, and why (shown on the preview).</summary>
public sealed record QbLineMapping(
    QbLineType LineType,
    string Item,
    string Class,
    string ItemSource,
    string ClassSource);

/// <summary>
/// Pure rules turning an invoice line into a QuickBooks (item, class):
/// - product lines → the Sales item; class by substrate: the outsourced substrate code (or an
///   outsourced line) → Buyout, shrink stock → Shrink Sleeves, else Roll Label;
/// - charge lines → Design / Rush / Die Creation when a keyword matches the description (first
///   match in that order: Die Creation, Rush, Design), else Sales; class = the job's class;
/// - the shipping line → the Shipping item and the mapping's Shipping class (never the job's:
///   Hey Lucky books shipping under its own class).
/// A per-line override (item or class) always wins; an item override that names one of the
/// mapping's items also makes the line that kind (overriding to the Design item makes it a design
/// line, which LabelShop does not tax — <see cref="InvoiceTaxRules"/>).
/// </summary>
public static class QuickBooksMappingRules
{
    public static string ClassFor(QbProductFacts product, QuickBooksMapping mapping)
    {
        if (product.IsOutsourced
            || (!string.IsNullOrWhiteSpace(product.SubstrateCode)
                && string.Equals(product.SubstrateCode.Trim(), mapping.OutsourcedSubstrateCode.Trim(), StringComparison.OrdinalIgnoreCase)))
        {
            return mapping.BuyoutClass;
        }

        return product.SubstrateType == StockType.Shrink ? mapping.ShrinkSleevesClass : mapping.RollLabelClass;
    }

    /// <summary>The order's (job's) class, inherited by its charge and shipping lines: the first
    /// product line's class; an order with no product lines gets Roll Label.</summary>
    public static string JobClass(IEnumerable<QbProductFacts> productLinesInOrder, QuickBooksMapping mapping) =>
        productLinesInOrder.Select(p => ClassFor(p, mapping)).FirstOrDefault() ?? mapping.RollLabelClass;

    /// <summary>Classifies a charge by its description. A keyword matches the start of any word
    /// ("die" matches "Die creation" and "diecut"; "art" matches "artwork").</summary>
    public static (QbLineType Type, string? Keyword) ChargeType(string? description, QuickBooksMapping mapping)
    {
        var words = Words(description);
        foreach (var (type, keywords) in new[]
                 {
                     (QbLineType.DieCreation, mapping.DieCreationKeywords),
                     (QbLineType.Rush, mapping.RushKeywords),
                     (QbLineType.Design, mapping.DesignKeywords)
                 })
        {
            var keyword = Keywords(keywords).FirstOrDefault(k => words.Any(w => w.StartsWith(k, StringComparison.Ordinal)));
            if (keyword is not null)
            {
                return (type, keyword);
            }
        }

        return (QbLineType.Sales, null);
    }

    public static QbLineMapping MapProductLine(
        QbProductFacts product,
        QuickBooksMapping mapping,
        string? itemOverride = null,
        string? classOverride = null) =>
        Apply(QbLineType.Sales, mapping.SalesItem, "Product line", ClassFor(product, mapping), "Substrate", itemOverride, classOverride, mapping);

    public static QbLineMapping MapChargeLine(
        string? description,
        string jobClass,
        QuickBooksMapping mapping,
        string? itemOverride = null,
        string? classOverride = null)
    {
        var (type, keyword) = ChargeType(description, mapping);
        return Apply(
            type,
            mapping.ItemFor(type),
            keyword is null ? "Charge — no keyword matched" : $"Charge — keyword \"{keyword}\"",
            jobClass,
            "Job's class",
            itemOverride,
            classOverride,
            mapping);
    }

    /// <summary>What kind of line a charge is for tax: the keyword type, unless its QuickBooks item
    /// was set by hand to one of the mapping's items, which then says.</summary>
    public static QbLineType ChargeLineType(string? description, QuickBooksMapping mapping, string? itemOverride = null) =>
        mapping.TypeOfItem(itemOverride) ?? ChargeType(description, mapping).Type;

    /// <summary>The shipping line: the Shipping item and the Shipping class. The job's class is
    /// deliberately not an input, so shipping can't inherit a product class by accident.</summary>
    public static QbLineMapping MapShippingLine(QuickBooksMapping mapping) =>
        new(QbLineType.Shipping, mapping.ShippingItem, mapping.ShippingClass, "Shipping", "Shipping class");

    /// <summary>Splits a comma-separated keyword setting into lower-case keywords.</summary>
    public static IReadOnlyList<string> Keywords(string? csv) =>
        (csv ?? string.Empty)
            .Split([',', ';', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(k => k.ToLowerInvariant())
            .Where(k => k.Length > 0)
            .Distinct()
            .ToList();

    private static QbLineMapping Apply(
        QbLineType type,
        string item,
        string itemSource,
        string cls,
        string classSource,
        string? itemOverride,
        string? classOverride,
        QuickBooksMapping mapping) =>
        new(
            mapping.TypeOfItem(itemOverride) ?? type,
            string.IsNullOrWhiteSpace(itemOverride) ? item : itemOverride.Trim(),
            string.IsNullOrWhiteSpace(classOverride) ? cls : classOverride.Trim(),
            string.IsNullOrWhiteSpace(itemOverride) ? itemSource : "Override",
            string.IsNullOrWhiteSpace(classOverride) ? classSource : "Override");

    private static string[] Words(string? text) =>
        (text ?? string.Empty).ToLowerInvariant()
            .Split([' ', ',', ';', '-', '/', '(', ')', '&', '.', ':', '+'], StringSplitOptions.RemoveEmptyEntries);
}
