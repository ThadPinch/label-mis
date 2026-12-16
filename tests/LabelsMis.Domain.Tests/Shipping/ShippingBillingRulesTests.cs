using LabelsMis.Domain.Entities;
using LabelsMis.Domain.Enums;
using LabelsMis.Domain.Shipping;

namespace LabelsMis.Domain.Tests.Shipping;

public class ShippingBillingRulesTests
{
    private static readonly ShippingBillingSettings Settings = ShippingBillingSettings.Default;

    [Theory]
    [InlineData(ShippingMethodType.Pickup, null, 0d)]
    [InlineData(ShippingMethodType.Pickup, 40d, 0d)]
    [InlineData(ShippingMethodType.CustomerAccount, null, 0d)]
    [InlineData(ShippingMethodType.CustomerAccount, 40d, 0d)]
    [InlineData(ShippingMethodType.Delivery, null, 25d)]
    [InlineData(ShippingMethodType.Delivery, 12d, 25d)]
    [InlineData(ShippingMethodType.Carrier, 20d, 30d)]
    public void BilledShipping_FollowsSabrinasRules(ShippingMethodType type, double? carrierCost, double expected)
    {
        ShippingBillingRules.BilledShipping(type, Carrier.Fedex, (decimal?)carrierCost, Settings).Should().Be((decimal)expected);
    }

    [Fact]
    public void BilledShipping_CarrierWithoutCost_IsPending()
    {
        ShippingBillingRules.BilledShipping(ShippingMethodType.Carrier, Carrier.Fedex, null, Settings).Should().BeNull();
    }

    [Fact]
    public void BilledShipping_NoMethodOnTheOrder_IsTreatedAsACarrierShipment()
    {
        ShippingBillingRules.BilledShipping(null, Carrier.Fedex, 20m, Settings).Should().Be(30m);
        ShippingBillingRules.BilledShipping(null, Carrier.Fedex, null, Settings).Should().BeNull();
    }

    [Fact]
    public void BilledShipping_RoundsToCents()
    {
        // 13.37 × 1.5 = 20.055 → 20.06 (half away from zero)
        ShippingBillingRules.BilledShipping(ShippingMethodType.Carrier, Carrier.Fedex, 13.37m, Settings).Should().Be(20.06m);
    }

    [Fact]
    public void BilledShipping_UsesTheShopsSettings()
    {
        var custom = new ShippingBillingSettings(LocalDeliveryFee: 30m, CarrierCostMultiplier: 1.25m);

        ShippingBillingRules.BilledShipping(ShippingMethodType.Delivery, Carrier.Fedex, null, custom).Should().Be(30m);
        ShippingBillingRules.BilledShipping(ShippingMethodType.Carrier, Carrier.Fedex, 20m, custom).Should().Be(25m);
    }

    // Hey Lucky (2026-12-16): a UPS shipment bills at least $20.

    [Theory]
    [InlineData(8.35d, 20d)]     // production Ground rate: 8.35 × 1.5 = 12.53 → the minimum
    [InlineData(13.33d, 20d)]    // 13.33 × 1.5 = 19.995 → 20.00, exactly the floor
    [InlineData(13.34d, 20.01d)] // 13.34 × 1.5 = 20.01, just above the floor
    [InlineData(24.44d, 36.66d)] // Next Day Air: well above the floor, multiplier untouched
    [InlineData(0d, 20d)]        // a known $0 cost still bills the minimum
    public void BilledShipping_UpsCarrierShipment_BillsAtLeastTheMinimum(double carrierCost, double expected)
    {
        ShippingBillingRules.BilledShipping(ShippingMethodType.Carrier, Carrier.Ups, (decimal)carrierCost, Settings)
            .Should().Be((decimal)expected);
    }

    [Fact]
    public void BilledShipping_UpsWithNoMethodOnTheOrder_BillsAtLeastTheMinimum()
    {
        ShippingBillingRules.BilledShipping(null, Carrier.Ups, 8.35m, Settings).Should().Be(20m);
    }

    [Fact]
    public void BilledShipping_UpsWithoutCost_StaysPending()
    {
        ShippingBillingRules.BilledShipping(ShippingMethodType.Carrier, Carrier.Ups, null, Settings).Should().BeNull();
    }

    [Theory]
    [InlineData(Carrier.Fedex)]
    [InlineData(Carrier.Usps)]
    [InlineData(Carrier.Dhl)]
    [InlineData(Carrier.Other)]
    [InlineData(null)]
    public void BilledShipping_OtherCarriers_HaveNoMinimum(Carrier? carrier)
    {
        ShippingBillingRules.BilledShipping(ShippingMethodType.Carrier, carrier, 8.35m, Settings).Should().Be(12.53m);
    }

    [Theory]
    [InlineData(ShippingMethodType.Pickup, 0d)]
    [InlineData(ShippingMethodType.CustomerAccount, 0d)]
    [InlineData(ShippingMethodType.Delivery, 25d)]
    public void BilledShipping_UpsMinimum_DoesNotTouchHandOffsOrDelivery(ShippingMethodType type, double expected)
    {
        ShippingBillingRules.BilledShipping(type, Carrier.Ups, 8.35m, Settings).Should().Be((decimal)expected);
    }

    [Fact]
    public void BilledShipping_UpsMinimumOfZero_TurnsTheMinimumOff()
    {
        var none = Settings with { UpsMinimumCharge = 0m };

        ShippingBillingRules.BilledShipping(ShippingMethodType.Carrier, Carrier.Ups, 8.35m, none).Should().Be(12.53m);
    }

    [Fact]
    public void BilledShipping_UpsMinimum_UsesTheShopsSetting()
    {
        var custom = Settings with { UpsMinimumCharge = 25m };

        ShippingBillingRules.BilledShipping(ShippingMethodType.Carrier, Carrier.Ups, 8.35m, custom).Should().Be(25m);
        ShippingBillingRules.BilledShipping(ShippingMethodType.Carrier, Carrier.Ups, 20m, custom).Should().Be(30m);
    }

    [Theory]
    [InlineData(ShippingMethodType.Carrier, Carrier.Ups, 8.35d, true)]
    [InlineData(null, Carrier.Ups, 8.35d, true)]
    [InlineData(ShippingMethodType.Carrier, Carrier.Ups, 13.33d, false)] // lands exactly on the floor
    [InlineData(ShippingMethodType.Carrier, Carrier.Ups, 24.44d, false)]
    [InlineData(ShippingMethodType.Carrier, Carrier.Ups, null, false)]
    [InlineData(ShippingMethodType.Carrier, Carrier.Fedex, 8.35d, false)]
    [InlineData(ShippingMethodType.Pickup, Carrier.Ups, 8.35d, false)]
    public void UpsMinimumApplies_SaysWhenTheFloorIsWhatIsBilled(
        ShippingMethodType? type, Carrier carrier, double? carrierCost, bool expected)
    {
        ShippingBillingRules.UpsMinimumApplies(type, carrier, (decimal?)carrierCost, Settings).Should().Be(expected);
    }

    [Fact]
    public void Describe_CarrierRule_NamesTheUpsMinimum()
    {
        ShippingBillingRules.Describe(ShippingMethodType.Carrier, Settings).Should().Be("Carrier cost × 1.5, UPS at least $20.00");
        ShippingBillingRules.Describe(ShippingMethodType.Carrier, Settings with { UpsMinimumCharge = 0m }).Should().Be("Carrier cost × 1.5");
    }

    [Fact]
    public void GeneralSettings_DefaultsToTwentyFiveOnePointFiveAndATwentyDollarUpsMinimum()
    {
        var settings = GeneralSettings.CreateDefault(Guid.NewGuid(), DateTime.UtcNow);

        settings.ShippingBilling.Should().Be(new ShippingBillingSettings(25m, 1.5m, 20m));
    }

    [Fact]
    public void GeneralSettings_UpdateShippingBilling_SavesTheUpsMinimum()
    {
        var settings = GeneralSettings.CreateDefault(Guid.NewGuid(), DateTime.UtcNow);

        settings.UpdateShippingBilling(25m, 1.5m, 0m, Guid.NewGuid(), DateTime.UtcNow);

        settings.UpsMinimumCharge.Should().Be(0m);
        settings.ShippingBilling.UpsMinimumCharge.Should().Be(0m);
    }

    [Theory]
    [InlineData(-1, 1.5, 20)]
    [InlineData(25, -0.1, 20)]
    [InlineData(25, 10.5, 20)]
    [InlineData(25, 1.5, -1)]
    [InlineData(25, 1.5, 10001)]
    public void GeneralSettings_UpdateShippingBilling_RejectsOutOfRange(double fee, double multiplier, double minimum)
    {
        var settings = GeneralSettings.CreateDefault(Guid.NewGuid(), DateTime.UtcNow);

        var act = () => settings.UpdateShippingBilling((decimal)fee, (decimal)multiplier, (decimal)minimum, Guid.NewGuid(), DateTime.UtcNow);

        act.Should().Throw<ArgumentOutOfRangeException>();
    }
}
