using LabelsMis.Domain.Enums;
using LabelsMis.Domain.Shipping;
using LabelsMis.Domain.ValueObjects;
using LabelsMis.Web.Services.Carriers;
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
    public async Task InvoiceOverride_StillWins_ButSaysWhatTheShipmentsWouldBill()
    {
        await SetBillingAsync(multiplier: 1.5m, upsMinimum: 20m);
        var order = await SeedOrderAsync(ShippingMethodType.Carrier, 500);
        var invoice = await WithInvoicesAsync(invoices => invoices.CreateFromSalesOrderAsync(order.OrderId));
        await RecordByHandAsync(order, LabelsMis.Domain.Enums.Carrier.Ups, carrierCost: 8.35m);
        (await InvoiceShippingAsync(invoice.Id)).Should().Be(20m);

        await WithInvoicesAsync(async invoices => { await invoices.SetShippingOverrideAsync(invoice.Id, 12.53m); return 0; });

        var detail = (await WithInvoicesAsync(i => i.GetDetailAsync(invoice.Id)))!;
        detail.Invoice.ShippingAmount.Should().Be(12.53m, "a shipping amount set by hand is deliberate and wins");
        detail.Shipping!.Source.Should().Be(InvoiceShippingSource.Manual);
        detail.Shipping.AutomaticAmount.Should().Be(20m, "the page can say the override departs from the UPS minimum");
        detail.Shipping.OverridesAutomatic.Should().BeTrue();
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
    private Task<LabelsMis.Domain.Entities.Shipment> RecordByHandAsync(
        SeededOrder order, LabelsMis.Domain.Enums.Carrier carrier, decimal? carrierCost, decimal[]? packageCosts = null) =>
        WithShipmentsAsync(shipments => shipments.CreateManualShipmentAsync(
            order.OrderId,
            new ManualShipmentInput(
                new DateOnly(2026, 12, 16),
                carrier,
                CustomerAddress,
                order.ShipLines(),
                (packageCosts ?? [0m])
                    .Select(cost => new ManualPackageInput(1m, 12m, 10m, 8m, 0m, $"1Z999AA1{Guid.NewGuid().ToString("N")[..10].ToUpperInvariant()}", cost))
                    .ToList(),
                carrierCost)));

    private Task<decimal> InvoiceShippingAsync(Guid invoiceId) =>
        InDbAsync(db => db.Invoices.AsNoTracking().Where(i => i.Id == invoiceId).Select(i => i.ShippingAmount).SingleAsync());
}
