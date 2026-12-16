using LabelsMis.Domain.Carriers;
using LabelsMis.Domain.Entities;
using LabelsMis.Domain.Enums;

namespace LabelsMis.Domain.Tests.Entities;

public class ShippingMethodTests
{
    private static readonly Guid UserId = Guid.NewGuid();

    [Fact]
    public void CreateDefaults_SeedsCustomerAccountAndFedexNotes()
    {
        var defaults = ShippingMethod.CreateDefaults(UserId, DateTime.UtcNow).ToList();

        defaults.Select(m => m.Id).Take(4).Should().Equal(
            ShippingMethod.PickupId, ShippingMethod.DeliveryId, ShippingMethod.FedexId, ShippingMethod.CustomerAccountId);
        defaults.Single(m => m.Id == ShippingMethod.CustomerAccountId).Should().Match<ShippingMethod>(m =>
            m.Name == "Customer account"
            && m.MethodType == ShippingMethodType.CustomerAccount
            && m.Price == 0m
            && m.Notes == "Knight Transportation — bills to customer, $0");
        defaults.Single(m => m.Id == ShippingMethod.FedexId).Notes
            .Should().Be("estimate — replaced by actual × markup at shipment");
    }

    [Fact]
    public void Update_BlankNotes_StoredAsNull()
    {
        var method = ShippingMethod.Create(Guid.NewGuid(), "Courier", ShippingMethodType.Delivery, 25m, true, UserId,
            DateTime.UtcNow, "  flat fee  ");
        method.Notes.Should().Be("flat fee");

        method.Update("Courier", ShippingMethodType.Delivery, 25m, true, false, "   ", null, UserId, DateTime.UtcNow);

        method.Notes.Should().BeNull();
    }

    [Fact]
    public void CreateDefaults_OnlyCarrierMethodsNeedAShipmentRecord()
    {
        var defaults = ShippingMethod.CreateDefaults(UserId, DateTime.UtcNow).ToList();

        defaults.Where(m => m.RequiresShipmentRecord).Should().OnlyContain(m => m.MethodType == ShippingMethodType.Carrier);
        defaults.Where(m => !m.RequiresShipmentRecord).Select(m => m.Id).Should().Equal(
            ShippingMethod.PickupId, ShippingMethod.DeliveryId, ShippingMethod.CustomerAccountId);
    }

    [Theory]
    [InlineData(ShippingMethodType.Pickup, false)]
    [InlineData(ShippingMethodType.Delivery, false)]
    [InlineData(ShippingMethodType.Carrier, true)]
    [InlineData(ShippingMethodType.CustomerAccount, false)]
    public void Create_WithoutAFlag_DefaultsTheShipmentRecordFromTheType(ShippingMethodType type, bool expected)
    {
        var method = ShippingMethod.Create(Guid.NewGuid(), "M", type, 0m, true, UserId, DateTime.UtcNow);

        method.RequiresShipmentRecord.Should().Be(expected);
    }

    [Fact]
    public void CreateAndUpdate_AnExplicitShipmentRecordFlag_Wins()
    {
        var method = ShippingMethod.Create(Guid.NewGuid(), "UPS", ShippingMethodType.Carrier, 0m, true, UserId,
            DateTime.UtcNow, requiresShipmentRecord: false);
        method.RequiresShipmentRecord.Should().BeFalse();

        method.Update("UPS", ShippingMethodType.Carrier, 0m, true, true, null, null, UserId, DateTime.UtcNow);

        method.RequiresShipmentRecord.Should().BeTrue();
    }

    [Fact]
    public void Create_NotesOverMaxLength_Throws()
    {
        var act = () => ShippingMethod.Create(Guid.NewGuid(), "Courier", ShippingMethodType.Delivery, 25m, true, UserId,
            DateTime.UtcNow, new string('x', ShippingMethod.NotesMaxLength + 1));

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Carrier_IsKeptOnACarrierMethod_AndDroppedOnAnyOther()
    {
        var ups = ShippingMethod.Create(Guid.NewGuid(), "UPS Ground", ShippingMethodType.Carrier, 0m, true, UserId,
            DateTime.UtcNow, carrier: Carrier.Ups);
        ups.Carrier.Should().Be(Carrier.Ups);

        ups.Update("FedEx Ground", ShippingMethodType.Carrier, 0m, true, true, null, Carrier.Fedex, UserId, DateTime.UtcNow);
        ups.Carrier.Should().Be(Carrier.Fedex);

        ups.Update("Will call", ShippingMethodType.Pickup, 0m, false, false, null, Carrier.Fedex, UserId, DateTime.UtcNow);
        ups.Carrier.Should().BeNull("a pickup has no carrier");

        ShippingMethod.Create(Guid.NewGuid(), "Courier", ShippingMethodType.Delivery, 25m, true, UserId, DateTime.UtcNow,
            carrier: Carrier.Ups).Carrier.Should().BeNull();
    }

    [Fact]
    public void SeededMethods_FedExIsFedEx_UpsServicesAreUps_HandOffsHaveNone()
    {
        var seeded = ShippingMethod.CreateDefaults(UserId, DateTime.UtcNow).ToList();

        seeded.Single(m => m.Id == ShippingMethod.FedexId).Carrier.Should().Be(Carrier.Fedex);
        seeded.Where(m => m.UpsServiceCode != null).Should().OnlyContain(m => m.Carrier == Carrier.Ups);
        seeded.Where(m => m.MethodType != ShippingMethodType.Carrier).Should().OnlyContain(m => m.Carrier == null);
    }

    // Hey Lucky (2026-12-16): every UPS service Worldwide Express sells is a shipping method.

    [Fact]
    public void CreateUpsServiceMethods_OnePerDomesticUpsService_InWwexOrder()
    {
        var methods = ShippingMethod.CreateUpsServiceMethods(UserId, DateTime.UtcNow).ToList();

        methods.Select(m => m.UpsServiceCode).Should().Equal("GND", "3DS", "2DA", "2DM", "1DP", "1DA", "1DM");
        methods.Select(m => m.Name).Should().Equal(
            "UPS Ground", "UPS 3 Day Select", "UPS 2nd Day Air", "UPS 2nd Day Air A.M.",
            "UPS Next Day Air Saver", "UPS Next Day Air", "UPS Next Day Air Early");
        methods.Should().OnlyContain(m =>
            m.MethodType == ShippingMethodType.Carrier
            && m.Carrier == Carrier.Ups
            && m.RequiresShipmentRecord
            && m.RequiresAddress
            && m.Price == ShippingMethod.UpsServiceDefaultPrice
            && m.Notes == ShippingMethod.UpsServiceNotes
            && m.IsActive);
    }

    [Fact]
    public void UpsServiceMethodId_IsFixedPerService_AndDistinct()
    {
        ShippingMethod.UpsServiceMethodId("GND").Should().Be(Guid.Parse("22222222-2222-2222-2222-222222222210"));
        ShippingMethod.UpsServiceMethodId("1DM").Should().Be(Guid.Parse("22222222-2222-2222-2222-222222222216"));
        ShippingMethod.UpsServiceMethodId("gnd").Should().Be(ShippingMethod.UpsServiceMethodId("GND"));
        UpsServices.Domestic.Select(s => ShippingMethod.UpsServiceMethodId(s.Code)).Should().OnlyHaveUniqueItems()
            .And.NotContain([ShippingMethod.PickupId, ShippingMethod.DeliveryId, ShippingMethod.FedexId, ShippingMethod.CustomerAccountId]);

        var act = () => ShippingMethod.UpsServiceMethodId("SAVER");
        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void CreateDefaults_IncludesTheUpsServiceMethods_AfterTheFourOriginals()
    {
        var defaults = ShippingMethod.CreateDefaults(UserId, DateTime.UtcNow).ToList();

        defaults.Should().HaveCount(4 + UpsServices.Domestic.Count);
        defaults.Skip(4).Select(m => m.UpsServiceCode).Should().Equal(UpsServices.Domestic.Select(s => s.Code));
        defaults.Select(m => m.Name).Should().OnlyHaveUniqueItems("the name has a unique index");
    }

    [Fact]
    public void UpsServiceCode_IsKeptOnAUpsCarrierMethod_NormalisedAndDroppedElsewhere()
    {
        var method = ShippingMethod.Create(Guid.NewGuid(), "UPS Next Day", ShippingMethodType.Carrier, 0m, true, UserId,
            DateTime.UtcNow, carrier: Carrier.Ups, upsServiceCode: " 1da ");
        method.UpsServiceCode.Should().Be("1DA");

        method.Update("UPS Next Day", ShippingMethodType.Carrier, 0m, true, true, null, Carrier.Ups, UserId, DateTime.UtcNow, "2DA");
        method.UpsServiceCode.Should().Be("2DA");

        method.Update("UPS Next Day", ShippingMethodType.Carrier, 0m, true, true, null, Carrier.Ups, UserId, DateTime.UtcNow, "");
        method.UpsServiceCode.Should().BeNull("blank means any service");

        method.Update("FedEx 2Day", ShippingMethodType.Carrier, 0m, true, true, null, Carrier.Fedex, UserId, DateTime.UtcNow, "2DA");
        method.UpsServiceCode.Should().BeNull("only a UPS method has a UPS service");

        method.Update("UPS not said", ShippingMethodType.Carrier, 0m, true, true, null, null, UserId, DateTime.UtcNow, "2DA");
        method.UpsServiceCode.Should().BeNull("a method whose carrier is not said has no UPS service");

        method.Update("Will call", ShippingMethodType.Pickup, 0m, false, false, null, Carrier.Ups, UserId, DateTime.UtcNow, "GND");
        method.UpsServiceCode.Should().BeNull("a pickup has no carrier");
    }

    [Fact]
    public void UpsServiceCode_UnknownToWorldwideExpress_IsRefused()
    {
        var act = () => ShippingMethod.Create(Guid.NewGuid(), "UPS Ground Saver", ShippingMethodType.Carrier, 0m, true, UserId,
            DateTime.UtcNow, carrier: Carrier.Ups, upsServiceCode: "GNDS");

        act.Should().Throw<ArgumentException>().WithMessage("*GNDS*");
    }

    [Fact]
    public void PreferredRate_TakesTheMethodsService_ThenTheDefault_ThenTheFirst()
    {
        var rates = new[] { new Rate("GND", "cheapest"), new Rate("2DA", "two day"), new Rate("1DA", "next day") };

        RecordShipmentDefaults.PreferredRate(rates, r => r.Code, "1DA", "GND")!.Name.Should().Be("next day");
        RecordShipmentDefaults.PreferredRate(rates, r => r.Code, null, "2DA")!.Name.Should().Be("two day");
        RecordShipmentDefaults.PreferredRate(rates, r => r.Code, "3DS", "2DA")!.Name.Should().Be("two day", "a service not quoted falls back to the default");
        RecordShipmentDefaults.PreferredRate(rates, r => r.Code, "gnd", null)!.Name.Should().Be("cheapest", "codes compare without case");
        RecordShipmentDefaults.PreferredRate(rates, r => r.Code, null, null)!.Name.Should().Be("cheapest");
        RecordShipmentDefaults.PreferredRate(Array.Empty<Rate>(), r => r.Code, "GND", "GND").Should().BeNull();
    }

    private sealed record Rate(string Code, string Name);

    [Theory]
    // method type, the method's carrier, starts on the label, carrier selected for typed tracking
    [InlineData(ShippingMethodType.Carrier, Carrier.Ups, true, Carrier.Ups)]
    [InlineData(ShippingMethodType.Carrier, null, true, Carrier.Ups)]
    [InlineData(ShippingMethodType.Carrier, Carrier.Fedex, false, Carrier.Fedex)]
    [InlineData(ShippingMethodType.Carrier, Carrier.Usps, false, Carrier.Usps)]
    [InlineData(ShippingMethodType.Carrier, Carrier.Dhl, false, Carrier.Dhl)]
    [InlineData(ShippingMethodType.Carrier, Carrier.Other, false, Carrier.Other)]
    [InlineData(null, null, true, Carrier.Ups)]
    [InlineData(ShippingMethodType.Pickup, null, false, Carrier.Ups)]
    [InlineData(ShippingMethodType.Delivery, null, false, Carrier.Ups)]
    [InlineData(ShippingMethodType.CustomerAccount, null, false, Carrier.Ups)]
    public void RecordShipment_StartsFromTheOrdersShippingMethod(
        ShippingMethodType? type, Carrier? methodCarrier, bool startsOnLabel, Carrier typedCarrier)
    {
        RecordShipmentDefaults.StartsOnLabel(type, methodCarrier).Should().Be(startsOnLabel);
        RecordShipmentDefaults.CarrierFor(methodCarrier).Should().Be(typedCarrier);
    }
}
