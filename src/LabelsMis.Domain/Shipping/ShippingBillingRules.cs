using LabelsMis.Domain.Enums;

namespace LabelsMis.Domain.Shipping;

/// <summary>The shop's shipping-charge settings: the flat local-delivery fee (Settings → General),
/// the multiplier applied to a carrier's actual cost, and the least a UPS shipment bills
/// (both on Setup → Shipping carrier).</summary>
public sealed record ShippingBillingSettings(
    decimal LocalDeliveryFee,
    decimal CarrierCostMultiplier,
    decimal UpsMinimumCharge = ShippingBillingSettings.DefaultUpsMinimumCharge)
{
    public const decimal DefaultLocalDeliveryFee = 25m;
    public const decimal DefaultCarrierCostMultiplier = 1.5m;

    /// <summary>Hey Lucky bills at least $20 for any UPS shipment (meeting of 2026-12-16).</summary>
    public const decimal DefaultUpsMinimumCharge = 20m;

    public static ShippingBillingSettings Default { get; } =
        new(DefaultLocalDeliveryFee, DefaultCarrierCostMultiplier, DefaultUpsMinimumCharge);
}

/// <summary>What a shipment bills the customer for shipping (Sabrina's rules): pickup and the
/// customer's own carrier account bill $0, local delivery bills the flat fee, and a carrier
/// shipment bills the carrier's actual cost × the multiplier — unknown (null) until that cost is
/// entered. A UPS shipment bills at least <see cref="ShippingBillingSettings.UpsMinimumCharge"/>
/// once its cost is known (the minimum is per shipment: two UPS shipments bill at least two
/// minimums). An order with no shipping method is treated as a carrier shipment.</summary>
public static class ShippingBillingRules
{
    /// <param name="methodType">The order's shipping method type (null = no method).</param>
    /// <param name="carrier">The carrier that shipped it, for the UPS minimum; pass null when it
    /// is not known (a hand-recorded shipment says its carrier, a bought label is UPS).</param>
    public static decimal? BilledShipping(
        ShippingMethodType? methodType,
        Carrier? carrier,
        decimal? carrierCost,
        ShippingBillingSettings settings) =>
        methodType switch
        {
            ShippingMethodType.Pickup or ShippingMethodType.CustomerAccount => 0m,
            ShippingMethodType.Delivery => RoundCents(settings.LocalDeliveryFee),
            _ => carrierCost is { } cost
                ? ApplyUpsMinimum(RoundCents(cost * settings.CarrierCostMultiplier), carrier, settings)
                : null
        };

    /// <summary>True when <see cref="BilledShipping"/> would raise this carrier shipment's billed
    /// amount to the UPS minimum: the shipment is UPS and cost × multiplier falls short of it.</summary>
    public static bool UpsMinimumApplies(
        ShippingMethodType? methodType,
        Carrier? carrier,
        decimal? carrierCost,
        ShippingBillingSettings settings) =>
        methodType is (null or ShippingMethodType.Carrier)
        && carrier == Carrier.Ups
        && carrierCost is { } cost
        && RoundCents(cost * settings.CarrierCostMultiplier) < RoundCents(settings.UpsMinimumCharge);

    /// <summary>Plain-language rule for a method, for screens that show the billed amount.</summary>
    public static string Describe(ShippingMethodType? methodType, ShippingBillingSettings settings) =>
        methodType switch
        {
            ShippingMethodType.Pickup => "Pickup — no charge",
            ShippingMethodType.CustomerAccount => "Customer's own carrier account — no charge",
            ShippingMethodType.Delivery => $"Local delivery — flat {settings.LocalDeliveryFee:C2}",
            _ => settings.UpsMinimumCharge > 0m
                ? $"Carrier cost × {settings.CarrierCostMultiplier:0.##}, UPS at least {settings.UpsMinimumCharge:C2}"
                : $"Carrier cost × {settings.CarrierCostMultiplier:0.##}"
        };

    private static decimal ApplyUpsMinimum(decimal billed, Carrier? carrier, ShippingBillingSettings settings) =>
        carrier == Carrier.Ups && settings.UpsMinimumCharge > 0m
            ? Math.Max(billed, RoundCents(settings.UpsMinimumCharge))
            : billed;

    private static decimal RoundCents(decimal amount) =>
        decimal.Round(amount, 2, MidpointRounding.AwayFromZero);
}
