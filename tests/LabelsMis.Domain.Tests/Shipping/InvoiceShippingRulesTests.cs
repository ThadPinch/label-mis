using LabelsMis.Domain.Entities;
using LabelsMis.Domain.Enums;
using LabelsMis.Domain.Shipping;

namespace LabelsMis.Domain.Tests.Shipping;

public class InvoiceShippingRulesTests
{
    [Fact]
    public void Resolve_NothingShipped_UsesTheQuote()
    {
        var r = InvoiceShippingRules.Resolve(null, quotedShipping: 35m, currentAmount: 35m, []);

        r.Amount.Should().Be(35m);
        r.Source.Should().Be(InvoiceShippingSource.Quote);
    }

    [Fact]
    public void Resolve_Shipped_SumsBilledShipping()
    {
        var r = InvoiceShippingRules.Resolve(null, 35m, 35m,
            [new ShippedShipmentBilling("SHP-1", 30m), new ShippedShipmentBilling("SHP-2", 15m)]);

        r.Amount.Should().Be(45m);
        r.Source.Should().Be(InvoiceShippingSource.Shipments);
        r.IsPending.Should().BeFalse();
    }

    [Fact]
    public void Resolve_AShipmentWithoutBilledShipping_KeepsTheCurrentAmountAndIsPending()
    {
        var r = InvoiceShippingRules.Resolve(null, 35m, currentAmount: 30m,
            [new ShippedShipmentBilling("SHP-1", 30m), new ShippedShipmentBilling("SHP-2", null)]);

        r.Amount.Should().Be(30m);
        r.IsPending.Should().BeTrue();
        r.PendingShipmentNumbers.Should().Equal("SHP-2");
    }

    [Fact]
    public void Resolve_ManualOverride_Wins()
    {
        var r = InvoiceShippingRules.Resolve(12m, 35m, 30m, [new ShippedShipmentBilling("SHP-1", null)]);

        r.Amount.Should().Be(12m);
        r.Source.Should().Be(InvoiceShippingSource.Manual);
        r.IsPending.Should().BeFalse();
        r.AutomaticAmount.Should().BeNull("the shipments' amount is still pending");
        r.OverridesAutomatic.Should().BeFalse();
    }

    [Fact]
    public void Resolve_ManualOverride_CarriesWhatTheShipmentsWouldBill_SoItIsNeverSilent()
    {
        // Two UPS shipments at the $20 minimum each; Accounting set $15 by hand.
        var r = InvoiceShippingRules.Resolve(15m, 35m, 40m,
            [new ShippedShipmentBilling("SHP-1", 20m), new ShippedShipmentBilling("SHP-2", 20m)]);

        r.Amount.Should().Be(15m);
        r.Source.Should().Be(InvoiceShippingSource.Manual);
        r.AutomaticAmount.Should().Be(40m);
        r.OverridesAutomatic.Should().BeTrue();
    }

    [Fact]
    public void Resolve_ManualOverrideEqualToTheRules_IsNotADeparture()
    {
        var r = InvoiceShippingRules.Resolve(35m, quotedShipping: 35m, currentAmount: 35m, []);

        r.AutomaticAmount.Should().Be(35m);
        r.OverridesAutomatic.Should().BeFalse();
    }

    [Fact]
    public void Resolve_TwoUpsShipmentsAtTheMinimum_BillTwoMinimums()
    {
        // The minimum is per shipment (each shipment's BilledShipping already carries it); the
        // invoice sums them rather than applying one floor to the order.
        var r = InvoiceShippingRules.Resolve(null, 35m, 35m,
            [new ShippedShipmentBilling("SHP-1", 20m), new ShippedShipmentBilling("SHP-2", 20m)]);

        r.Amount.Should().Be(40m);
        r.Source.Should().Be(InvoiceShippingSource.Shipments);
    }

    // ---- The UPS minimum holds whatever the source (Hey Lucky, approved 2026-12-16) ----

    private static readonly ShippedShipmentBilling UpsAtTheFloor = new("SHP-U1", 20m, Carrier.Ups);

    [Theory]
    [InlineData(12.53, 20.00, true)]   // below: raised
    [InlineData(0.00, 20.00, true)]    // zero: raised ($0 shipping is not allowed on UPS)
    [InlineData(20.00, 20.00, false)]  // equal: stands, nothing applied
    [InlineData(25.00, 25.00, false)]  // above: stands
    public void Resolve_ManualOverride_IsNeverUnderTheUpsMinimum(decimal typed, decimal billed, bool applied)
    {
        var r = InvoiceShippingRules.Resolve(typed, 35m, 20m, [UpsAtTheFloor], upsMinimum: 20m);

        r.Amount.Should().Be(billed);
        r.Source.Should().Be(InvoiceShippingSource.Manual);
        r.UpsMinimum.Should().Be(20m);
        r.MinimumApplied.Should().Be(applied);
        r.AmountBeforeMinimum.Should().Be(applied ? typed : null);
        r.AutomaticAmount.Should().Be(20m, "the shipments' billed shipping is still worked out");
        r.OverridesAutomatic.Should().Be(billed != 20m, "an override raised to the minimum is no departure from it");
    }

    [Fact]
    public void Resolve_ManualOverride_CannotUndercutTwoUpsShipmentsTwoMinimums_ButMayGoBelowTheirBilledSum()
    {
        var shipped = new[] { new ShippedShipmentBilling("SHP-1", 20m, Carrier.Ups), new ShippedShipmentBilling("SHP-2", 36.66m, Carrier.Ups) };

        var under = InvoiceShippingRules.Resolve(30m, 35m, 56.66m, shipped, upsMinimum: 40m);
        var between = InvoiceShippingRules.Resolve(45m, 35m, 56.66m, shipped, upsMinimum: 40m);

        under.Amount.Should().Be(40m, "two UPS shipments mean two minimums, whatever is typed");
        under.MinimumApplied.Should().BeTrue();
        under.AutomaticAmount.Should().Be(56.66m);
        between.Amount.Should().Be(45m, "Accounting may still match a quote above the minimums");
        between.MinimumApplied.Should().BeFalse();
        between.OverridesAutomatic.Should().BeTrue();
    }

    [Fact]
    public void Resolve_QuoteUnderTheMinimum_NothingShipped_IsRaisedToIt()
    {
        var r = InvoiceShippingRules.Resolve(null, quotedShipping: 10m, currentAmount: 10m, [], upsMinimum: 20m);

        r.Amount.Should().Be(20m);
        r.Source.Should().Be(InvoiceShippingSource.Quote);
        r.MinimumApplied.Should().BeTrue();
        r.AmountBeforeMinimum.Should().Be(10m);
    }

    [Fact]
    public void Resolve_QuoteAtOrAboveTheMinimum_Stands()
    {
        InvoiceShippingRules.Resolve(null, 20m, 20m, [], upsMinimum: 20m).MinimumApplied.Should().BeFalse();
        InvoiceShippingRules.Resolve(null, 35m, 35m, [], upsMinimum: 20m).Amount.Should().Be(35m);
    }

    [Fact]
    public void Resolve_PendingUnderTheMinimum_IsHeldAtIt()
    {
        var r = InvoiceShippingRules.Resolve(null, 10m, currentAmount: 10m,
            [new ShippedShipmentBilling("SHP-1", null, Carrier.Ups)], upsMinimum: 20m);

        r.IsPending.Should().BeTrue();
        r.PendingShipmentNumbers.Should().Equal("SHP-1");
        r.Amount.Should().Be(20m, "the minimum does not depend on the cost, so it holds while the cost is unknown");
        r.MinimumApplied.Should().BeTrue();
    }

    [Fact]
    public void Resolve_ShipmentsSummingUnderTheMinimum_AreRaised()
    {
        // Billed shipping stored before the minimum was raised in settings: the invoice still holds the floor.
        var r = InvoiceShippingRules.Resolve(null, 35m, 12.53m, [new ShippedShipmentBilling("SHP-1", 12.53m, Carrier.Ups)], upsMinimum: 20m);

        r.Amount.Should().Be(20m);
        r.Source.Should().Be(InvoiceShippingSource.Shipments);
        r.MinimumApplied.Should().BeTrue();
    }

    [Fact]
    public void Resolve_NoMinimum_LeavesEveryAmountAlone_ZeroIncluded()
    {
        var manual = InvoiceShippingRules.Resolve(0m, 35m, 20m, [UpsAtTheFloor]);
        var quote = InvoiceShippingRules.Resolve(null, 0m, 0m, [], upsMinimum: 0m);

        manual.Amount.Should().Be(0m);
        manual.MinimumApplied.Should().BeFalse();
        manual.UpsMinimum.Should().Be(0m);
        quote.Amount.Should().Be(0m);
    }

    [Fact]
    public void Resolve_NegativeMinimum_IsTreatedAsNone()
    {
        InvoiceShippingRules.Resolve(5m, 35m, 5m, [], upsMinimum: -3m).Amount.Should().Be(5m);
    }

    private static readonly ShippingBillingSettings Twenty = new(25m, 1.5m, 20m);

    [Theory]
    [InlineData(ShippingMethodType.Carrier, Carrier.Ups, 20)]       // unshipped order on a UPS method: one minimum
    [InlineData(ShippingMethodType.Carrier, Carrier.Fedex, 0)]      // FedEx method: none
    [InlineData(ShippingMethodType.Carrier, null, 0)]               // carrier method with no carrier: nothing says UPS
    [InlineData(null, null, 0)]                                     // no method at all
    [InlineData(ShippingMethodType.Pickup, Carrier.Ups, 0)]         // pickup never bills the carrier
    [InlineData(ShippingMethodType.CustomerAccount, Carrier.Ups, 0)]
    [InlineData(ShippingMethodType.Delivery, Carrier.Ups, 0)]
    public void UpsMinimumFloor_NothingShipped_FollowsTheOrdersMethod(ShippingMethodType? methodType, Carrier? carrier, decimal floor)
    {
        InvoiceShippingRules.UpsMinimumFloor(methodType, carrier, [], Twenty).Should().Be(floor);
    }

    [Fact]
    public void UpsMinimumFloor_Shipped_IsOneMinimumPerUpsShipment_FedExAddsNothing()
    {
        var mixed = new[]
        {
            new ShippedShipmentBilling("SHP-1", 20m, Carrier.Ups),
            new ShippedShipmentBilling("SHP-2", null, Carrier.Ups),     // cost unknown: still a UPS shipment
            new ShippedShipmentBilling("SHP-3", 12.53m, Carrier.Fedex)
        };

        InvoiceShippingRules.UpsMinimumFloor(ShippingMethodType.Carrier, null, mixed, Twenty).Should().Be(40m);
        InvoiceShippingRules.UpsMinimumFloor(null, null, mixed, Twenty).Should().Be(40m, "no method is treated as a carrier shipment");
    }

    [Fact]
    public void UpsMinimumFloor_OnceShipped_TheShipmentsDecide_NotTheMethod()
    {
        // A UPS-method order that actually went FedEx: no UPS minimum.
        var fedexOnly = new[] { new ShippedShipmentBilling("SHP-1", 12.53m, Carrier.Fedex) };

        InvoiceShippingRules.UpsMinimumFloor(ShippingMethodType.Carrier, Carrier.Ups, fedexOnly, Twenty).Should().Be(0m);
    }

    [Fact]
    public void UpsMinimumFloor_PickupOrCustomerAccountOrDelivery_IsZeroEvenWithUpsShipments()
    {
        var ups = new[] { new ShippedShipmentBilling("SHP-1", 0m, Carrier.Ups) };

        foreach (var type in new[] { ShippingMethodType.Pickup, ShippingMethodType.CustomerAccount, ShippingMethodType.Delivery })
        {
            InvoiceShippingRules.UpsMinimumFloor(type, Carrier.Ups, ups, Twenty).Should().Be(0m, $"{type} never bills the carrier");
        }
    }

    [Fact]
    public void UpsMinimumFloor_MinimumOff_IsZero()
    {
        var off = new ShippingBillingSettings(25m, 1.5m, 0m);

        InvoiceShippingRules.UpsMinimumFloor(ShippingMethodType.Carrier, Carrier.Ups, [UpsAtTheFloor], off).Should().Be(0m);
        InvoiceShippingRules.UpsMinimumFloor(ShippingMethodType.Carrier, Carrier.Ups, [], off).Should().Be(0m);
    }

    [Fact]
    public void Invoice_ApplyShipping_MovesTotalAndBalanceByTheDifference()
    {
        var invoice = Draft(subtotal: 500m, tax: 41.25m, shipping: 35m);

        invoice.ApplyShipping(30m, Guid.NewGuid(), DateTime.UtcNow);

        invoice.ShippingAmount.Should().Be(30m);
        invoice.Total.Should().Be(571.25m);
        invoice.BalanceDue.Should().Be(571.25m);
    }

    [Fact]
    public void Invoice_SentOrExported_IsNeverRewritten()
    {
        var sent = Draft(500m, 0m, 35m);
        sent.MarkSent(null, Guid.NewGuid(), DateTime.UtcNow);
        var exported = Draft(500m, 0m, 35m);
        exported.MarkExported(DateTime.UtcNow, Guid.NewGuid(), DateTime.UtcNow);

        ((Action)(() => sent.ApplyShipping(30m, Guid.NewGuid(), DateTime.UtcNow))).Should().Throw<InvalidOperationException>();
        ((Action)(() => exported.ApplyShipping(30m, Guid.NewGuid(), DateTime.UtcNow))).Should().Throw<InvalidOperationException>();
        ((Action)(() => exported.SetShippingOverride(10m, Guid.NewGuid(), DateTime.UtcNow))).Should().Throw<InvalidOperationException>();
        sent.ShippingAmount.Should().Be(35m);
    }

    [Fact]
    public void Invoice_SetShippingOverride_RejectsNegative_AndClears()
    {
        var invoice = Draft(500m, 0m, 35m);

        ((Action)(() => invoice.SetShippingOverride(-1m, Guid.NewGuid(), DateTime.UtcNow)))
            .Should().Throw<ArgumentOutOfRangeException>();
        invoice.SetShippingOverride(12m, Guid.NewGuid(), DateTime.UtcNow);
        invoice.ShippingOverride.Should().Be(12m);
        invoice.SetShippingOverride(null, Guid.NewGuid(), DateTime.UtcNow);
        invoice.ShippingOverride.Should().BeNull();
    }

    private static Invoice Draft(decimal subtotal, decimal tax, decimal shipping) => Invoice.CreateDraft(
        Guid.NewGuid(), "INV-T-1", Guid.NewGuid(), Guid.NewGuid(), null,
        new DateOnly(2026, 11, 1), new DateOnly(2026, 12, 1), subtotal, tax, shipping, null, Guid.NewGuid(), DateTime.UtcNow);
}
