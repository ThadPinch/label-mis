using LabelsMis.Domain.Carriers;
using LabelsMis.Domain.Entities;
using LabelsMis.Domain.Enums;
using LabelsMis.Domain.Shipping;
using LabelsMis.Domain.ValueObjects;

namespace LabelsMis.Domain.Tests.Entities;

public class ShipmentBillingTests
{
    private static readonly Guid UserId = Guid.NewGuid();
    private static readonly DateTime Now = new(2026, 11, 1, 12, 0, 0, DateTimeKind.Utc);
    private static readonly ShippingBillingSettings Settings = ShippingBillingSettings.Default;

    [Fact]
    public void CreatePending_CarrierCost_IsStoredAndDefaultsToUnknown()
    {
        Pending(carrierCost: 20m).CarrierCost.Should().Be(20m);
        Pending().CarrierCost.Should().BeNull();
        Pending().BilledShipping.Should().BeNull("billed shipping is derived once the method is applied");
    }

    [Fact]
    public void SetCarrierCost_OnFedexShipment_Bills20As30()
    {
        var shipment = Pending();

        shipment.SetCarrierCost(20m, ShippingMethodType.Carrier, Settings, UserId, Now);

        shipment.CarrierCost.Should().Be(20m);
        shipment.BilledShipping.Should().Be(30m);
    }

    [Fact]
    public void SetCarrierCost_Cleared_BilledShippingBackToPending()
    {
        var shipment = Pending();
        shipment.SetCarrierCost(20m, ShippingMethodType.Carrier, Settings, UserId, Now);

        shipment.SetCarrierCost(null, ShippingMethodType.Carrier, Settings, UserId, Now);

        shipment.CarrierCost.Should().BeNull();
        shipment.BilledShipping.Should().BeNull();
    }

    [Fact]
    public void ComputeBilledShipping_PickupIgnoresAnyCarrierCost()
    {
        var shipment = Pending(carrierCost: 18m);

        shipment.ComputeBilledShipping(ShippingMethodType.Pickup, Settings);

        shipment.BilledShipping.Should().Be(0m);
    }

    [Fact]
    public void SetCarrierCost_Negative_Throws()
    {
        var act = () => Pending().SetCarrierCost(-1m, ShippingMethodType.Carrier, Settings, UserId, Now);

        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void SetCarrierCost_OnUpsShipment_BillsAtLeastTheUpsMinimum()
    {
        var shipment = Pending(Carrier.Ups);

        shipment.SetCarrierCost(8.35m, ShippingMethodType.Carrier, Settings, UserId, Now);

        shipment.BilledShipping.Should().Be(20m);
        shipment.BillsUpsMinimum(ShippingMethodType.Carrier, Settings).Should().BeTrue();
    }

    [Fact]
    public void SetCarrierCost_OnUpsShipmentAboveTheFloor_BillsCostTimesMultiplier()
    {
        var shipment = Pending(Carrier.Ups);

        shipment.SetCarrierCost(24.44m, ShippingMethodType.Carrier, Settings, UserId, Now);

        shipment.BilledShipping.Should().Be(36.66m);
        shipment.BillsUpsMinimum(ShippingMethodType.Carrier, Settings).Should().BeFalse();
    }

    [Fact]
    public void SetCarrierCost_OnFedexShipmentBelowTheUpsFloor_HasNoMinimum()
    {
        var shipment = Pending(Carrier.Fedex);

        shipment.SetCarrierCost(8.35m, ShippingMethodType.Carrier, Settings, UserId, Now);

        shipment.BilledShipping.Should().Be(12.53m);
        shipment.BillsUpsMinimum(ShippingMethodType.Carrier, Settings).Should().BeFalse();
    }

    [Fact]
    public void SetCarrierCost_OnUpsShipmentWithTwoPackages_BillsOneMinimumNotOnePerPackage()
    {
        // The minimum is per shipment, not per box: a multi-package UPS shipment has one carrier
        // cost and gets one floor. (Two separate shipments each get their own.)
        var shipment = Pending(Carrier.Ups);
        shipment.AddPackage(ShipmentPackage.Create(Guid.NewGuid(), shipment.Id, 1, 1m, 0m, 0m, 0m, 0m, UserId, Now));
        shipment.AddPackage(ShipmentPackage.Create(Guid.NewGuid(), shipment.Id, 2, 1m, 0m, 0m, 0m, 0m, UserId, Now));

        shipment.SetCarrierCost(12m, ShippingMethodType.Carrier, Settings, UserId, Now);

        shipment.Packages.Should().HaveCount(2);
        shipment.BilledShipping.Should().Be(20m, "12 × 1.5 = 18 is under the floor once; two packages do not make two minimums");
    }

    [Fact]
    public void StartLabelPurchase_MakesTheShipmentUps_SoItsBilledShippingGetsTheMinimum()
    {
        // A label bought through LabelShop is always UPS, whatever carrier the pending shipment said.
        var shipment = Pending(Carrier.Fedex);
        shipment.AddPackage(ShipmentPackage.Create(Guid.NewGuid(), shipment.Id, 1, 1m, 0m, 0m, 0m, 0m, UserId, Now));

        shipment.StartLabelPurchase(
            CarrierEnvironment.Production, "Q1", "O1", "GND", "UPS Ground", new CarrierBillTo("22K76G", "85001"),
            8.35m, null, null, false, UserId, Now);
        shipment.ComputeBilledShipping(ShippingMethodType.Carrier, Settings);

        shipment.Carrier.Should().Be(Carrier.Ups);
        shipment.BilledShipping.Should().Be(20m);
    }

    [Fact]
    public void ComputeBilledShipping_UpsOnCustomerAccountMethod_StillBillsNothing()
    {
        var shipment = Pending(Carrier.Ups, carrierCost: 8.35m);

        shipment.ComputeBilledShipping(ShippingMethodType.CustomerAccount, Settings);

        shipment.BilledShipping.Should().Be(0m);
    }

    internal static Shipment Pending(decimal? carrierCost = null) => Pending(Carrier.Fedex, carrierCost);

    internal static Shipment Pending(Carrier carrier, decimal? carrierCost = null) => Shipment.CreatePending(
        Guid.NewGuid(), "SHP-2026-00099", Guid.NewGuid(), DateOnly.FromDateTime(Now),
        carrier, null, null, ShippingAddress.Empty, ShippingAddress.Empty, null,
        0m, BillingType.Sender, null, UserId, Now, carrierCost);
}
