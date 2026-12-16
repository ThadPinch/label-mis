using LabelsMis.Domain.Carriers;
using LabelsMis.Domain.Common;
using LabelsMis.Domain.Enums;

namespace LabelsMis.Domain.Entities;

public class ShippingMethod : MasterDataEntity
{
    public static readonly Guid PickupId = Guid.Parse("22222222-2222-2222-2222-222222222201");
    public static readonly Guid DeliveryId = Guid.Parse("22222222-2222-2222-2222-222222222202");
    public static readonly Guid FedexId = Guid.Parse("22222222-2222-2222-2222-222222222203");
    public static readonly Guid CustomerAccountId = Guid.Parse("22222222-2222-2222-2222-222222222204");

    public const string FedexNotes = "estimate — replaced by actual × markup at shipment";
    public const string CustomerAccountNotes = "Knight Transportation — bills to customer, $0";

    /// <summary>The note on the seeded UPS service methods: their price is a placeholder until
    /// the label is bought.</summary>
    public const string UpsServiceNotes = "estimate — replaced by the UPS label's cost × multiplier at shipment (at least the UPS minimum)";

    /// <summary>The flat price a seeded UPS service method starts with, the same placeholder the
    /// seeded FedEx method has always had; Setup → Shipping methods is where the shop sets its own.</summary>
    public const decimal UpsServiceDefaultPrice = 35m;

    public const int NotesMaxLength = 500;
    public const int UpsServiceCodeMaxLength = 10;

    private ShippingMethod()
    {
    }

    public string Name { get; private set; } = string.Empty;
    public ShippingMethodType MethodType { get; private set; }
    public decimal Price { get; private set; }
    public bool RequiresAddress { get; private set; } = true;

    /// <summary>How the method bills, shown next to it on estimates, orders and in Setup
    /// (e.g. FedEx's price is only an estimate until the carrier cost is entered).</summary>
    public string? Notes { get; private set; }

    /// <summary>Orders on this method are marked shipped only by recording the shipment (packages,
    /// tracking, carrier cost) on Shipments → Record shipment; production's Mark shipped is refused.
    /// Off, Mark shipped records a package-less shipment by itself (pickup, local delivery, customer
    /// account), so the order and its invoice still see it shipped.</summary>
    public bool RequiresShipmentRecord { get; private set; }

    /// <summary>Which carrier ships orders on this method (carrier methods only; null = not said).
    /// Record shipment starts from it: a UPS method starts on Buy a UPS label, any other carrier on
    /// typed tracking numbers with that carrier selected. An explicit setting, not read off the name.</summary>
    public Carrier? Carrier { get; private set; }

    /// <summary>For a UPS method, which UPS service it means (Worldwide Express's code: GND, 3DS,
    /// 2DA, 2DM, 1DP, 1DA, 1DM — <see cref="UpsServices.Domestic"/>). Record shipment preselects
    /// this service in the rates for an order on the method. Null = any service (the shop's
    /// default from Setup → Shipping carrier is preselected).</summary>
    public string? UpsServiceCode { get; private set; }

    /// <summary>Only a carrier method has a carrier.</summary>
    public static Carrier? CarrierFor(ShippingMethodType methodType, Carrier? carrier) =>
        methodType == ShippingMethodType.Carrier ? carrier : null;

    /// <summary>Only a UPS carrier method has a UPS service; a code Worldwide Express doesn't sell
    /// is refused.</summary>
    public static string? UpsServiceCodeFor(ShippingMethodType methodType, Carrier? carrier, string? upsServiceCode)
    {
        if (CarrierFor(methodType, carrier) != Enums.Carrier.Ups || string.IsNullOrWhiteSpace(upsServiceCode))
        {
            return null;
        }

        var code = upsServiceCode.Trim().ToUpperInvariant();
        if (!UpsServices.IsKnown(code))
        {
            throw new ArgumentException($"\"{upsServiceCode.Trim()}\" is not a UPS service LabelShop can buy.", nameof(upsServiceCode));
        }

        return code;
    }

    /// <summary>The flag a method gets when none is chosen: carrier methods need the shipment record
    /// (their billed shipping comes from its carrier cost); hand-offs don't.</summary>
    public static bool DefaultRequiresShipmentRecord(ShippingMethodType methodType) =>
        methodType == ShippingMethodType.Carrier;

    public static ShippingMethod Create(
        Guid id,
        string name,
        ShippingMethodType methodType,
        decimal price,
        bool requiresAddress,
        Guid createdById,
        DateTime createdAt,
        string? notes = null,
        bool? requiresShipmentRecord = null,
        Carrier? carrier = null,
        string? upsServiceCode = null)
    {
        Validate(name, price);

        var method = new ShippingMethod
        {
            Name = name.Trim(),
            MethodType = methodType,
            Price = price,
            RequiresAddress = requiresAddress,
            Notes = NormalizeNotes(notes),
            RequiresShipmentRecord = requiresShipmentRecord ?? DefaultRequiresShipmentRecord(methodType),
            Carrier = CarrierFor(methodType, carrier),
            UpsServiceCode = UpsServiceCodeFor(methodType, carrier, upsServiceCode)
        };
        method.SetCreated(id, createdById, createdAt);
        return method;
    }

    public void Update(
        string name,
        ShippingMethodType methodType,
        decimal price,
        bool requiresAddress,
        bool requiresShipmentRecord,
        string? notes,
        Carrier? carrier,
        Guid modifiedById,
        DateTime modifiedAt,
        string? upsServiceCode = null)
    {
        Validate(name, price);

        Name = name.Trim();
        MethodType = methodType;
        Price = price;
        RequiresAddress = requiresAddress;
        RequiresShipmentRecord = requiresShipmentRecord;
        Notes = NormalizeNotes(notes);
        Carrier = CarrierFor(methodType, carrier);
        UpsServiceCode = UpsServiceCodeFor(methodType, carrier, upsServiceCode);
        SetModified(modifiedById, modifiedAt);
    }

    /// <summary>Default shipping methods seeded on first run. FedEx is a marker only — no live rating.
    /// Existing databases get the Customer account method and the FedEx note from the
    /// AddShippingMethodNotes migration instead, and the UPS service methods from
    /// AddShippingMethodUpsService (the seeder only seeds an empty table).</summary>
    public static IEnumerable<ShippingMethod> CreateDefaults(Guid createdById, DateTime createdAt) =>
    [
        Create(PickupId, "Pickup", ShippingMethodType.Pickup, 0m, requiresAddress: false, createdById, createdAt),
        Create(DeliveryId, "Delivery", ShippingMethodType.Delivery, 25m, requiresAddress: true, createdById, createdAt),
        Create(FedexId, "FedEx", ShippingMethodType.Carrier, 35m, requiresAddress: true, createdById, createdAt, FedexNotes,
            carrier: Enums.Carrier.Fedex),
        Create(CustomerAccountId, "Customer account", ShippingMethodType.CustomerAccount, 0m, requiresAddress: true,
            createdById, createdAt, CustomerAccountNotes),
        .. CreateUpsServiceMethods(createdById, createdAt)
    ];

    /// <summary>The well-known id of the seeded method for a UPS service (same fixed-Guid pattern
    /// as Pickup/Delivery/FedEx: …2210 for Ground up to …2216 for Next Day Air Early). A method the
    /// shop made by hand for the same service keeps its own id; the seed skips that service.</summary>
    public static Guid UpsServiceMethodId(string upsServiceCode)
    {
        var index = UpsServices.Domestic.ToList().FindIndex(s => string.Equals(s.Code, upsServiceCode, StringComparison.OrdinalIgnoreCase));
        if (index < 0)
        {
            throw new ArgumentException($"\"{upsServiceCode}\" is not a UPS service LabelShop can buy.", nameof(upsServiceCode));
        }

        return Guid.Parse($"22222222-2222-2222-2222-2222222222{10 + index:D2}");
    }

    /// <summary>One shipping method per UPS service Worldwide Express sells (Hey Lucky, 2026-12-16:
    /// "put the rest of the UPS service options in the system"), named as UPS names them, carrier
    /// UPS, needing a shipment record, at the placeholder price.</summary>
    public static IEnumerable<ShippingMethod> CreateUpsServiceMethods(
        Guid createdById, DateTime createdAt, decimal price = UpsServiceDefaultPrice) =>
        UpsServices.Domestic.Select(service => Create(
            UpsServiceMethodId(service.Code), service.Name, ShippingMethodType.Carrier, price, requiresAddress: true,
            createdById, createdAt, UpsServiceNotes, requiresShipmentRecord: true, Enums.Carrier.Ups, service.Code));

    private static string? NormalizeNotes(string? notes)
    {
        if (string.IsNullOrWhiteSpace(notes))
        {
            return null;
        }

        var trimmed = notes.Trim();
        if (trimmed.Length > NotesMaxLength)
        {
            throw new ArgumentException($"Notes must be {NotesMaxLength} characters or fewer.", nameof(notes));
        }

        return trimmed;
    }

    private static void Validate(string name, decimal price)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("Shipping method name is required.", nameof(name));
        }

        if (price < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(price), "Shipping price cannot be negative.");
        }
    }
}
