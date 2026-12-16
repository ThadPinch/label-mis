using LabelsMis.Domain.Entities;
using LabelsMis.Domain.Invoicing;

namespace LabelsMis.Domain.Tests.Invoicing;

/// <summary>Hey Lucky (2026-12-16): design is not taxable; everything else follows the customer.</summary>
public class InvoiceTaxRulesTests
{
    [Theory]
    [InlineData(false, QbLineType.Sales, "TAX")]
    [InlineData(false, QbLineType.DieCreation, "TAX")]
    [InlineData(false, QbLineType.Rush, "TAX")]
    [InlineData(false, QbLineType.Shipping, "TAX")]
    [InlineData(false, QbLineType.Design, "NON")]
    [InlineData(true, QbLineType.Sales, "NON")]
    [InlineData(true, QbLineType.Design, "NON")]
    public void TaxCodeFor_DesignIsNeverTaxed_OthersFollowTheCustomer(bool exempt, QbLineType type, string expected)
    {
        InvoiceTaxRules.TaxCodeFor(exempt, type).Should().Be(expected);
    }

    [Fact]
    public void ProductTaxCode_FollowsTheCustomer()
    {
        InvoiceTaxRules.ProductTaxCode(customerTaxExempt: false).Should().Be("TAX");
        InvoiceTaxRules.ProductTaxCode(customerTaxExempt: true).Should().Be("NON");
    }

    [Fact]
    public void TaxAmount_IsTheRateOnTaxableLinesOnly()
    {
        var lines = new (decimal, string?)[] { (500m, "TAX"), (75m, "NON"), (25m, "TAX") };

        InvoiceTaxRules.TaxAmount(lines, 0.0825m).Should().Be(43.3125m, "525 × 8.25%; the $75 design line is left out");
        InvoiceTaxRules.TaxAmount([(500m, "NON"), (75m, "NON")], 0.0825m).Should().Be(0m, "a tax-exempt customer");
        InvoiceTaxRules.TaxAmount([], 0.0825m).Should().Be(0m);
    }

    [Fact]
    public void TaxAmount_RoundsToFourPlacesHalfAwayFromZero_LikeTheInvoiceAlwaysHas()
    {
        InvoiceTaxRules.TaxAmount([(123.45m, "TAX")], 0.0825m).Should().Be(Math.Round(123.45m * 0.0825m, 4, MidpointRounding.AwayFromZero));
    }

    [Fact]
    public void IsTaxable_ReadsTheStoredCode()
    {
        InvoiceTaxRules.IsTaxable("TAX").Should().BeTrue();
        InvoiceTaxRules.IsTaxable("tax").Should().BeTrue();
        InvoiceTaxRules.IsTaxable("NON").Should().BeFalse();
        InvoiceTaxRules.IsTaxable(null).Should().BeFalse("a line without a code was never taxed");
    }

    [Fact]
    public void InvoiceLine_SetTaxCode_TakesTaxOrNonOnly()
    {
        var line = InvoiceLine.Create(Guid.NewGuid(), Guid.NewGuid(), 1, null, null, "Artwork", 1, 75m, "TAX", Guid.NewGuid(), DateTime.UtcNow);
        line.IsTaxable.Should().BeTrue();

        line.SetTaxCode("NON", Guid.NewGuid(), DateTime.UtcNow);
        line.IsTaxable.Should().BeFalse();

        ((Action)(() => line.SetTaxCode("MAYBE", Guid.NewGuid(), DateTime.UtcNow))).Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Invoice_ApplyTax_MovesTotalAndBalanceByTheDifference_AndRefusesSentInvoices()
    {
        var invoice = Invoice.CreateDraft(
            Guid.NewGuid(), "INV-T-2", Guid.NewGuid(), Guid.NewGuid(), null,
            new DateOnly(2026, 12, 16), new DateOnly(2027, 1, 15), 575m, 47.4375m, 20m, null, Guid.NewGuid(), DateTime.UtcNow);

        invoice.ApplyTax(41.25m, Guid.NewGuid(), DateTime.UtcNow);

        invoice.TaxAmount.Should().Be(41.25m);
        invoice.Total.Should().Be(636.25m);
        invoice.BalanceDue.Should().Be(636.25m);

        invoice.MarkSent(null, Guid.NewGuid(), DateTime.UtcNow);
        ((Action)(() => invoice.ApplyTax(0m, Guid.NewGuid(), DateTime.UtcNow))).Should().Throw<InvalidOperationException>();
    }
}
