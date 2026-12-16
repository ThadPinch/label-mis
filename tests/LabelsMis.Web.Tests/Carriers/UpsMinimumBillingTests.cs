using LabelsMis.Domain.Enums;
using LabelsMis.Domain.Shipping;
using LabelsMis.Domain.ValueObjects;
using LabelsMis.Web.Services.Carriers;
using LabelsMis.Web.Services.Invoices;
using LabelsMis.Web.Services.Settings;
using LabelsMis.Web.Services.Shipments;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace LabelsMis.Web.Tests.Carriers;

/// <summary>Hey Lucky (2026-12-16): a UPS shipment bills the customer at least $20. Through the real
/// shipment and invoice services over the test database and the fake carrier: a bought label, a
/// hand-recorded UPS shipment, a hand-recorded FedEx one, two UPS shipments on one order, the
/// shop turning the minimum off, and the invoice's hand-set override.</summary>
[Collection(CarrierSettingsRowCollection.Name)]
public class UpsMinimumBillingTests : CarrierShipmentTestHost
{
    // The fake carrier prices Ground at $10 + the weight: a 1 lb box is $11, × 1.5 = $16.50, under the floor.
    private const decimal LightBoxGroundCost = 11m;

    [Fact]
    public async Task BoughtLabel_UnderTheFloor_BillsTheUpsMinimum_OnTheShipmentAndTheInvoice()
    {
        await SaveKeysAsync();
        await SetBillingAsync(multiplier: 1.5m, upsMinimum: 20m);
        var order = await SeedOrderAsync(ShippingMethodType.Carrier, 500);
        var invoice = await WithInvoicesAsync(invoices => invoices.CreateFromSalesOrderAsync(order.OrderId));

        var result = await BuyAsync(order, "GND", Box(1m));

        result.Confirmed.Should().BeTrue();
        result.Message.Should().Contain("Carrier cost $11.00, billed shipping $20.00");
        var shipment = (await ReadShipmentAsync(result.ShipmentId))!;
        shipment.Carrier.Should().Be(LabelsMis.Domain.Enums.Carrier.Ups);
        shipment.CarrierCost.Should().Be(LightBoxGroundCost);
        shipment.BilledShipping.Should().Be(20m, "11 × 1.5 = 16.50 is under the $20 UPS minimum");
        (await InvoiceShippingAsync(invoice.Id)).Should().Be(20m, "the draft invoice bills what the shipment bills");
    }

    [Fact]
    public async Task BoughtLabel_OverTheFloor_StillBillsCostTimesMultiplier()
    {
        await SaveKeysAsync();
        await SetBillingAsync(multiplier: 1.5m, upsMinimum: 20m);
        var order = await SeedOrderAsync(ShippingMethodType.Carrier, 500);

        // Next Day Air on the fake carrier is 6 × Ground: $66 for a 1 lb box.
        var result = await BuyAsync(order, "1DA", Box(1m));

        (await ReadShipmentAsync(result.ShipmentId))!.BilledShipping.Should().Be(99m);
    }

    [Fact]
    public async Task TwoUpsShipmentsOnOneOrder_EachBillTheMinimum_TheInvoiceSumsThem()
    {
        await SaveKeysAsync();
        await SetBillingAsync(multiplier: 1.5m, upsMinimum: 20m);
        var order = await SeedOrderAsync(ShippingMethodType.Carrier, 300, 200);
        var invoice = await WithInvoicesAsync(invoices => invoices.CreateFromSalesOrderAsync(order.OrderId));

        var first = await WithLabelsAsync(async labels =>
        {
            var quote = await labels.GetRatesAsync(order.OrderId, Request(Box(1m)));
            return await labels.BuyLabelAsync(
                order.OrderId, Request(Box(1m)), [order.ShipLines()[0]], quote.Token,
                quote.Rates.Single(r => r.ServiceCode == "GND").OfferId);
        });
        var second = await WithLabelsAsync(async labels =>
        {
            var quote = await labels.GetRatesAsync(order.OrderId, Request(Box(2m)));
            return await labels.BuyLabelAsync(
                order.OrderId, Request(Box(2m)), [order.ShipLines()[1]], quote.Token,
                quote.Rates.Single(r => r.ServiceCode == "GND").OfferId);
        });

        (await ReadShipmentAsync(first.ShipmentId))!.BilledShipping.Should().Be(20m);
        (await ReadShipmentAsync(second.ShipmentId))!.BilledShipping.Should().Be(20m, "12 × 1.5 = 18 is under the floor too");
        (await InvoiceShippingAsync(invoice.Id)).Should().Be(40m, "the minimum is per shipment, so two shipments bill two minimums");
    }

    [Fact]
    public async Task BoughtLabel_WithTwoBoxes_IsOneShipment_AndBillsTheMinimumOnce()
    {
        await SaveKeysAsync();
        // Multiplier 1 and a $25 floor: two 1 lb boxes are $11 each on the fake carrier, $22 for the
        // shipment — under the floor once. Per package the floor would make it $50.
        await SetBillingAsync(multiplier: 1m, upsMinimum: 25m);
        var order = await SeedOrderAsync(ShippingMethodType.Carrier, 500);
        var invoice = await WithInvoicesAsync(invoices => invoices.CreateFromSalesOrderAsync(order.OrderId));

        try
        {
            var result = await BuyAsync(order, "GND", Box(1m), Box(1m));

            result.Confirmed.Should().BeTrue();
            var shipment = (await ReadShipmentAsync(result.ShipmentId))!;
            shipment.Packages.Should().HaveCount(2);
            shipment.CarrierCost.Should().Be(22m, "the carrier charges the shipment, all boxes together");
            shipment.BilledShipping.Should().Be(25m, "one shipment, one floor — not one per box");
            (await InvoiceShippingAsync(invoice.Id)).Should().Be(25m);
        }
        finally
        {
            await SetBillingAsync(multiplier: 1.5m, upsMinimum: ShippingBillingSettings.DefaultUpsMinimumCharge);
        }
    }

    [Fact]
    public async Task HandRecordedUpsShipment_WithTwoPackages_BillsTheMinimumOnce()
    {
        await SetBillingAsync(multiplier: 1.5m, upsMinimum: 20m);
        var order = await SeedOrderAsync(ShippingMethodType.Carrier, 500);
        var invoice = await WithInvoicesAsync(invoices => invoices.CreateFromSalesOrderAsync(order.OrderId));

        // No shipment-level cost typed: the two package costs ($6 each) become the carrier cost, $12 × 1.5 = $18.
        var shipment = await RecordByHandAsync(order, LabelsMis.Domain.Enums.Carrier.Ups, carrierCost: null, packageCosts: [6m, 6m]);

        shipment.Packages.Should().HaveCount(2);
        shipment.CarrierCost.Should().Be(12m);
        shipment.BilledShipping.Should().Be(20m, "the floor is per shipment: two boxes in one shipment bill one minimum, not $40");
        (await InvoiceShippingAsync(invoice.Id)).Should().Be(20m);
    }

    [Fact]
    public async Task HandRecordedShipment_UpsGetsTheMinimum_FedExDoesNot()
    {
        await SetBillingAsync(multiplier: 1.5m, upsMinimum: 20m);
        var upsOrder = await SeedOrderAsync(ShippingMethodType.Carrier, 500);
        var fedexOrder = await SeedOrderAsync(ShippingMethodType.Carrier, 500);
        var upsInvoice = await WithInvoicesAsync(invoices => invoices.CreateFromSalesOrderAsync(upsOrder.OrderId));
        var fedexInvoice = await WithInvoicesAsync(invoices => invoices.CreateFromSalesOrderAsync(fedexOrder.OrderId));

        var ups = await RecordByHandAsync(upsOrder, LabelsMis.Domain.Enums.Carrier.Ups, carrierCost: 8.35m);
        var fedex = await RecordByHandAsync(fedexOrder, LabelsMis.Domain.Enums.Carrier.Fedex, carrierCost: 8.35m);

        ups.BilledShipping.Should().Be(20m, "Hey Lucky's real Ground rate ($8.35 × 1.5 = $12.53) bills the minimum");
        fedex.BilledShipping.Should().Be(12.53m, "the minimum is UPS-specific");
        (await InvoiceShippingAsync(upsInvoice.Id)).Should().Be(20m);
        (await InvoiceShippingAsync(fedexInvoice.Id)).Should().Be(12.53m);
    }

    [Fact]
    public async Task HandRecordedUpsShipment_WithoutACost_StaysPending_ThenGetsTheMinimumWhenTheCostIsEntered()
    {
        await SetBillingAsync(multiplier: 1.5m, upsMinimum: 20m);
        var order = await SeedOrderAsync(ShippingMethodType.Carrier, 500);
        var invoice = await WithInvoicesAsync(invoices => invoices.CreateFromSalesOrderAsync(order.OrderId));

        var shipment = await RecordByHandAsync(order, LabelsMis.Domain.Enums.Carrier.Ups, carrierCost: null);
        shipment.BilledShipping.Should().BeNull("a UPS minimum is not a price: nothing is billed until the cost is known");
        (await WithInvoicesAsync(i => i.GetDetailAsync(invoice.Id)))!.Shipping!.IsPending.Should().BeTrue();

        await WithShipmentsAsync(async shipments => { await shipments.SetCarrierCostAsync(shipment.Id, 9.99m); return 0; });

        (await ReadShipmentAsync(shipment.Id))!.BilledShipping.Should().Be(20m);
        (await InvoiceShippingAsync(invoice.Id)).Should().Be(20m);
    }

    [Fact]
    public async Task MinimumSetToZero_TurnsTheFloorOff()
    {
        await SaveKeysAsync();
        await SetBillingAsync(multiplier: 1.5m, upsMinimum: 0m);
        var order = await SeedOrderAsync(ShippingMethodType.Carrier, 500);

        try
        {
            var result = await BuyAsync(order, "GND", Box(1m));

            (await ReadShipmentAsync(result.ShipmentId))!.BilledShipping.Should().Be(16.50m);
            (await InDbAsync(db => db.GeneralSettings.AsNoTracking().Select(g => g.UpsMinimumCharge).SingleAsync())).Should().Be(0m);
        }
        finally
        {
            await SetBillingAsync(multiplier: 1.5m, upsMinimum: ShippingBillingSettings.DefaultUpsMinimumCharge);
        }
    }

    [Fact]
    public async Task InvoiceOverride_UnderTheMinimum_IsRaisedToIt_ZeroIncluded_AndSaysSo()
    {
        await SetBillingAsync(multiplier: 1.5m, upsMinimum: 20m);
        var order = await SeedOrderAsync(ShippingMethodType.Carrier, 500);
        var invoice = await WithInvoicesAsync(invoices => invoices.CreateFromSalesOrderAsync(order.OrderId));
        await RecordByHandAsync(order, LabelsMis.Domain.Enums.Carrier.Ups, carrierCost: 8.35m);
        (await InvoiceShippingAsync(invoice.Id)).Should().Be(20m);

        // Below: raised to the minimum, and the page says what was typed.
        await SetOverrideAsync(invoice.Id, 12.53m);
        var below = (await WithInvoicesAsync(i => i.GetDetailAsync(invoice.Id)))!;
        below.Invoice.ShippingAmount.Should().Be(20m, "UPS services always have a minimum, an amount typed by hand included");
        below.Invoice.ShippingOverride.Should().Be(12.53m, "what was typed is kept so the page can say so");
        below.Invoice.Total.Should().Be(below.Invoice.Subtotal + below.Invoice.TaxAmount + 20m);
        below.Shipping!.Source.Should().Be(InvoiceShippingSource.Manual);
        below.Shipping.MinimumApplied.Should().BeTrue();
        below.Shipping.AmountBeforeMinimum.Should().Be(12.53m);
        below.Shipping.UpsMinimum.Should().Be(20m);
        below.Shipping.OverridesAutomatic.Should().BeFalse("raised to the minimum it bills what the shipment bills");

        // The PDF the customer gets prints the same $20.00 — never the typed $12.53.
        var pdfText = PdfTextOf((await WithInvoicesAsync(i => i.RenderPdfAsync(invoice.Id)))!.Bytes);
        pdfText.Should().Contain("Shipping").And.Contain("$20.00").And.NotContain("$12.53");

        // Zero: the same — free UPS shipping is not on offer.
        await SetOverrideAsync(invoice.Id, 0m);
        (await InvoiceShippingAsync(invoice.Id)).Should().Be(20m);

        // Equal: stands, nothing applied.
        await SetOverrideAsync(invoice.Id, 20m);
        var equal = (await WithInvoicesAsync(i => i.GetDetailAsync(invoice.Id)))!;
        equal.Invoice.ShippingAmount.Should().Be(20m);
        equal.Shipping!.MinimumApplied.Should().BeFalse();

        // Above: stands, and the page still says what the shipments would bill.
        await SetOverrideAsync(invoice.Id, 25m);
        var above = (await WithInvoicesAsync(i => i.GetDetailAsync(invoice.Id)))!;
        above.Invoice.ShippingAmount.Should().Be(25m);
        above.Shipping!.MinimumApplied.Should().BeFalse();
        above.Shipping.OverridesAutomatic.Should().BeTrue();
        above.Shipping.AutomaticAmount.Should().Be(20m);

        // Cleared: back to the shipment's billed shipping.
        await SetOverrideAsync(invoice.Id, null);
        (await InvoiceShippingAsync(invoice.Id)).Should().Be(20m);
    }

    [Fact]
    public async Task InvoiceOverride_TwoUpsShipments_CannotUndercutTwoMinimums()
    {
        await SetBillingAsync(multiplier: 1.5m, upsMinimum: 20m);
        var order = await SeedOrderAsync(ShippingMethodType.Carrier, 300, 200);
        var invoice = await WithInvoicesAsync(invoices => invoices.CreateFromSalesOrderAsync(order.OrderId));
        await RecordByHandAsync(order, LabelsMis.Domain.Enums.Carrier.Ups, carrierCost: 8.35m, lines: [order.ShipLines()[0]]);
        await RecordByHandAsync(order, LabelsMis.Domain.Enums.Carrier.Ups, carrierCost: 24.44m, lines: [order.ShipLines()[1]]);
        (await InvoiceShippingAsync(invoice.Id)).Should().Be(56.66m, "$20 (minimum) + $36.66");

        await SetOverrideAsync(invoice.Id, 30m);
        var under = (await WithInvoicesAsync(i => i.GetDetailAsync(invoice.Id)))!;
        under.Invoice.ShippingAmount.Should().Be(40m, "two UPS shipments: two minimums, whatever is typed");
        under.Shipping!.UpsMinimum.Should().Be(40m);
        under.Shipping.MinimumApplied.Should().BeTrue();
        under.Shipping.AutomaticAmount.Should().Be(56.66m);

        await SetOverrideAsync(invoice.Id, 45m);
        (await InvoiceShippingAsync(invoice.Id)).Should().Be(45m, "above the minimums Accounting may match a quote under the billed sum");
    }

    [Fact]
    public async Task InvoiceOverride_MixedUpsAndFedExShipments_FloorIsOneMinimumPerUpsShipment()
    {
        await SetBillingAsync(multiplier: 1.5m, upsMinimum: 20m);
        var order = await SeedOrderAsync(ShippingMethodType.Carrier, 300, 200);
        var invoice = await WithInvoicesAsync(invoices => invoices.CreateFromSalesOrderAsync(order.OrderId));
        await RecordByHandAsync(order, LabelsMis.Domain.Enums.Carrier.Ups, carrierCost: 8.35m, lines: [order.ShipLines()[0]]);
        await RecordByHandAsync(order, LabelsMis.Domain.Enums.Carrier.Fedex, carrierCost: 8.35m, lines: [order.ShipLines()[1]]);
        (await InvoiceShippingAsync(invoice.Id)).Should().Be(32.53m, "$20 (UPS minimum) + $12.53 (FedEx, no minimum)");

        await SetOverrideAsync(invoice.Id, 15m);
        var detail = (await WithInvoicesAsync(i => i.GetDetailAsync(invoice.Id)))!;
        detail.Invoice.ShippingAmount.Should().Be(20m, "one UPS shipment: one minimum; the FedEx shipment adds none");
        detail.Shipping!.UpsMinimum.Should().Be(20m);

        await SetOverrideAsync(invoice.Id, 25m);
        (await InvoiceShippingAsync(invoice.Id)).Should().Be(25m);
    }

    [Fact]
    public async Task UnshippedOrderOnAUpsMethod_QuoteUnderTheMinimum_IsInvoicedAtTheMinimum_UntilAShipmentDecides()
    {
        await SetBillingAsync(multiplier: 1.5m, upsMinimum: 20m);
        // Quoted $10 on a UPS Ground order: a bill-before-ship invoice can't go out under the minimum.
        var order = await SeedOrderAsync(ShippingMethodType.Carrier, LabelsMis.Domain.Enums.Carrier.Ups, 10m, 500);

        var invoice = await WithInvoicesAsync(invoices => invoices.CreateFromSalesOrderAsync(order.OrderId));
        await WithInvoicesAsync(async invoices => { await invoices.SetBillBeforeShipAsync(invoice.Id, true); return 0; });

        var quoted = (await WithInvoicesAsync(i => i.GetDetailAsync(invoice.Id)))!;
        quoted.Invoice.ShippingAmount.Should().Be(20m);
        quoted.Invoice.Total.Should().Be(quoted.Invoice.Subtotal + quoted.Invoice.TaxAmount + 20m);
        quoted.Shipping!.Source.Should().Be(InvoiceShippingSource.Quote);
        quoted.Shipping.MinimumApplied.Should().BeTrue();
        quoted.Shipping.AmountBeforeMinimum.Should().Be(10m);

        // An override under it before shipping is raised too.
        await SetOverrideAsync(invoice.Id, 5m);
        (await InvoiceShippingAsync(invoice.Id)).Should().Be(20m);
        await SetOverrideAsync(invoice.Id, null);

        // Once it ships, the shipment's billed shipping takes over (here above the floor).
        await RecordByHandAsync(order, LabelsMis.Domain.Enums.Carrier.Ups, carrierCost: 30m);
        var shipped = (await WithInvoicesAsync(i => i.GetDetailAsync(invoice.Id)))!;
        shipped.Invoice.ShippingAmount.Should().Be(45m);
        shipped.Shipping!.Source.Should().Be(InvoiceShippingSource.Shipments);
        shipped.Shipping.MinimumApplied.Should().BeFalse();
    }

    [Fact]
    public async Task UnshippedOrderOnAUpsMethod_QuoteAtOrAboveTheMinimum_Stands()
    {
        await SetBillingAsync(multiplier: 1.5m, upsMinimum: 20m);
        var at = await SeedOrderAsync(ShippingMethodType.Carrier, LabelsMis.Domain.Enums.Carrier.Ups, 20m, 500);
        var above = await SeedOrderAsync(ShippingMethodType.Carrier, LabelsMis.Domain.Enums.Carrier.Ups, 35m, 500);

        var atInvoice = await WithInvoicesAsync(invoices => invoices.CreateFromSalesOrderAsync(at.OrderId));
        var aboveInvoice = await WithInvoicesAsync(invoices => invoices.CreateFromSalesOrderAsync(above.OrderId));

        atInvoice.ShippingAmount.Should().Be(20m);
        (await WithInvoicesAsync(i => i.GetDetailAsync(atInvoice.Id)))!.Shipping!.MinimumApplied.Should().BeFalse();
        aboveInvoice.ShippingAmount.Should().Be(35m);
    }

    [Fact]
    public async Task NonUpsOrders_AreNotFloored_BeforeOrAfterShipping()
    {
        await SetBillingAsync(multiplier: 1.5m, upsMinimum: 20m);
        var fedex = await SeedOrderAsync(ShippingMethodType.Carrier, LabelsMis.Domain.Enums.Carrier.Fedex, 10m, 500);
        var noCarrier = await SeedOrderAsync(ShippingMethodType.Carrier, null, 10m, 500);
        var pickup = await SeedOrderAsync(ShippingMethodType.Pickup, 500);

        var fedexInvoice = await WithInvoicesAsync(invoices => invoices.CreateFromSalesOrderAsync(fedex.OrderId));
        var noCarrierInvoice = await WithInvoicesAsync(invoices => invoices.CreateFromSalesOrderAsync(noCarrier.OrderId));
        var pickupInvoice = await WithInvoicesAsync(invoices => invoices.CreateFromSalesOrderAsync(pickup.OrderId));

        fedexInvoice.ShippingAmount.Should().Be(10m, "the minimum is UPS-only");
        noCarrierInvoice.ShippingAmount.Should().Be(10m, "a carrier method that names no carrier does not say UPS");
        pickupInvoice.ShippingAmount.Should().Be(0m);

        // Overrides on them, $0 included, stand.
        await SetOverrideAsync(fedexInvoice.Id, 0m);
        await SetOverrideAsync(pickupInvoice.Id, 0m);
        (await InvoiceShippingAsync(fedexInvoice.Id)).Should().Be(0m);
        (await InvoiceShippingAsync(pickupInvoice.Id)).Should().Be(0m);

        // Shipped FedEx: cost × multiplier, no floor.
        await SetOverrideAsync(fedexInvoice.Id, null);
        await RecordByHandAsync(fedex, LabelsMis.Domain.Enums.Carrier.Fedex, carrierCost: 8.35m);
        (await InvoiceShippingAsync(fedexInvoice.Id)).Should().Be(12.53m);
    }

    [Fact]
    public async Task UnknownCost_UpsShipmentPending_HoldsTheMinimum_ThenFollowsTheCost()
    {
        await SetBillingAsync(multiplier: 1.5m, upsMinimum: 20m);
        var order = await SeedOrderAsync(ShippingMethodType.Carrier, LabelsMis.Domain.Enums.Carrier.Ups, 10m, 500);
        var invoice = await WithInvoicesAsync(invoices => invoices.CreateFromSalesOrderAsync(order.OrderId));

        var shipment = await RecordByHandAsync(order, LabelsMis.Domain.Enums.Carrier.Ups, carrierCost: null);
        var pending = (await WithInvoicesAsync(i => i.GetDetailAsync(invoice.Id)))!;
        pending.Shipping!.IsPending.Should().BeTrue("nothing is billed for the shipment until its cost is known");
        pending.Invoice.ShippingAmount.Should().Be(20m, "but the invoice never shows less than the minimum meanwhile");

        await WithShipmentsAsync(async shipments => { await shipments.SetCarrierCostAsync(shipment.Id, 24.44m); return 0; });
        (await InvoiceShippingAsync(invoice.Id)).Should().Be(36.66m);
    }

    [Fact]
    public async Task MinimumOff_OverrideOfZero_AndALowQuote_Stand()
    {
        await SetBillingAsync(multiplier: 1.5m, upsMinimum: 0m);
        try
        {
            var order = await SeedOrderAsync(ShippingMethodType.Carrier, LabelsMis.Domain.Enums.Carrier.Ups, 10m, 500);
            var invoice = await WithInvoicesAsync(invoices => invoices.CreateFromSalesOrderAsync(order.OrderId));
            invoice.ShippingAmount.Should().Be(10m);

            await RecordByHandAsync(order, LabelsMis.Domain.Enums.Carrier.Ups, carrierCost: 8.35m);
            (await InvoiceShippingAsync(invoice.Id)).Should().Be(12.53m);
            await SetOverrideAsync(invoice.Id, 0m);
            var detail = (await WithInvoicesAsync(i => i.GetDetailAsync(invoice.Id)))!;
            detail.Invoice.ShippingAmount.Should().Be(0m);
            detail.Shipping!.UpsMinimum.Should().Be(0m);
        }
        finally
        {
            await SetBillingAsync(multiplier: 1.5m, upsMinimum: ShippingBillingSettings.DefaultUpsMinimumCharge);
        }
    }

    [Fact]
    public async Task DraftWrittenUnderTheMinimum_IsRaisedWhenLookedAt_ASentInvoiceIsNot()
    {
        // A draft from before the minimum reached quotes (made here with the minimum off) ...
        await SetBillingAsync(multiplier: 1.5m, upsMinimum: 0m);
        LabelsMis.Domain.Entities.Invoice draft;
        LabelsMis.Domain.Entities.Invoice sent;
        try
        {
            var draftOrder = await SeedOrderAsync(ShippingMethodType.Carrier, LabelsMis.Domain.Enums.Carrier.Ups, 10m, 500);
            var sentOrder = await SeedOrderAsync(ShippingMethodType.Carrier, LabelsMis.Domain.Enums.Carrier.Ups, 10m, 500);
            draft = await WithInvoicesAsync(invoices => invoices.CreateFromSalesOrderAsync(draftOrder.OrderId));
            sent = await WithInvoicesAsync(invoices => invoices.CreateFromSalesOrderAsync(sentOrder.OrderId));
            draft.ShippingAmount.Should().Be(10m);
            await InDbAsync(async db =>
            {
                var tracked = await db.Invoices.SingleAsync(i => i.Id == sent.Id);
                tracked.MarkSent(null, TestUserId, DateTime.UtcNow);
                await db.SaveChangesAsync();
            });
        }
        finally
        {
            await SetBillingAsync(multiplier: 1.5m, upsMinimum: ShippingBillingSettings.DefaultUpsMinimumCharge);
        }

        // ... is raised the moment it is opened (the page, the PDF, the email all go through here) ...
        var before = await InvoiceShippingAsync(draft.Id);
        before.Should().Be(10m, "nothing has looked at it since the minimum came on");
        var opened = (await WithInvoicesAsync(i => i.GetDetailAsync(draft.Id)))!;
        opened.Invoice.ShippingAmount.Should().Be(20m);
        opened.Invoice.Total.Should().Be(opened.Invoice.Subtotal + opened.Invoice.TaxAmount + 20m);
        opened.Invoice.BalanceDue.Should().Be(opened.Invoice.Total);
        (await InvoiceShippingAsync(draft.Id)).Should().Be(20m, "and the raise is saved, not just shown");
        (await WithInvoicesAsync(i => i.RefreshDraftShippingAsync(draft.Id))).Outcome.Should().Be(InvoiceSyncOutcome.Updated);

        // ... while a sent invoice keeps what it went out with.
        var sentDetail = (await WithInvoicesAsync(i => i.GetDetailAsync(sent.Id)))!;
        sentDetail.Invoice.ShippingAmount.Should().Be(10m, "sent, paid and exported invoices are never rewritten");
        (await WithInvoicesAsync(i => i.RefreshDraftShippingAsync(sent.Id))).Outcome.Should().Be(InvoiceSyncOutcome.SkippedSent);
        (await InvoiceShippingAsync(sent.Id)).Should().Be(10m);
    }

    [Fact]
    public async Task DraftWrittenUnderTheMinimum_IsRaisedBeforeItIsMarkedExported_ThenFrozen()
    {
        await SetBillingAsync(multiplier: 1.5m, upsMinimum: 0m);
        LabelsMis.Domain.Entities.Invoice draft;
        try
        {
            var order = await SeedOrderAsync(ShippingMethodType.Carrier, LabelsMis.Domain.Enums.Carrier.Ups, 10m, 500);
            draft = await WithInvoicesAsync(invoices => invoices.CreateFromSalesOrderAsync(order.OrderId));
            draft.ShippingAmount.Should().Be(10m);
        }
        finally
        {
            await SetBillingAsync(multiplier: 1.5m, upsMinimum: ShippingBillingSettings.DefaultUpsMinimumCharge);
        }

        // Marked exported by hand (keyed into QuickBooks from the list, "export anyway" past the unshipped blocker).
        await WithInvoicesAsync(i => i.MarkOneExportedAsync(draft.Id, exportAnyway: true));

        var frozen = await InDbAsync(db => db.Invoices.AsNoTracking().SingleAsync(i => i.Id == draft.Id));
        frozen.ShippingAmount.Should().Be(20m, "it was raised to the minimum before being frozen");
        frozen.Total.Should().Be(frozen.Subtotal + frozen.TaxAmount + 20m);
        frozen.QbExportedAt.Should().NotBeNull();
        (await WithInvoicesAsync(i => i.RefreshDraftShippingAsync(draft.Id))).Outcome.Should().Be(InvoiceSyncOutcome.SkippedExported);
    }

    private Task SetOverrideAsync(Guid invoiceId, decimal? amount) =>
        WithInvoicesAsync(async invoices => { await invoices.SetShippingOverrideAsync(invoiceId, amount); return 0; });

    /// <summary>Every text run on every page of the PDF, in content order, joined with spaces.</summary>
    private static string PdfTextOf(byte[] bytes)
    {
        using var pdf = FrontEndSuite.PdfPlatform.Document.PdfDocument.Load(bytes);
        var collector = new TextCollector();
        var processor = new FrontEndSuite.PdfPlatform.Parsing.ContentStreamProcessor(collector);
        foreach (var page in pdf.Pages)
        {
            processor.ProcessPage(page);
        }

        return string.Join(" ", collector.Runs);
    }

    private sealed class TextCollector : FrontEndSuite.PdfPlatform.Parsing.IContentListener
    {
        public List<string> Runs { get; } = [];

        public void OnText(FrontEndSuite.PdfPlatform.Parsing.TextRenderEvent e) => Runs.Add(e.Text);
    }

    [Fact]
    public async Task SeededUpsServiceMethods_AreThere_AndTheOrdersMethodServiceReachesRecordShipment()
    {
        // The test database is only migrated (never seeded), so the migration's data step has nothing
        // to copy from; CreateDefaults is what a fresh install gets.
        var defaults = LabelsMis.Domain.Entities.ShippingMethod.CreateDefaults(TestUserId, DateTime.UtcNow).ToList();
        defaults.Where(m => m.Carrier == LabelsMis.Domain.Enums.Carrier.Ups).Select(m => m.UpsServiceCode)
            .Should().Equal("GND", "3DS", "2DA", "2DM", "1DP", "1DA", "1DM");

        var methodId = Guid.NewGuid();
        var suffix = Guid.NewGuid().ToString("N")[..6];
        await InDbAsync(async db =>
        {
            db.ShippingMethods.Add(LabelsMis.Domain.Entities.ShippingMethod.Create(
                methodId, $"UPS Next Day Air {suffix}", ShippingMethodType.Carrier, 35m, true, TestUserId, DateTime.UtcNow,
                carrier: LabelsMis.Domain.Enums.Carrier.Ups, upsServiceCode: "1DA"));
            await db.SaveChangesAsync();
        });
        var order = await SeedOrderAsync(ShippingMethodType.Carrier, 500);
        await InDbAsync(async db =>
        {
            await db.SalesOrders.Where(o => o.Id == order.OrderId)
                .ExecuteUpdateAsync(s => s.SetProperty(o => o.ShippingMethodId, methodId));
        });

        var view = await WithShipmentsAsync(s => s.GetOrderForManualShipmentAsync(order.OrderId));

        view!.ShippingMethodCarrier.Should().Be(LabelsMis.Domain.Enums.Carrier.Ups);
        view.ShippingMethodUpsServiceCode.Should().Be("1DA");
        var saved = await InDbAsync(db => db.ShippingMethods.AsNoTracking().SingleAsync(m => m.Id == methodId));
        saved.UpsServiceCode.Should().Be("1DA");
    }

    private Task SetBillingAsync(decimal multiplier, decimal upsMinimum) =>
        InRequestAsync(async services =>
        {
            var general = services.GetRequiredService<GeneralSettingsService>();
            var current = await general.GetOrCreateAsync();
            await general.UpdateShippingBillingAsync(current.LocalDeliveryFee, multiplier, upsMinimum);
        });

    /// <param name="packageCosts">One package per cost (default: a single package with no cost of its own).</param>
    /// <param name="lines">Which order lines ship (default: all of them).</param>
    private Task<LabelsMis.Domain.Entities.Shipment> RecordByHandAsync(
        SeededOrder order, LabelsMis.Domain.Enums.Carrier carrier, decimal? carrierCost, decimal[]? packageCosts = null,
        IReadOnlyList<ManualShipmentLineInput>? lines = null) =>
        WithShipmentsAsync(shipments => shipments.CreateManualShipmentAsync(
            order.OrderId,
            new ManualShipmentInput(
                new DateOnly(2026, 12, 16),
                carrier,
                CustomerAddress,
                lines ?? order.ShipLines(),
                (packageCosts ?? [0m])
                    .Select(cost => new ManualPackageInput(1m, 12m, 10m, 8m, 0m, $"1Z999AA1{Guid.NewGuid().ToString("N")[..10].ToUpperInvariant()}", cost))
                    .ToList(),
                carrierCost)));

    private Task<decimal> InvoiceShippingAsync(Guid invoiceId) =>
        InDbAsync(db => db.Invoices.AsNoTracking().Where(i => i.Id == invoiceId).Select(i => i.ShippingAmount).SingleAsync());
}
