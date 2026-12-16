using LabelsMis.Domain.Carriers;
using LabelsMis.Domain.Entities;
using LabelsMis.Domain.Enums;
using LabelsMis.Domain.Shipping;
using LabelsMis.Domain.ValueObjects;
using LabelsMis.Infrastructure.Persistence;
using LabelsMis.Web.Services.Models;
using Microsoft.EntityFrameworkCore;

namespace LabelsMis.Web.Services.Shipments;

public record ShipmentListItem(
    Guid Id,
    Guid SalesOrderId,
    string ShipmentNumber,
    string CustomerName,
    ShipmentStatus Status,
    DateOnly ShipDate,
    Carrier Carrier,
    string? PrimaryTrackingNumber);

public record ShipmentDetail(
    Shipment Shipment,
    string CustomerName,
    string? LatestTrackingStatus,
    string? VoidedBy = null);

public record ReadyJobRef(Guid JobId, string JobNumber);

public record ReadyToShipOrder(
    Guid SalesOrderId,
    string OrderNumber,
    string CustomerName,
    string? CustomerPoNumber,
    DateOnly? RequestedShipDate,
    string? ShippingMethodName,
    bool IsPickup,
    int ReadyItemCount,
    int TotalItemCount,
    IReadOnlyList<ReadyJobRef> ReadyJobs,
    /// <summary>The order's method needs the shipment recorded with packages (or it has no method):
    /// no one-click Mark shipped.</summary>
    bool RequiresShipmentRecord = false,
    /// <summary>Record shipment would start on Buy a UPS label for it (when labels can be bought).</summary>
    bool StartsOnLabel = false);

/// <summary>Where a job's order line stands for shipping: what the job page and the jobs list need
/// to offer Mark shipped, Record shipment, or the fix for a job marked shipped with no shipment.</summary>
public record JobShippingState(
    Guid SalesOrderId,
    string OrderNumber,
    string? ShippingMethodName,
    bool RequiresShipmentRecord,
    int QuantityOrdered,
    int QuantityShipped)
{
    public int QuantityRemaining => Math.Max(0, QuantityOrdered - QuantityShipped);

    /// <summary>Production moved the job to Shipped/Closed but nothing for its line is on a recorded
    /// shipment, so the order can't count as shipped and its invoice waits.</summary>
    public bool IsMarkedShippedWithoutShipment(JobStatus jobStatus) =>
        jobStatus >= JobStatus.Shipped && QuantityShipped == 0 && QuantityOrdered > 0;
}

/// <summary>Production tried to mark a job shipped on an order whose shipping method needs the
/// shipment recorded (packages, tracking, carrier cost) on Shipments → Record shipment.</summary>
public sealed class ShipmentRecordRequiredException(Guid salesOrderId, string message)
    : InvalidOperationException(message)
{
    public Guid SalesOrderId { get; } = salesOrderId;
}

public record ManualShipmentAddress(Guid Id, string Label);

public record ManualShipmentLineView(
    Guid SalesOrderLineId,
    int LineNumber,
    string ProductDescription,
    int QuantityOrdered,
    int QuantityShipped,
    int QuantityRemaining,
    Guid? JobId,
    bool IsReady);

public record ManualShipmentOrderView(
    Guid SalesOrderId,
    string OrderNumber,
    string CustomerName,
    ShippingAddress DefaultShipTo,
    IReadOnlyList<ManualShipmentLineView> Lines,
    string? ShippingMethodName = null,
    ShippingMethodType? ShippingMethodType = null,
    Carrier? ShippingMethodCarrier = null,
    /// <summary>The UPS service the order's method sells, preselected in the rates when a label is bought.</summary>
    string? ShippingMethodUpsServiceCode = null);

/// <summary>How a shipment's billed shipping is derived: the order's method and the shop's settings.</summary>
public record ShipmentBillingContext(
    string? ShippingMethodName,
    ShippingMethodType? ShippingMethodType,
    ShippingBillingSettings Settings)
{
    public string Rule => ShippingBillingRules.Describe(ShippingMethodType, Settings);
}

/// <summary>How the shipment's order stands: per line, ordered vs shipped (non-pending shipments).</summary>
public record OrderShipProgress(
    Guid SalesOrderId,
    string OrderNumber,
    SalesOrderStatus Status,
    IReadOnlyList<OrderShipProgressLine> Lines)
{
    /// <summary>Some line shipped short and the order isn't marked shipped: offer Mark order shipped.</summary>
    public bool CanMarkShipped => Status < SalesOrderStatus.Shipped
        && Lines.Count > 0
        && Lines.All(l => l.Shipped > 0)
        && Lines.Any(l => l.Shipped < l.Ordered);
}

public record OrderShipProgressLine(int LineNumber, string Description, int Ordered, int Shipped);

public record ManualShipmentLineInput(Guid SalesOrderLineId, Guid? JobId, int QuantityShipped);

public record ManualPackageInput(
    decimal WeightLb,
    decimal LengthIn,
    decimal WidthIn,
    decimal HeightIn,
    decimal DeclaredValue,
    string TrackingNumber,
    decimal ShippingCost);

public record ManualShipmentInput(
    DateOnly ShipDate,
    Carrier Carrier,
    ShippingAddress ShipTo,
    IReadOnlyList<ManualShipmentLineInput> Lines,
    IReadOnlyList<ManualPackageInput> Packages,
    decimal? CarrierCost = null);

/// <summary>Why a shipment can't be voided right now. When an invoice is in the way it is named,
/// so the page can link to it.</summary>
public record ShipmentVoidBlocker(string Message, Guid? InvoiceId = null, string? InvoiceNumber = null);

/// <summary>What voiding a shipment put back.</summary>
public record ShipmentVoidResult(
    string ShipmentNumber,
    string OrderNumber,
    IReadOnlyList<string> JobsBackToReady,
    bool OrderReopened,
    string? DraftInvoiceNumber,
    decimal? DraftInvoiceShipping);

/// <summary>A shipment whose label purchase the carrier never answered.</summary>
public record UnconfirmedShipmentRef(Guid Id, string ShipmentNumber);

/// <summary>Who to name on a label at the customer's end, from their contacts.</summary>
public record ShipToContactDefault(string? Name, string? Phone);

/// <summary>One box of a label purchase: its size, the carrier's key for it in the quote, and what
/// the quote priced it at.</summary>
public record LabelPackageInput(
    decimal WeightLb,
    decimal LengthIn,
    decimal WidthIn,
    decimal HeightIn,
    decimal DeclaredValue,
    string BoxKey,
    decimal QuotedCost);

/// <summary>A shipment about to get a carrier label: what ships, in which boxes, and the rate of
/// the carrier's quote it is bought at.</summary>
public record LabelShipmentInput(
    DateOnly ShipDate,
    ShippingAddress ShipTo,
    string? ShipToContact,
    string? ShipToPhone,
    bool ShipToResidential,
    IReadOnlyList<ManualShipmentLineInput> Lines,
    IReadOnlyList<LabelPackageInput> Packages,
    CarrierEnvironment Environment,
    string QuoteId,
    string OfferId,
    string ServiceCode,
    string ServiceName,
    CarrierBillTo BillTo,
    decimal QuotedCost);

public class ShipmentService(
    LabelsMisDbContext db,
    ICurrentUserService currentUser,
    DocumentNumberService documentNumbers,
    Invoices.InvoiceService invoiceService)
{
    public async Task<PagedResult<ShipmentListItem>> ListAsync(
        string? search,
        ShipmentStatus? status,
        Guid? customerId,
        DateOnly? shipFrom,
        DateOnly? shipTo,
        string? sort,
        int page,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 5, 100);

        var query = db.Shipments.AsNoTracking()
            .Include(s => s.SalesOrder).ThenInclude(o => o.Customer)
            .Include(s => s.Packages)
            .AsQueryable();

        if (status.HasValue)
        {
            query = query.Where(s => s.Status == status.Value);
        }

        if (customerId.HasValue)
        {
            query = query.Where(s => s.SalesOrder.CustomerId == customerId.Value);
        }

        if (shipFrom.HasValue)
        {
            query = query.Where(s => s.ShipDate >= shipFrom.Value);
        }

        if (shipTo.HasValue)
        {
            query = query.Where(s => s.ShipDate <= shipTo.Value);
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim().ToUpperInvariant();
            query = query.Where(s =>
                s.ShipmentNumber.ToUpper().Contains(term)
                || s.SalesOrder.Customer.Name.ToUpper().Contains(term)
                || s.Packages.Any(p => p.TrackingNumber != null && p.TrackingNumber.ToUpper().Contains(term)));
        }

        query = sort switch
        {
            "number" => query.OrderBy(s => s.ShipmentNumber),
            "status" => query.OrderBy(s => s.Status),
            _ => query.OrderByDescending(s => s.ShipDate)
        };

        var total = await query.CountAsync(cancellationToken);
        var items = await query
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(s => new ShipmentListItem(
                s.Id,
                s.SalesOrderId,
                s.ShipmentNumber,
                s.SalesOrder.Customer.Name,
                s.Status,
                s.ShipDate,
                s.Carrier,
                s.Packages.OrderBy(p => p.PackageNumber).Select(p => p.TrackingNumber).FirstOrDefault()))
            .ToListAsync(cancellationToken);

        return new PagedResult<ShipmentListItem>(items, page, pageSize, total);
    }

    public async Task<ShipmentDetail?> GetDetailAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var shipment = await db.Shipments
            .Include(s => s.SalesOrder).ThenInclude(o => o.Customer)
            .Include(s => s.ShipToAddress)
            .Include(s => s.ShipFromAddress)
            .Include(s => s.Lines).ThenInclude(l => l.SalesOrderLine).ThenInclude(sl => sl.Product)
            .Include(s => s.Packages).ThenInclude(p => p.TrackingEvents)
            .AsSplitQuery()
            .SingleOrDefaultAsync(s => s.Id == id, cancellationToken);

        if (shipment is null)
        {
            return null;
        }

        var latestEvent = shipment.Packages
            .SelectMany(p => p.TrackingEvents)
            .OrderByDescending(e => e.EventAt)
            .FirstOrDefault();

        var voidedBy = shipment.VoidedById is { } voidedById
            ? await db.Users.AsNoTracking()
                .Where(u => u.Id == voidedById)
                .Select(u => u.Email ?? u.UserName)
                .FirstOrDefaultAsync(cancellationToken)
            : null;

        return new ShipmentDetail(
            shipment,
            shipment.SalesOrder.Customer.Name,
            latestEvent?.StatusDescription,
            voidedBy);
    }

    /// <summary>Sales orders that have at least one job sitting at the Rewound (ready-to-ship) stage.</summary>
    public async Task<PagedResult<ReadyToShipOrder>> GetReadyToShipAsync(
        string? search,
        int page,
        int pageSize,
        CancellationToken cancellationToken = default,
        string? sort = null)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 5, 100);

        var query = db.SalesOrders.AsNoTracking()
            .Where(o => db.Jobs.Any(j => j.Status == JobStatus.Rewound && j.SalesOrderLine.SalesOrderId == o.Id));

        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim().ToUpperInvariant();
            query = query.Where(o =>
                o.OrderNumber.ToUpper().Contains(term)
                || o.Customer.Name.ToUpper().Contains(term));
        }

        var (sortKey, desc) = QueryExtensions.ParseSort(sort);
        query = sortKey switch
        {
            "order" => query.OrderByDir(desc, o => o.OrderNumber),
            "customer" => query.OrderByDir(desc, o => o.Customer.Name),
            "po" => query.OrderByDir(desc, o => o.CustomerPoNumber),
            "method" => query.OrderByDir(desc, o => o.ShippingMethod != null ? o.ShippingMethod.Name : ""),
            "shipdate" => query.OrderByDir(desc, o => o.RequestedShipDate),
            _ => query.OrderBy(o => o.RequestedShipDate ?? DateOnly.MaxValue).ThenBy(o => o.OrderNumber)
        };

        var total = await query.CountAsync(cancellationToken);
        var items = await query
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(o => new ReadyToShipOrder(
                o.Id,
                o.OrderNumber,
                o.Customer.Name,
                o.CustomerPoNumber,
                o.RequestedShipDate,
                o.ShippingMethod != null ? o.ShippingMethod.Name : null,
                o.ShippingMethod != null && o.ShippingMethod.MethodType == ShippingMethodType.Pickup,
                o.Lines.Count(l => db.Jobs.Any(j => j.Status == JobStatus.Rewound && j.SalesOrderLineId == l.Id)),
                o.Lines.Count,
                db.Jobs
                    .Where(j => j.Status == JobStatus.Rewound && j.SalesOrderLine.SalesOrderId == o.Id)
                    .OrderBy(j => j.JobNumber)
                    .Select(j => new ReadyJobRef(j.Id, j.JobNumber))
                    .ToList(),
                o.ShippingMethod == null || o.ShippingMethod.RequiresShipmentRecord,
                o.ShippingMethod == null
                    || (o.ShippingMethod.MethodType == ShippingMethodType.Carrier
                        && (o.ShippingMethod.Carrier == null || o.ShippingMethod.Carrier == RecordShipmentDefaults.LabelCarrier))))
            .ToListAsync(cancellationToken);

        return new PagedResult<ReadyToShipOrder>(items, page, pageSize, total);
    }

    /// <summary>Loads an order with per-line ship readiness for the manual "record shipment" form.</summary>
    public async Task<ManualShipmentOrderView?> GetOrderForManualShipmentAsync(
        Guid salesOrderId,
        CancellationToken cancellationToken = default)
    {
        var order = await db.SalesOrders.AsNoTracking()
            .Include(o => o.Customer).ThenInclude(c => c.Addresses)
            .Include(o => o.ShippingMethod)
            .Include(o => o.Lines).ThenInclude(l => l.Product)
            .AsSplitQuery()
            .SingleOrDefaultAsync(o => o.Id == salesOrderId, cancellationToken);

        if (order is null)
        {
            return null;
        }

        var lineIds = order.Lines.Select(l => l.Id).ToList();

        var jobs = await db.Jobs.AsNoTracking()
            .Where(j => lineIds.Contains(j.SalesOrderLineId))
            .Select(j => new { j.Id, j.SalesOrderLineId, j.Status })
            .ToListAsync(cancellationToken);

        var shipped = await db.ShipmentLines.AsNoTracking()
            .Where(l => lineIds.Contains(l.SalesOrderLineId) && l.Shipment.Status != ShipmentStatus.Pending && l.Shipment.Status != ShipmentStatus.Voided)
            .GroupBy(l => l.SalesOrderLineId)
            .Select(g => new { Id = g.Key, Qty = g.Sum(x => x.QuantityShipped) })
            .ToDictionaryAsync(x => x.Id, x => x.Qty, cancellationToken);

        var lineViews = order.Lines.OrderBy(l => l.LineNumber).Select(l =>
        {
            var job = jobs.Where(j => j.SalesOrderLineId == l.Id)
                .OrderByDescending(j => j.Status)
                .FirstOrDefault();
            var shippedQty = shipped.GetValueOrDefault(l.Id);
            var remaining = Math.Max(0, l.Quantity - shippedQty);
            // Ready: the job is at Rewound, or production already moved it to Shipped/Closed while
            // nothing for the line was ever recorded on a shipment (so the order can be put right).
            // A line that shipped short on a recorded shipment is an under-run — it is finished
            // with Mark order shipped, not shipped a second time.
            var ready = job is not null && remaining > 0
                && (job.Status == JobStatus.Rewound || (job.Status >= JobStatus.Shipped && shippedQty == 0));
            return new ManualShipmentLineView(
                l.Id, l.LineNumber, l.Product.Description, l.Quantity, shippedQty, remaining, job?.Id, ready);
        }).ToList();

        // Default the ship-to address: when the shipping method requires an address, prefer what was
        // captured on the order (else the customer's default shipping address); otherwise (pickup /
        // no-ship methods) default to our own company address from general settings. Always editable.
        var requiresAddress = order.ShippingMethod?.RequiresAddress ?? false;
        ShippingAddress defaultShipTo;
        if (requiresAddress && order.ShippingAddress.HasAddress)
        {
            defaultShipTo = order.ShippingAddress;
        }
        else if (requiresAddress)
        {
            var customerAddress = order.Customer.Addresses
                .Where(a => a.AddressType == AddressType.Shipping)
                .OrderByDescending(a => a.IsDefault)
                .FirstOrDefault();
            defaultShipTo = customerAddress is null
                ? await GetCompanyShipFromAsync(cancellationToken)
                : new ShippingAddress(order.Customer.Name, customerAddress.Street1, customerAddress.Street2,
                    customerAddress.City, customerAddress.State, customerAddress.Zip, customerAddress.Country);
        }
        else
        {
            defaultShipTo = await GetCompanyShipFromAsync(cancellationToken);
        }

        return new ManualShipmentOrderView(
            order.Id,
            order.OrderNumber,
            order.Customer.Name,
            defaultShipTo.Normalized(),
            lineViews,
            order.ShippingMethod?.Name,
            order.ShippingMethod?.MethodType,
            order.ShippingMethod?.Carrier,
            order.ShippingMethod?.UpsServiceCode);
    }

    /// <summary>
    /// Records a shipment with manually entered tracking numbers, marks it in transit immediately,
    /// advances the shipped jobs to Shipped, and rolls up the sales-order status.
    /// </summary>
    public async Task<Shipment> CreateManualShipmentAsync(
        Guid salesOrderId,
        ManualShipmentInput input,
        CancellationToken cancellationToken = default)
    {
        var userId = RequireUserId();
        var now = DateTime.UtcNow;

        var shipLines = input.Lines.Where(l => l.QuantityShipped > 0).ToList();
        if (shipLines.Count == 0)
        {
            throw new InvalidOperationException("Select at least one item to ship.");
        }

        if (input.Packages.Count == 0)
        {
            throw new InvalidOperationException("At least one package is required.");
        }

        if (input.Packages.Any(p => string.IsNullOrWhiteSpace(p.TrackingNumber)))
        {
            throw new InvalidOperationException("Each package needs a tracking number.");
        }

        var shipFrom = await GetCompanyShipFromAsync(cancellationToken);

        var shipmentNumber = await documentNumbers.NextShipmentNumberAsync(cancellationToken);
        var declaredValue = input.Packages.Sum(p => p.DeclaredValue);
        var totalCost = input.Packages.Sum(p => p.ShippingCost);

        // The carrier's charge for the whole shipment (WWEX); left blank it falls back to the
        // per-package costs when those were typed, else stays unknown until entered later.
        var carrierCost = input.CarrierCost ?? (totalCost > 0 ? totalCost : null);

        var shipment = Shipment.CreatePending(
            Guid.NewGuid(),
            shipmentNumber,
            salesOrderId,
            input.ShipDate,
            input.Carrier,
            null,
            null,
            shipFrom,
            input.ShipTo,
            shipToAddressId: null,
            declaredValue,
            BillingType.Sender,
            null,
            userId,
            now,
            carrierCost);

        var packages = input.Packages.Select((pkg, index) =>
        {
            var package = ShipmentPackage.Create(
                Guid.NewGuid(), shipment.Id, index + 1,
                pkg.WeightLb, pkg.LengthIn, pkg.WidthIn, pkg.HeightIn, pkg.DeclaredValue,
                userId, now);
            package.SetManualTracking(pkg.TrackingNumber, pkg.ShippingCost, userId, now);
            return package;
        }).ToList();

        shipment.ReplacePackages(packages);
        foreach (var package in packages)
        {
            db.ShipmentPackages.Add(package);
        }

        var billing = await GetBillingContextAsync(salesOrderId, cancellationToken);
        shipment.ComputeBilledShipping(billing.ShippingMethodType, billing.Settings);

        foreach (var line in shipLines)
        {
            var shipmentLine = ShipmentLine.Create(
                Guid.NewGuid(), shipment.Id, line.SalesOrderLineId, line.JobId, line.QuantityShipped, userId, now);
            shipment.AddLine(shipmentLine);
            db.ShipmentLines.Add(shipmentLine);
        }

        shipment.MarkInTransit(totalCost, userId, now);
        db.Shipments.Add(shipment);

        var jobIds = shipLines.Where(l => l.JobId.HasValue).Select(l => l.JobId!.Value).Distinct().ToList();
        if (jobIds.Count > 0)
        {
            var jobs = await db.Jobs.Where(j => jobIds.Contains(j.Id)).ToListAsync(cancellationToken);
            foreach (var job in jobs.Where(j => j.Status < JobStatus.Shipped))
            {
                job.AdvanceStatus(JobStatus.Shipped, userId, now);
            }
        }

        await db.SaveChangesAsync(cancellationToken);

        // Roll up the order status after the lines are persisted, so the query sees this shipment.
        await UpdateSalesOrderStatusAsync(salesOrderId, userId, now, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);

        // The draft invoice's shipping follows the shipments' billed shipping (no SO unlock).
        await invoiceService.SyncDraftShippingAsync(salesOrderId, cancellationToken);
        return shipment;
    }

    /// <summary>The order's shipment whose label purchase the carrier never answered, if there is one.</summary>
    public async Task<UnconfirmedShipmentRef?> GetUnconfirmedShipmentAsync(
        Guid salesOrderId,
        CancellationToken cancellationToken = default) =>
        await db.Shipments.AsNoTracking()
            .Where(s => s.SalesOrderId == salesOrderId
                && s.Status == ShipmentStatus.Pending
                && s.LabelState == ShipmentLabelState.Unconfirmed)
            .OrderBy(s => s.CreatedAt)
            .Select(s => new UnconfirmedShipmentRef(s.Id, s.ShipmentNumber))
            .FirstOrDefaultAsync(cancellationToken);

    /// <summary>Who the carrier should ask for at the customer's: the order's customer's primary
    /// contact, preferring one with a phone number on file.</summary>
    public async Task<ShipToContactDefault> GetShipToContactAsync(
        Guid salesOrderId,
        CancellationToken cancellationToken = default)
    {
        var contacts = await db.Contacts.AsNoTracking()
            .Where(c => db.SalesOrders.Any(o => o.Id == salesOrderId && o.CustomerId == c.CustomerId))
            .OrderByDescending(c => c.IsPrimary)
            .ThenBy(c => c.LastName)
            .Select(c => new { c.FirstName, c.LastName, c.Phone })
            .ToListAsync(cancellationToken);
        var pick = contacts.FirstOrDefault(c => !string.IsNullOrWhiteSpace(c.Phone)) ?? contacts.FirstOrDefault();
        return pick is null
            ? new ShipToContactDefault(null, null)
            : new ShipToContactDefault(
                $"{pick.FirstName} {pick.LastName}".Trim(),
                string.IsNullOrWhiteSpace(pick.Phone) ? null : pick.Phone.Trim());
    }

    /// <summary>
    /// First half of buying a carrier label: saves the shipment as pending, with its lines, its
    /// boxes and the rate it is being bought at, before the carrier is asked. Nothing counts as
    /// shipped yet. If the carrier's answer never arrives, this row is what lets the purchase be
    /// settled later (<see cref="ShipmentLabelState.Unconfirmed"/>).
    /// </summary>
    public async Task<Shipment> StartLabelShipmentAsync(
        Guid salesOrderId,
        LabelShipmentInput input,
        CancellationToken cancellationToken = default)
    {
        var userId = RequireUserId();
        var now = DateTime.UtcNow;

        var shipLines = input.Lines.Where(l => l.QuantityShipped > 0).ToList();
        if (shipLines.Count == 0)
        {
            throw new InvalidOperationException("Select at least one item to ship.");
        }

        if (input.Packages.Count == 0)
        {
            throw new InvalidOperationException("At least one package is required.");
        }

        var shipment = Shipment.CreatePending(
            Guid.NewGuid(),
            await documentNumbers.NextShipmentNumberAsync(cancellationToken),
            salesOrderId,
            input.ShipDate,
            Carrier.Ups,
            null,
            null,
            await GetCompanyShipFromAsync(cancellationToken),
            input.ShipTo,
            shipToAddressId: null,
            input.Packages.Sum(p => p.DeclaredValue),
            BillingType.Sender,
            null,
            userId,
            now);

        var packages = input.Packages.Select((pkg, index) =>
        {
            var package = ShipmentPackage.Create(
                Guid.NewGuid(), shipment.Id, index + 1,
                pkg.WeightLb, pkg.LengthIn, pkg.WidthIn, pkg.HeightIn, pkg.DeclaredValue,
                userId, now);
            package.SetCarrierQuote(pkg.BoxKey, pkg.QuotedCost, userId, now);
            return package;
        }).ToList();
        shipment.ReplacePackages(packages);
        foreach (var package in packages)
        {
            db.ShipmentPackages.Add(package);
        }

        foreach (var line in shipLines)
        {
            var shipmentLine = ShipmentLine.Create(
                Guid.NewGuid(), shipment.Id, line.SalesOrderLineId, line.JobId, line.QuantityShipped, userId, now);
            shipment.AddLine(shipmentLine);
            db.ShipmentLines.Add(shipmentLine);
        }

        shipment.StartLabelPurchase(
            input.Environment, input.QuoteId, input.OfferId, input.ServiceCode, input.ServiceName, input.BillTo,
            input.QuotedCost, input.ShipToContact, input.ShipToPhone, input.ShipToResidential, userId, now);
        db.Shipments.Add(shipment);

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (
            ex.InnerException?.Message.Contains("IX_Shipment_CarrierQuoteId", StringComparison.Ordinal) == true)
        {
            // A carrier quote is bought once (unique index): this is a second click, or a second tab.
            db.ChangeTracker.Clear();
            throw new InvalidOperationException(
                "A label has already been bought from these rates, or is being bought right now. Look for it under Shipments, or get rates again to buy another.");
        }

        return shipment;
    }

    /// <summary>
    /// Second half of buying a carrier label, once the carrier has booked it: puts each tracking
    /// number on its box, then records the shipment exactly as a hand-entered one is recorded:
    /// in transit, billed shipping derived from the carrier's price, jobs to Shipped, the order
    /// rolled up and the draft invoice's shipping brought up to date.
    /// </summary>
    public async Task<Shipment> CompleteLabelShipmentAsync(
        Guid shipmentId,
        CarrierBooking booking,
        CancellationToken cancellationToken = default)
    {
        var userId = RequireUserId();
        var now = DateTime.UtcNow;
        var shipment = await db.Shipments
            .Include(s => s.Packages)
            .Include(s => s.Lines)
            .SingleOrDefaultAsync(s => s.Id == shipmentId, cancellationToken)
            ?? throw new InvalidOperationException("Shipment not found.");
        if (shipment.Status is not ShipmentStatus.Pending || shipment.LabelState is not ShipmentLabelState.Unconfirmed)
        {
            throw new InvalidOperationException("This shipment has no label purchase waiting to be confirmed.");
        }

        // Each tracking number goes on the box the carrier booked it for; the box key is the
        // carrier's own id for the box and is the same in the quote and in the booking.
        var packages = shipment.Packages.OrderBy(p => p.PackageNumber).ToList();
        var booked = booking.Boxes.ToDictionary(b => b.BoxKey, StringComparer.OrdinalIgnoreCase);
        foreach (var package in packages)
        {
            CarrierBookedBox? box = null;
            if (package.CarrierBoxKey is not null && booked.TryGetValue(package.CarrierBoxKey, out var match))
            {
                box = match;
            }
            else if (packages.Count == 1 && booking.Boxes.Count == 1)
            {
                box = booking.Boxes[0];
            }

            if (box is null)
            {
                throw new InvalidOperationException(
                    $"The carrier's answer has no tracking number for package {package.PackageNumber}.");
            }

            package.SetCarrierLabel(box.TrackingNumber, box.CarrierPackageId, userId, now);
        }

        shipment.ConfirmLabelPurchase(booking.OrderNumber, userId, now);
        var billing = await GetBillingContextAsync(shipment.SalesOrderId, cancellationToken);
        shipment.ComputeBilledShipping(billing.ShippingMethodType, billing.Settings);
        shipment.MarkInTransit(packages.Sum(p => p.ShippingCost), userId, now);

        var jobIds = shipment.Lines.Where(l => l.JobId.HasValue).Select(l => l.JobId!.Value).Distinct().ToList();
        if (jobIds.Count > 0)
        {
            var jobs = await db.Jobs.Where(j => jobIds.Contains(j.Id)).ToListAsync(cancellationToken);
            foreach (var job in jobs.Where(j => j.Status < JobStatus.Shipped))
            {
                job.AdvanceStatus(JobStatus.Shipped, userId, now);
            }
        }

        await db.SaveChangesAsync(cancellationToken);

        // Roll up the order status after the shipment is persisted, so the query sees it.
        await UpdateSalesOrderStatusAsync(shipment.SalesOrderId, userId, now, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await invoiceService.SyncDraftShippingAsync(shipment.SalesOrderId, cancellationToken);
        return shipment;
    }

    /// <summary>Removes a pending shipment whose label purchase turned out never to have happened,
    /// or was voided with the carrier unseen. Nothing else can be removed this way.</summary>
    public async Task DiscardUnconfirmedShipmentAsync(Guid shipmentId, CancellationToken cancellationToken = default)
    {
        var shipment = await db.Shipments
            .Include(s => s.Packages)
            .Include(s => s.Lines)
            .SingleOrDefaultAsync(s => s.Id == shipmentId, cancellationToken);
        if (shipment is null)
        {
            return;
        }

        if (shipment.Status is not ShipmentStatus.Pending || shipment.LabelState is not ShipmentLabelState.Unconfirmed)
        {
            throw new InvalidOperationException("Only a shipment whose label purchase was never confirmed can be removed.");
        }

        db.Shipments.Remove(shipment);
        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>
    /// Why this shipment can't be voided right now, or null when it can. Only a shipment that is in
    /// transit can be taken back, and only while the order's invoice is still a draft that has not
    /// gone to QuickBooks: an invoice the customer or the books already have is voided first.
    /// </summary>
    public async Task<ShipmentVoidBlocker?> GetVoidBlockerAsync(Guid shipmentId, CancellationToken cancellationToken = default)
    {
        var shipment = await db.Shipments.AsNoTracking()
            .Where(s => s.Id == shipmentId)
            .Select(s => new { s.Status, s.SalesOrderId })
            .SingleOrDefaultAsync(cancellationToken)
            ?? throw new InvalidOperationException("Shipment not found.");
        if (shipment.Status is not ShipmentStatus.InTransit)
        {
            return new ShipmentVoidBlocker(shipment.Status switch
            {
                ShipmentStatus.Voided => "This shipment is already voided.",
                ShipmentStatus.Delivered => "A delivered shipment can't be voided.",
                ShipmentStatus.Pending => "This shipment was never recorded as shipped, so there is nothing to void.",
                _ => "This shipment can't be voided."
            });
        }

        var invoices = await db.Invoices.AsNoTracking()
            .Where(i => i.SalesOrderId == shipment.SalesOrderId && i.Status != InvoiceStatus.Void)
            .OrderBy(i => i.InvoiceNumber)
            .Select(i => new { i.Id, i.InvoiceNumber, i.Status, i.QbExportedAt, i.QbInvoiceId, i.QbExportStatus })
            .ToListAsync(cancellationToken);
        foreach (var invoice in invoices)
        {
            if (invoice.QbExportStatus is QuickBooksExportStatus.Queued or QuickBooksExportStatus.Sending)
            {
                return new ShipmentVoidBlocker(
                    $"Invoice {invoice.InvoiceNumber} for this order is on its way to QuickBooks right now. Try again in a minute.",
                    invoice.Id, invoice.InvoiceNumber);
            }

            if (invoice.QbExportedAt is not null || invoice.QbInvoiceId is not null)
            {
                return new ShipmentVoidBlocker(
                    $"Invoice {invoice.InvoiceNumber} for this order is already in QuickBooks. Void that invoice first; then this shipment can be voided.",
                    invoice.Id, invoice.InvoiceNumber);
            }

            if (invoice.Status is not InvoiceStatus.Draft)
            {
                return new ShipmentVoidBlocker(
                    $"Invoice {invoice.InvoiceNumber} for this order has already gone to the customer. Void that invoice first; then this shipment can be voided.",
                    invoice.Id, invoice.InvoiceNumber);
            }
        }

        return null;
    }

    /// <summary>
    /// Takes a recorded shipment back, all of it or nothing: the shipment is voided (it stays on
    /// file, with its tracking numbers), jobs it moved to Shipped go back to ready to ship unless
    /// another shipment still carries their line, an order that is no longer fully shipped goes
    /// back to In production, and the draft invoice's shipping is re-derived. A label bought from
    /// the carrier is voided there first, by the caller.
    /// </summary>
    public async Task<ShipmentVoidResult> VoidShipmentAsync(
        Guid shipmentId,
        string? reason,
        CancellationToken cancellationToken = default)
    {
        var userId = RequireUserId();
        var now = DateTime.UtcNow;
        if (await GetVoidBlockerAsync(shipmentId, cancellationToken) is { } blocker)
        {
            throw new InvalidOperationException(blocker.Message);
        }

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var shipment = await db.Shipments
            .Include(s => s.Lines)
            .Include(s => s.Packages)
            .SingleAsync(s => s.Id == shipmentId, cancellationToken);
        shipment.Void(reason, userId, now);

        // Saved first, so the shipped quantities read below no longer count this shipment.
        await db.SaveChangesAsync(cancellationToken);
        var shippedByLine = await ShippedByLineAsync(shipment.SalesOrderId, cancellationToken);

        var jobIds = shipment.Lines
            .Where(l => l.JobId.HasValue && shippedByLine.GetValueOrDefault(l.SalesOrderLineId) <= 0)
            .Select(l => l.JobId!.Value)
            .Distinct()
            .ToList();
        var backToReady = new List<string>();
        if (jobIds.Count > 0)
        {
            var jobs = await db.Jobs.Where(j => jobIds.Contains(j.Id)).ToListAsync(cancellationToken);
            foreach (var job in jobs.Where(j => j.Status == JobStatus.Shipped))
            {
                job.SetStatus(JobStatus.Rewound, userId, now);
                backToReady.Add(job.JobNumber);
            }
        }

        var order = await db.SalesOrders
            .Include(o => o.Lines)
            .SingleAsync(o => o.Id == shipment.SalesOrderId, cancellationToken);
        var fullyShipped = order.Lines.Count > 0
            && order.Lines.All(l => shippedByLine.GetValueOrDefault(l.Id) >= l.Quantity);
        var reopened = !fullyShipped && order.ReopenAfterShipmentVoid(userId, now);
        await db.SaveChangesAsync(cancellationToken);

        await invoiceService.SyncDraftShippingAsync(shipment.SalesOrderId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        var draft = await db.Invoices.AsNoTracking()
            .Where(i => i.SalesOrderId == shipment.SalesOrderId && i.Status == InvoiceStatus.Draft && i.QbExportedAt == null)
            .Select(i => new { i.InvoiceNumber, i.ShippingAmount })
            .FirstOrDefaultAsync(cancellationToken);
        return new ShipmentVoidResult(
            shipment.ShipmentNumber,
            order.OrderNumber,
            backToReady.Order(StringComparer.Ordinal).ToList(),
            reopened,
            draft?.InvoiceNumber,
            draft?.ShippingAmount);
    }

    /// <summary>A package-less shipment of the order this recent is added to rather than starting a
    /// new one, so lines marked shipped one at a time on the same day go out as one shipment — one
    /// local delivery fee, not one per line. A rolling window, so a late-afternoon hand-off doesn't
    /// split at the UTC date line.</summary>
    public static readonly TimeSpan PackagelessShipmentWindow = TimeSpan.FromHours(12);

    /// <summary>
    /// Marks an order shipped without packages or tracking (pickups and other hand-offs):
    /// records every ready line's remaining quantity on a package-less shipment (the order's one from
    /// the last <see cref="PackagelessShipmentWindow"/> when there is one), advances the jobs to
    /// Shipped, and rolls up the sales-order status. Refused when the order's method needs the
    /// shipment recorded with packages.
    /// </summary>
    public async Task<Shipment> MarkShippedAsync(Guid salesOrderId, CancellationToken cancellationToken = default)
    {
        var userId = RequireUserId();
        var now = DateTime.UtcNow;

        var order = await GetOrderForManualShipmentAsync(salesOrderId, cancellationToken)
            ?? throw new InvalidOperationException("Order not found.");

        if (await RequiresShipmentRecordAsync(salesOrderId, cancellationToken))
        {
            throw new ShipmentRecordRequiredException(
                salesOrderId, ShipmentRecordRequiredMessage(order.OrderNumber, order.ShippingMethodName));
        }

        var readyLines = order.Lines.Where(l => l.IsReady && l.QuantityRemaining > 0).ToList();
        if (readyLines.Count == 0)
        {
            throw new InvalidOperationException("Nothing on this order is ready to ship.");
        }

        // One-click shipping is all-or-nothing: every line must be ready (or already shipped).
        // Partial orders go through the record-shipment form where lines are picked explicitly.
        if (order.Lines.Any(l => !l.IsReady && l.QuantityRemaining > 0))
        {
            throw new InvalidOperationException("All items must be ready before the order can be marked shipped without packages.");
        }

        var shipment = await GetOrStartPackagelessShipmentAsync(salesOrderId, order.DefaultShipTo, userId, now, cancellationToken);
        foreach (var line in readyLines)
        {
            var shipmentLine = ShipmentLine.Create(
                Guid.NewGuid(), shipment.Id, line.SalesOrderLineId, line.JobId, line.QuantityRemaining, userId, now);
            shipment.AddLine(shipmentLine);
            db.ShipmentLines.Add(shipmentLine);
        }

        var billing = await GetBillingContextAsync(salesOrderId, cancellationToken);
        shipment.ComputeBilledShipping(billing.ShippingMethodType, billing.Settings);

        var jobIds = readyLines.Where(l => l.JobId.HasValue).Select(l => l.JobId!.Value).Distinct().ToList();
        if (jobIds.Count > 0)
        {
            var jobs = await db.Jobs.Where(j => jobIds.Contains(j.Id)).ToListAsync(cancellationToken);
            foreach (var job in jobs.Where(j => j.Status < JobStatus.Shipped))
            {
                job.AdvanceStatus(JobStatus.Shipped, userId, now);
            }
        }

        await db.SaveChangesAsync(cancellationToken);

        // Roll up the order status after the lines are persisted, so the query sees this shipment.
        await UpdateSalesOrderStatusAsync(salesOrderId, userId, now, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);

        // The draft invoice's shipping follows the shipments' billed shipping (no SO unlock).
        await invoiceService.SyncDraftShippingAsync(salesOrderId, cancellationToken);
        return shipment;
    }

    /// <summary>
    /// Production marked a job shipped (job page, jobs list, status dropdown). On an order whose
    /// method doesn't need a shipment record, records the job's unshipped quantity on a package-less
    /// shipment (the order's one from the last <see cref="PackagelessShipmentWindow"/> when there is
    /// one), then rolls up the order status and the draft invoice's shipping. Moving the job's own
    /// status is the caller's job. Also how a job marked shipped before this rule is put right.
    /// </summary>
    /// <returns>The shipment the job went on, or null when its line has nothing left to ship.</returns>
    /// <exception cref="ShipmentRecordRequiredException">The method needs the shipment recorded with
    /// packages, tracking and carrier cost — as does an order with no method, which bills as a
    /// carrier shipment.</exception>
    public async Task<Shipment?> RecordJobShippedAsync(Guid jobId, CancellationToken cancellationToken = default)
    {
        var userId = RequireUserId();
        var now = DateTime.UtcNow;
        var state = await GetJobShippingStateAsync(jobId, cancellationToken)
            ?? throw new InvalidOperationException("Job not found.");
        if (state.QuantityRemaining == 0)
        {
            return null;
        }

        if (state.RequiresShipmentRecord)
        {
            throw new ShipmentRecordRequiredException(
                state.SalesOrderId, ShipmentRecordRequiredMessage(state.OrderNumber, state.ShippingMethodName));
        }

        var lineId = await db.Jobs.AsNoTracking()
            .Where(j => j.Id == jobId)
            .Select(j => j.SalesOrderLineId)
            .SingleAsync(cancellationToken);
        var shipTo = (await GetOrderForManualShipmentAsync(state.SalesOrderId, cancellationToken))!.DefaultShipTo;
        var shipment = await GetOrStartPackagelessShipmentAsync(state.SalesOrderId, shipTo, userId, now, cancellationToken);
        var shipmentLine = ShipmentLine.Create(
            Guid.NewGuid(), shipment.Id, lineId, jobId, state.QuantityRemaining, userId, now);
        shipment.AddLine(shipmentLine);
        db.ShipmentLines.Add(shipmentLine);

        var billing = await GetBillingContextAsync(state.SalesOrderId, cancellationToken);
        shipment.ComputeBilledShipping(billing.ShippingMethodType, billing.Settings);
        await db.SaveChangesAsync(cancellationToken);

        // Roll up the order status after the line is persisted, so the query sees this shipment.
        await UpdateSalesOrderStatusAsync(state.SalesOrderId, userId, now, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await invoiceService.SyncDraftShippingAsync(state.SalesOrderId, cancellationToken);
        return shipment;
    }

    /// <summary>The job's order line against its recorded (non-pending) shipments, and whether the
    /// order's method lets Mark shipped record the shipment by itself.</summary>
    public async Task<JobShippingState?> GetJobShippingStateAsync(Guid jobId, CancellationToken cancellationToken = default)
    {
        var row = await db.Jobs.AsNoTracking()
            .Where(j => j.Id == jobId)
            .Select(j => new
            {
                j.SalesOrderLineId,
                j.SalesOrderLine.SalesOrderId,
                j.SalesOrderLine.SalesOrder.OrderNumber,
                MethodName = j.SalesOrderLine.SalesOrder.ShippingMethod == null
                    ? null
                    : j.SalesOrderLine.SalesOrder.ShippingMethod.Name,
                RequiresRecord = j.SalesOrderLine.SalesOrder.ShippingMethod == null
                    || j.SalesOrderLine.SalesOrder.ShippingMethod.RequiresShipmentRecord,
                j.SalesOrderLine.Quantity
            })
            .SingleOrDefaultAsync(cancellationToken);
        if (row is null)
        {
            return null;
        }

        var shipped = await db.ShipmentLines.AsNoTracking()
            .Where(l => l.SalesOrderLineId == row.SalesOrderLineId && l.Shipment.Status != ShipmentStatus.Pending && l.Shipment.Status != ShipmentStatus.Voided)
            .SumAsync(l => (int?)l.QuantityShipped, cancellationToken) ?? 0;
        return new JobShippingState(
            row.SalesOrderId, row.OrderNumber, row.MethodName, row.RequiresRecord, row.Quantity, shipped);
    }

    /// <summary>Whether the order is shipped only by recording the shipment with packages: its
    /// method says so, or it has no method (billed as a carrier shipment).</summary>
    public async Task<bool> RequiresShipmentRecordAsync(Guid salesOrderId, CancellationToken cancellationToken = default) =>
        await db.SalesOrders.AsNoTracking()
            .Where(o => o.Id == salesOrderId)
            .Select(o => o.ShippingMethod == null || o.ShippingMethod.RequiresShipmentRecord)
            .SingleOrDefaultAsync(cancellationToken);

    public static string ShipmentRecordRequiredMessage(string orderNumber, string? shippingMethodName) =>
        shippingMethodName is null
            ? $"{orderNumber} has no shipping method, so it ships as a carrier shipment: it's marked shipped when the shipment is recorded with its packages, tracking and carrier cost (Shipments → Record shipment)."
            : $"{orderNumber} ships by {shippingMethodName}: it's marked shipped when the shipment is recorded with its packages, tracking and carrier cost (Shipments → Record shipment).";

    /// <summary>The order's package-less shipment from the last <see cref="PackagelessShipmentWindow"/>
    /// (tracked, lines loaded), else a new one already marked shipped without packages and added to
    /// the context.</summary>
    private async Task<Shipment> GetOrStartPackagelessShipmentAsync(
        Guid salesOrderId,
        ShippingAddress shipTo,
        Guid userId,
        DateTime now,
        CancellationToken cancellationToken)
    {
        var since = now - PackagelessShipmentWindow;
        var recent = await db.Shipments
            .Include(s => s.Lines)
            .Where(s => s.SalesOrderId == salesOrderId
                && s.Status == ShipmentStatus.InTransit
                && !s.Packages.Any()
                && s.CreatedAt >= since)
            .OrderByDescending(s => s.CreatedAt)
            .FirstOrDefaultAsync(cancellationToken);
        if (recent is not null)
        {
            return recent;
        }

        var shipment = Shipment.CreatePending(
            Guid.NewGuid(),
            await documentNumbers.NextShipmentNumberAsync(cancellationToken),
            salesOrderId,
            DateOnly.FromDateTime(now),
            Carrier.Other,
            null,
            null,
            await GetCompanyShipFromAsync(cancellationToken),
            shipTo,
            shipToAddressId: null,
            totalDeclaredValue: 0m,
            BillingType.Sender,
            null,
            userId,
            now);
        shipment.MarkShippedWithoutPackages(userId, now);
        db.Shipments.Add(shipment);
        return shipment;
    }

    /// <summary>
    /// How far the order has shipped, per line, for the shipment page's Mark order shipped card.
    /// </summary>
    public async Task<OrderShipProgress?> GetOrderShipProgressAsync(
        Guid salesOrderId,
        CancellationToken cancellationToken = default)
    {
        var order = await db.SalesOrders.AsNoTracking()
            .Where(o => o.Id == salesOrderId)
            .Select(o => new { o.OrderNumber, o.Status })
            .SingleOrDefaultAsync(cancellationToken);
        if (order is null)
        {
            return null;
        }

        var shippedByLine = await ShippedByLineAsync(salesOrderId, cancellationToken);
        var lines = (await db.SalesOrderLines.AsNoTracking()
                .Where(l => l.SalesOrderId == salesOrderId)
                .OrderBy(l => l.LineNumber)
                .Select(l => new { l.Id, l.LineNumber, Description = l.Description ?? l.Product.Description, l.Quantity })
                .ToListAsync(cancellationToken))
            .Select(l => new OrderShipProgressLine(l.LineNumber, l.Description, l.Quantity, shippedByLine.GetValueOrDefault(l.Id)))
            .ToList();
        return new OrderShipProgress(salesOrderId, order.OrderNumber, order.Status, lines);
    }

    /// <summary>
    /// Marks the order Shipped although a line shipped short of its ordered quantity — an
    /// under-run, which is normal in label printing. No new shipment is created; the order's
    /// status moves to Shipped, which lets its invoice bill (E6). Every line must already have
    /// shipped something on a recorded shipment.
    /// </summary>
    public async Task MarkOrderShippedAsync(Guid salesOrderId, CancellationToken cancellationToken = default)
    {
        var userId = RequireUserId();
        var order = await db.SalesOrders
            .Include(o => o.Lines)
            .SingleOrDefaultAsync(o => o.Id == salesOrderId, cancellationToken)
            ?? throw new InvalidOperationException("Order not found.");
        if (order.Status is SalesOrderStatus.Cancelled)
        {
            throw new InvalidOperationException("A cancelled order can't be marked shipped.");
        }

        if (order.Status >= SalesOrderStatus.Shipped)
        {
            return;
        }

        var shippedByLine = await ShippedByLineAsync(salesOrderId, cancellationToken);
        var nothingShipped = order.Lines
            .Where(l => shippedByLine.GetValueOrDefault(l.Id) <= 0)
            .OrderBy(l => l.LineNumber)
            .Select(l => l.LineNumber)
            .ToList();
        if (order.Lines.Count == 0)
        {
            throw new InvalidOperationException("This order has no lines to ship.");
        }

        if (nothingShipped.Count > 0)
        {
            throw new InvalidOperationException(
                $"Line {string.Join(", ", nothingShipped)} hasn't shipped anything yet — record a shipment for it first.");
        }

        order.AdvanceStatus(SalesOrderStatus.Shipped, userId, DateTime.UtcNow);
        await db.SaveChangesAsync(cancellationToken);
    }

    private async Task<Dictionary<Guid, int>> ShippedByLineAsync(Guid salesOrderId, CancellationToken cancellationToken) =>
        await db.ShipmentLines.AsNoTracking()
            .Where(l => l.Shipment.SalesOrderId == salesOrderId && l.Shipment.Status != ShipmentStatus.Pending && l.Shipment.Status != ShipmentStatus.Voided)
            .GroupBy(l => l.SalesOrderLineId)
            .Select(g => new { SalesOrderLineId = g.Key, Quantity = g.Sum(l => l.QuantityShipped) })
            .ToDictionaryAsync(x => x.SalesOrderLineId, x => x.Quantity, cancellationToken);

    /// <summary>Enters or corrects the carrier's actual charge on a recorded shipment.</summary>
    public async Task SetCarrierCostAsync(
        Guid shipmentId,
        decimal? carrierCost,
        CancellationToken cancellationToken = default)
    {
        var userId = RequireUserId();
        var shipment = await db.Shipments.SingleOrDefaultAsync(s => s.Id == shipmentId, cancellationToken)
            ?? throw new InvalidOperationException("Shipment not found.");
        var billing = await GetBillingContextAsync(shipment.SalesOrderId, cancellationToken);
        shipment.SetCarrierCost(carrierCost, billing.ShippingMethodType, billing.Settings, userId, DateTime.UtcNow);
        await db.SaveChangesAsync(cancellationToken);
        await invoiceService.SyncDraftShippingAsync(shipment.SalesOrderId, cancellationToken);
    }

    /// <summary>The order's shipping method and the shop's shipping-charge settings — everything
    /// billed shipping is derived from.</summary>
    public async Task<ShipmentBillingContext> GetBillingContextAsync(
        Guid salesOrderId,
        CancellationToken cancellationToken = default)
    {
        var method = await db.SalesOrders.AsNoTracking()
            .Where(o => o.Id == salesOrderId && o.ShippingMethod != null)
            .Select(o => new { o.ShippingMethod!.Name, o.ShippingMethod.MethodType })
            .FirstOrDefaultAsync(cancellationToken);
        var settings = await db.GeneralSettings.AsNoTracking()
            .Select(g => new ShippingBillingSettings(g.LocalDeliveryFee, g.CarrierCostMultiplier, g.UpsMinimumCharge))
            .FirstOrDefaultAsync(cancellationToken) ?? ShippingBillingSettings.Default;
        return new ShipmentBillingContext(method?.Name, method?.MethodType, settings);
    }

    private async Task UpdateSalesOrderStatusAsync(
        Guid salesOrderId,
        Guid userId,
        DateTime now,
        CancellationToken cancellationToken)
    {
        var order = await db.SalesOrders
            .Include(o => o.Lines)
            .SingleAsync(o => o.Id == salesOrderId, cancellationToken);

        var shippedByLine = await db.ShipmentLines.AsNoTracking()
            .Where(l => l.Shipment.SalesOrderId == salesOrderId
                && l.Shipment.Status != ShipmentStatus.Pending && l.Shipment.Status != ShipmentStatus.Voided)
            .GroupBy(l => l.SalesOrderLineId)
            .Select(g => new { SalesOrderLineId = g.Key, Quantity = g.Sum(l => l.QuantityShipped) })
            .ToDictionaryAsync(x => x.SalesOrderLineId, x => x.Quantity, cancellationToken);

        var fullyShipped = order.Lines.All(line =>
            shippedByLine.TryGetValue(line.Id, out var shipped) && shipped >= line.Quantity);

        if (fullyShipped && order.Status < SalesOrderStatus.Shipped)
        {
            order.AdvanceStatus(SalesOrderStatus.Shipped, userId, now);
        }
        else if (order.Status == SalesOrderStatus.Open)
        {
            order.AdvanceStatus(SalesOrderStatus.InProduction, userId, now);
        }
    }

    /// <summary>Builds the ship-from snapshot from the company address in General Settings.</summary>
    private async Task<ShippingAddress> GetCompanyShipFromAsync(CancellationToken cancellationToken)
    {
        var settings = await db.GeneralSettings.AsNoTracking().FirstOrDefaultAsync(cancellationToken);
        return new ShippingAddress(
            settings?.CompanyName,
            settings?.AddressLine1,
            settings?.AddressLine2,
            settings?.City,
            settings?.State,
            settings?.Zip,
            "US");
    }

    private Guid RequireUserId() =>
        currentUser.UserId ?? throw new InvalidOperationException("User is not authenticated.");
}
