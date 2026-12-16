using LabelsMis.Domain.Enums;

namespace LabelsMis.Domain.Shipping;

/// <summary>Where a draft invoice's shipping amount came from.</summary>
public enum InvoiceShippingSource
{
    /// <summary>Nothing has shipped yet: the shipping quoted on the order.</summary>
    Quote = 0,

    /// <summary>The sum of the order's shipments' billed shipping.</summary>
    Shipments = 1,

    /// <summary>A shipment's billed shipping is still unknown (carrier cost not entered): the
    /// invoice keeps its current amount until it is.</summary>
    Pending = 2,

    /// <summary>Set by hand on the invoice; wins over everything else — except the UPS minimum.</summary>
    Manual = 3
}

/// <summary>One shipped shipment's billed shipping (null = carrier cost not entered yet) and the
/// carrier that shipped it (for the UPS minimum; null when not known).</summary>
public sealed record ShippedShipmentBilling(string ShipmentNumber, decimal? BilledShipping, Carrier? Carrier = null);

/// <param name="AutomaticAmount">With a manual override, what the invoice would bill without it (the
/// shipments' billed shipping or the quote, floored like any amount), so the override is never a
/// silent departure from the rules; null when that amount is still pending, or when there is no
/// override.</param>
/// <param name="UpsMinimum">The least this invoice may bill for shipping
/// (<see cref="InvoiceShippingRules.UpsMinimumFloor"/>); 0 when no minimum applies.</param>
/// <param name="AmountBeforeMinimum">What the source said before the UPS minimum raised it to
/// <see cref="Amount"/>; null when the minimum did not have to step in.</param>
public sealed record InvoiceShippingResolution(
    decimal Amount,
    InvoiceShippingSource Source,
    IReadOnlyList<string> PendingShipmentNumbers,
    decimal? AutomaticAmount = null,
    decimal UpsMinimum = 0m,
    decimal? AmountBeforeMinimum = null)
{
    public bool IsPending => Source == InvoiceShippingSource.Pending;

    /// <summary>The override is set and differs from what the rules would bill.</summary>
    public bool OverridesAutomatic => Source == InvoiceShippingSource.Manual && AutomaticAmount is { } auto && auto != Amount;

    /// <summary>The UPS minimum is what is billed: the source (override, quote, shipments) said less.</summary>
    public bool MinimumApplied => AmountBeforeMinimum is not null;
}

/// <summary>What a draft invoice bills for shipping: a manual override when set; before anything
/// ships, the shipping quoted on the order; once shipments exist, the sum of their billed shipping.
/// While any shipped shipment's billed shipping is unknown the invoice keeps its current amount and
/// is pending (it isn't ready to bill until the carrier cost is entered). Whatever the source, the
/// amount is never under the invoice's UPS minimum (Hey Lucky, 2026-12-16: "UPS services always
/// have a minimum of $20 charged") — an amount typed by hand, $0 included, is raised to it too.</summary>
public static class InvoiceShippingRules
{
    public static InvoiceShippingResolution Resolve(
        decimal? manualOverride,
        decimal quotedShipping,
        decimal currentAmount,
        IReadOnlyCollection<ShippedShipmentBilling> shippedShipments,
        decimal upsMinimum = 0m)
    {
        var floor = Math.Max(0m, RoundCents(upsMinimum));
        if (manualOverride is { } manual)
        {
            var automatic = Resolve(null, quotedShipping, currentAmount, shippedShipments, floor);
            return Floored(manual, InvoiceShippingSource.Manual, [], floor, automatic.IsPending ? null : automatic.Amount);
        }

        if (shippedShipments.Count == 0)
        {
            return Floored(quotedShipping, InvoiceShippingSource.Quote, [], floor);
        }

        var pending = shippedShipments
            .Where(s => s.BilledShipping is null)
            .Select(s => s.ShipmentNumber)
            .ToList();
        if (pending.Count > 0)
        {
            return Floored(currentAmount, InvoiceShippingSource.Pending, pending, floor);
        }

        return Floored(shippedShipments.Sum(s => s.BilledShipping!.Value), InvoiceShippingSource.Shipments, [], floor);
    }

    /// <summary>
    /// The least a draft invoice may bill for shipping. Once shipments exist: one UPS minimum per
    /// shipped UPS shipment, however many boxes each has (a FedEx shipment adds nothing, so a mixed
    /// order gets one minimum per UPS shipment). Before anything ships: one minimum when the order's
    /// shipping method is a carrier method on UPS (the quote, or an amount typed on the invoice,
    /// can't go under it). 0 when the minimum is off, when the method is pickup, the customer's own
    /// account or local delivery (those never bill the carrier), or when nothing says UPS (no method,
    /// a method with no carrier, FedEx).
    /// </summary>
    public static decimal UpsMinimumFloor(
        ShippingMethodType? methodType,
        Carrier? methodCarrier,
        IReadOnlyCollection<ShippedShipmentBilling> shippedShipments,
        ShippingBillingSettings settings)
    {
        if (settings.UpsMinimumCharge <= 0m
            || methodType is ShippingMethodType.Pickup or ShippingMethodType.CustomerAccount or ShippingMethodType.Delivery)
        {
            return 0m;
        }

        var minimum = RoundCents(settings.UpsMinimumCharge);
        if (shippedShipments.Count > 0)
        {
            return shippedShipments.Count(s => s.Carrier == Carrier.Ups) * minimum;
        }

        return methodType == ShippingMethodType.Carrier && methodCarrier == Carrier.Ups ? minimum : 0m;
    }

    private static InvoiceShippingResolution Floored(
        decimal amount,
        InvoiceShippingSource source,
        IReadOnlyList<string> pendingShipmentNumbers,
        decimal floor,
        decimal? automaticAmount = null) =>
        amount < floor
            ? new InvoiceShippingResolution(floor, source, pendingShipmentNumbers, automaticAmount, floor, amount)
            : new InvoiceShippingResolution(amount, source, pendingShipmentNumbers, automaticAmount, floor);

    private static decimal RoundCents(decimal amount) =>
        decimal.Round(amount, 2, MidpointRounding.AwayFromZero);
}
