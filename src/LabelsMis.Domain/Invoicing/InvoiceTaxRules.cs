namespace LabelsMis.Domain.Invoicing;

/// <summary>
/// Which invoice lines LabelShop charges sales tax on, and the tax itself. Hey Lucky (meeting of
/// 2026-12-16): design is not taxable — it is a service (artwork, proofs), not goods — so a design
/// charge line is non-taxable even for a taxable customer. Every other line follows the customer:
/// taxable unless the customer is tax exempt. A line's code is stored on it
/// (<c>InvoiceLine.TaxCode</c>) when the invoice is built, so the invoice, its PDF and the
/// QuickBooks payload all say the same thing. "Design" is the same identity the QuickBooks
/// mapping uses (<see cref="QbLineType.Design"/>: a keyword from Setup → QuickBooks matched the
/// charge's description, or the line's QuickBooks item was set to the Design item by hand).
/// </summary>
public static class InvoiceTaxRules
{
    public const string Taxable = "TAX";
    public const string NonTaxable = "NON";

    /// <summary>True for the line types LabelShop never charges tax on, whoever the customer is.</summary>
    public static bool IsNonTaxableType(QbLineType lineType) => lineType == QbLineType.Design;

    /// <summary>The tax code a line is stored with.</summary>
    public static string TaxCodeFor(bool customerTaxExempt, QbLineType lineType) =>
        customerTaxExempt || IsNonTaxableType(lineType) ? NonTaxable : Taxable;

    /// <summary>A product (label) line: goods, taxed unless the customer is exempt.</summary>
    public static string ProductTaxCode(bool customerTaxExempt) => TaxCodeFor(customerTaxExempt, QbLineType.Sales);

    public static bool IsTaxable(string? taxCode) => string.Equals(taxCode, Taxable, StringComparison.OrdinalIgnoreCase);

    /// <summary>The invoice's tax: the rate on the taxable lines only, to 4 places, half away from
    /// zero (what the invoice has always done, over the whole subtotal until design became exempt).</summary>
    public static decimal TaxAmount(IEnumerable<(decimal LineTotal, string? TaxCode)> lines, decimal taxRate) =>
        Math.Round(lines.Where(l => IsTaxable(l.TaxCode)).Sum(l => l.LineTotal) * taxRate, 4, MidpointRounding.AwayFromZero);
}
