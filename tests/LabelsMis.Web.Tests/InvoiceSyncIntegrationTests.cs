using FluentAssertions;
using LabelsMis.Domain.Entities;
using LabelsMis.Domain.Enums;
using LabelsMis.Domain.Invoicing;
using LabelsMis.Domain.ValueObjects;
using LabelsMis.Infrastructure.Persistence;
using LabelsMis.Web.Services;
using LabelsMis.Web.Services.Invoices;
using LabelsMis.Web.Services.Pdfs;
using LabelsMis.Web.Services.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace LabelsMis.Web.Tests;

/// <summary>
/// Integration tests for keeping invoices in step with sales order price edits:
/// draft invoices are rebuilt by <see cref="InvoiceService.SyncDraftFromSalesOrderAsync"/>,
/// sent invoices are skipped, and voiding unblocks generating a replacement.
/// Requires the PostgreSQL test database (same convention as LabelsMis.Infrastructure.Tests).
/// </summary>
public class InvoiceSyncIntegrationTests : IAsyncLifetime
{
    private static readonly Guid TestUserId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private LabelsMisDbContext _db = null!;
    private InvoiceService _invoiceService = null!;

    public async Task InitializeAsync()
    {
        var connectionString = Environment.GetEnvironmentVariable("ConnectionStrings__Default")
            ?? "Host=localhost;Port=5432;Database=labels_mis_test;Username=labels_mis;Password=test_password";

        try
        {
            var options = new DbContextOptionsBuilder<LabelsMisDbContext>()
                .UseNpgsql(connectionString)
                .Options;

            _db = new LabelsMisDbContext(options);
            await _db.Database.MigrateAsync();
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                "Integration tests require PostgreSQL. Start docker compose or set ConnectionStrings__Default.", ex);
        }

        if (!await _db.Users.AnyAsync(u => u.Id == TestUserId))
        {
            _db.Users.Add(new Infrastructure.Identity.ApplicationUser
            {
                Id = TestUserId,
                UserName = "test@labels-mis.local",
                Email = "test@labels-mis.local",
                EmailConfirmed = true,
                NormalizedEmail = "TEST@LABELS-MIS.LOCAL",
                NormalizedUserName = "TEST@LABELS-MIS.LOCAL"
            });
            await _db.SaveChangesAsync();
        }

        // Null settings fall back to InvoiceOptions.DefaultTaxRate, keeping the expected
        // tax math independent of whatever GeneralSettings row the test database carries.
        var settings = new StubGeneralSettingsService(null);
        var currentUser = new StubCurrentUserService(TestUserId);
        _invoiceService = new InvoiceService(
            _db,
            currentUser,
            new DocumentNumberService(_db),
            settings,
            Options.Create(new InvoiceOptions()),
            new LabelsMis.Web.Services.Email.DocumentEmailService(_db, currentUser, new NoopEmailSender()),
            new LabelsMis.Web.Pdf.InvoicePdfGenerator(settings, new TempPdfStorage(null!)));
    }

    public async Task DisposeAsync() => await _db.DisposeAsync();

    [Fact]
    public async Task PriceEdit_RebuildsDraftInvoiceLinesAndTotals()
    {
        var order = await SeedOrderAsync(quantity: 1000, unitPrice: 0.50m, chargeAmount: 75m);
        var invoice = await _invoiceService.CreateFromSalesOrderAsync(order.Id);

        invoice.Subtotal.Should().Be(575m);
        invoice.Lines.Should().HaveCount(2);

        var line = await _db.SalesOrderLines.SingleAsync(l => l.SalesOrderId == order.Id);
        line.Update(1000, 0.60m, null, TestUserId, DateTime.UtcNow);
        await _db.SaveChangesAsync();

        var result = await _invoiceService.SyncDraftFromSalesOrderAsync(order.Id);

        result.Outcome.Should().Be(InvoiceSyncOutcome.Updated);
        result.InvoiceNumber.Should().Be(invoice.InvoiceNumber);

        var lines = await _db.InvoiceLines.AsNoTracking()
            .Where(l => l.InvoiceId == invoice.Id)
            .OrderBy(l => l.LineNumber)
            .ToListAsync();
        lines.Should().HaveCount(2, "the old lines are replaced, not appended to");
        lines[0].UnitPrice.Should().Be(0.60m);
        lines[0].LineTotal.Should().Be(600m);
        lines[1].LineTotal.Should().Be(75m);

        var reloaded = await _db.Invoices.AsNoTracking().SingleAsync(i => i.Id == invoice.Id);
        reloaded.Subtotal.Should().Be(675m);
        reloaded.TaxAmount.Should().Be(Math.Round(675m * 0.0825m, 4, MidpointRounding.AwayFromZero));
        reloaded.Total.Should().Be(reloaded.Subtotal + reloaded.TaxAmount + reloaded.ShippingAmount);
        reloaded.BalanceDue.Should().Be(reloaded.Total);
        reloaded.Status.Should().Be(InvoiceStatus.Draft);
    }

    [Fact]
    public async Task SentInvoice_IsSkipped_AndVoidingAllowsReplacementAtCurrentPrices()
    {
        var order = await SeedOrderAsync(quantity: 500, unitPrice: 0.40m, chargeAmount: null);
        var original = await _invoiceService.CreateFromSalesOrderAsync(order.Id);

        var tracked = await _db.Invoices.SingleAsync(i => i.Id == original.Id);
        tracked.MarkSent(null, TestUserId, DateTime.UtcNow);
        await _db.SaveChangesAsync();

        var line = await _db.SalesOrderLines.SingleAsync(l => l.SalesOrderId == order.Id);
        line.Update(500, 0.55m, null, TestUserId, DateTime.UtcNow);
        await _db.SaveChangesAsync();

        var result = await _invoiceService.SyncDraftFromSalesOrderAsync(order.Id);

        result.Outcome.Should().Be(InvoiceSyncOutcome.SkippedSent);
        (await _db.InvoiceLines.AsNoTracking().SingleAsync(l => l.InvoiceId == original.Id))
            .UnitPrice.Should().Be(0.40m, "a sent invoice must not be rewritten");

        await _invoiceService.VoidAsync(original.Id, "Price correction", default);

        var replacement = await _invoiceService.CreateFromSalesOrderAsync(order.Id);

        replacement.Id.Should().NotBe(original.Id);
        replacement.InvoiceNumber.Should().NotBe(original.InvoiceNumber);
        replacement.Status.Should().Be(InvoiceStatus.Draft);
        replacement.Subtotal.Should().Be(275m, "the replacement bills the order's current prices");

        // While the replacement is live, generating again must return it, not another invoice.
        (await _invoiceService.CreateFromSalesOrderAsync(order.Id)).Id.Should().Be(replacement.Id);
    }

    [Fact]
    public async Task CopyAsync_ClonesLinesChargesAndSpec_IntoNewOpenOrderWithDraftInvoice()
    {
        var source = await SeedOrderAsync(quantity: 2000, unitPrice: 0.25m, chargeAmount: 50m, withSpec: true);

        // CopyAsync only touches db, documentNumbers, and invoiceService — the other
        // collaborators may be null in this test and would fail loudly if that changed.
        var salesOrderService = new LabelsMis.Web.Services.SalesOrders.SalesOrderService(
            _db,
            new StubCurrentUserService(TestUserId),
            new DocumentNumberService(_db),
            null!,
            _invoiceService,
            null!,
            null!);

        var copy = await salesOrderService.CopyAsync(source.Id);

        copy.Id.Should().NotBe(source.Id);
        copy.OrderNumber.Should().NotBe(source.OrderNumber);
        copy.Status.Should().Be(SalesOrderStatus.Open);
        copy.CustomerId.Should().Be(source.CustomerId);
        copy.CustomerPoNumber.Should().BeNull();
        copy.RequestedShipDate.Should().BeNull();
        copy.SourceEstimateId.Should().BeNull();

        var copiedLines = await _db.SalesOrderLines.AsNoTracking()
            .Where(l => l.SalesOrderId == copy.Id)
            .ToListAsync();
        copiedLines.Should().HaveCount(1);
        copiedLines[0].Quantity.Should().Be(2000);
        copiedLines[0].UnitPrice.Should().Be(0.25m);
        copiedLines[0].ProductId.Should().Be(source.Lines.First().ProductId);
        copiedLines[0].Spec.Should().NotBeNull("the label spec is carried to the copy");
        copiedLines[0].Spec!.LabelAcrossIn.Should().Be(4m);

        var copiedCharges = await _db.SalesOrderCharges.AsNoTracking()
            .Where(c => c.SalesOrderId == copy.Id)
            .ToListAsync();
        copiedCharges.Should().HaveCount(1);
        copiedCharges[0].UnitPrice.Should().Be(50m);

        var invoice = await _db.Invoices.AsNoTracking()
            .SingleAsync(i => i.SalesOrderId == copy.Id);
        invoice.Status.Should().Be(InvoiceStatus.Draft);
        invoice.Subtotal.Should().Be(2000 * 0.25m + 50m);
    }

    [Fact]
    public async Task DraftInvoiceShipping_FollowsBilledShipping_OverrideWins_AndNeverRewritesSent()
    {
        var fedex = await SeedMethodAsync(ShippingMethodType.Carrier);
        var order = await SeedOrderAsync(quantity: 1000, unitPrice: 0.50m, chargeAmount: null,
            shippingMethodId: fedex, shippingCost: 35m);
        var invoice = await _invoiceService.CreateFromSalesOrderAsync(order.Id);
        invoice.ShippingAmount.Should().Be(35m, "before anything ships the invoice carries the quote");

        // Shipped without a carrier cost: pending, the quote stays.
        var shipment = await SeedShippedShipmentAsync(order.Id, ShippingMethodType.Carrier, carrierCost: null);
        (await _invoiceService.SyncDraftShippingAsync(order.Id)).Outcome.Should().Be(InvoiceSyncOutcome.Updated);
        var detail = await _invoiceService.GetDetailAsync(invoice.Id);
        detail!.Invoice.ShippingAmount.Should().Be(35m);
        detail.Shipping!.IsPending.Should().BeTrue();
        detail.Shipping.PendingShipmentNumbers.Should().Equal(shipment.ShipmentNumber);

        // Carrier cost $20 -> billed $30 replaces the quote; total and balance move with it.
        var tracked = await _db.Shipments.SingleAsync(s => s.Id == shipment.Id);
        tracked.SetCarrierCost(20m, ShippingMethodType.Carrier, LabelsMis.Domain.Shipping.ShippingBillingSettings.Default,
            TestUserId, DateTime.UtcNow);
        await _db.SaveChangesAsync();
        await _invoiceService.SyncDraftShippingAsync(order.Id);
        var reloaded = await _db.Invoices.AsNoTracking().SingleAsync(i => i.Id == invoice.Id);
        reloaded.ShippingAmount.Should().Be(30m);
        reloaded.Total.Should().Be(reloaded.Subtotal + reloaded.TaxAmount + 30m);
        reloaded.BalanceDue.Should().Be(reloaded.Total);

        // A price edit (the SO-unlock path) keeps the shipment-derived shipping.
        var line = await _db.SalesOrderLines.SingleAsync(l => l.SalesOrderId == order.Id);
        line.Update(1000, 0.60m, null, TestUserId, DateTime.UtcNow);
        await _db.SaveChangesAsync();
        await _invoiceService.SyncDraftFromSalesOrderAsync(order.Id);
        (await _db.Invoices.AsNoTracking().SingleAsync(i => i.Id == invoice.Id)).ShippingAmount.Should().Be(30m);

        // Manual override wins; clearing it returns to the billed shipping.
        await _invoiceService.SetShippingOverrideAsync(invoice.Id, 12.5m);
        await _invoiceService.SyncDraftShippingAsync(order.Id);
        (await _db.Invoices.AsNoTracking().SingleAsync(i => i.Id == invoice.Id)).ShippingAmount.Should().Be(12.5m);
        await _invoiceService.SetShippingOverrideAsync(invoice.Id, null);
        (await _db.Invoices.AsNoTracking().SingleAsync(i => i.Id == invoice.Id)).ShippingAmount.Should().Be(30m);

        // Once sent, a later carrier-cost correction never rewrites it.
        var sent = await _db.Invoices.SingleAsync(i => i.Id == invoice.Id);
        sent.MarkSent(null, TestUserId, DateTime.UtcNow);
        tracked.SetCarrierCost(40m, ShippingMethodType.Carrier, LabelsMis.Domain.Shipping.ShippingBillingSettings.Default,
            TestUserId, DateTime.UtcNow);
        await _db.SaveChangesAsync();
        (await _invoiceService.SyncDraftShippingAsync(order.Id)).Outcome.Should().Be(InvoiceSyncOutcome.SkippedSent);
        (await _db.Invoices.AsNoTracking().SingleAsync(i => i.Id == invoice.Id)).ShippingAmount.Should().Be(30m);
    }

    [Fact]
    public async Task DraftInvoiceShipping_SumsShipments_AndDerivesLegacyShipments()
    {
        var pickup = await SeedMethodAsync(ShippingMethodType.Pickup);
        var order = await SeedOrderAsync(quantity: 500, unitPrice: 0.40m, chargeAmount: null,
            shippingMethodId: pickup, shippingCost: 0m);
        var invoice = await _invoiceService.CreateFromSalesOrderAsync(order.Id);

        // A shipment recorded before billed shipping existed (BilledShipping null) on a pickup
        // order is derived as $0 rather than left pending.
        await SeedShippedShipmentAsync(order.Id, methodType: null, carrierCost: null);
        await _invoiceService.SyncDraftShippingAsync(order.Id);
        var detail = await _invoiceService.GetDetailAsync(invoice.Id);
        detail!.Shipping!.Source.Should().Be(LabelsMis.Domain.Shipping.InvoiceShippingSource.Shipments);
        detail.Invoice.ShippingAmount.Should().Be(0m);

        // Exported invoices are skipped too.
        var exported = await _db.Invoices.SingleAsync(i => i.Id == invoice.Id);
        exported.MarkExported(DateTime.UtcNow, TestUserId, DateTime.UtcNow);
        await _db.SaveChangesAsync();
        (await _invoiceService.SyncDraftShippingAsync(order.Id)).Outcome.Should().Be(InvoiceSyncOutcome.SkippedExported);
    }

    [Fact]
    public async Task DraftInvoiceShipping_TwoShipments_AreSummed()
    {
        var fedex = await SeedMethodAsync(ShippingMethodType.Carrier);
        var order = await SeedOrderAsync(quantity: 800, unitPrice: 0.30m, chargeAmount: null,
            shippingMethodId: fedex, shippingCost: 35m);
        var invoice = await _invoiceService.CreateFromSalesOrderAsync(order.Id);

        await SeedShippedShipmentAsync(order.Id, ShippingMethodType.Carrier, carrierCost: 20m);
        await SeedShippedShipmentAsync(order.Id, ShippingMethodType.Carrier, carrierCost: 10m);
        await _invoiceService.SyncDraftShippingAsync(order.Id);

        (await _db.Invoices.AsNoTracking().SingleAsync(i => i.Id == invoice.Id)).ShippingAmount.Should().Be(45m);
    }

    [Fact]
    public async Task Readiness_WaitsUntilShipped_UnderRunReadyOnceOrderMarkedShipped_BulkExportSkipsWaiting()
    {
        var pickup = await SeedMethodAsync(ShippingMethodType.Pickup);
        var order = await SeedOrderAsync(quantity: 1000, unitPrice: 0.50m, chargeAmount: null,
            shippingMethodId: pickup, shippingCost: 0m);
        var invoice = await _invoiceService.CreateFromSalesOrderAsync(order.Id);
        var shipments = new LabelsMis.Web.Services.Shipments.ShipmentService(
            _db, new StubCurrentUserService(TestUserId), new DocumentNumberService(_db), _invoiceService);

        (await _invoiceService.GetWaitingReasonsAsync(invoice.Id)).Should().Equal("Not shipped yet (0 of 1 lines)");
        (await _invoiceService.MarkExportedAsync([invoice.Id])).Should().Be(0, "bulk export acts only on Ready");

        // Under-run: 950 of 1,000 went out. Still waiting (the order bills once, when shipped),
        // and the reason says how to finish it.
        var line = await _db.SalesOrderLines.SingleAsync(l => l.SalesOrderId == order.Id);
        var shipment = await SeedShippedShipmentAsync(order.Id, ShippingMethodType.Pickup, carrierCost: null);
        _db.ShipmentLines.Add(ShipmentLine.Create(Guid.NewGuid(), shipment.Id, line.Id, null, 950, TestUserId, DateTime.UtcNow));
        await _db.SaveChangesAsync();
        (await _invoiceService.GetWaitingReasonsAsync(invoice.Id)).Should().ContainSingle()
            .Which.Should().Be($"Not shipped yet (0 of 1 lines). {LabelsMis.Domain.Invoicing.InvoiceReadinessRules.UnderRunHint}");
        (await shipments.GetOrderShipProgressAsync(order.Id))!.CanMarkShipped.Should().BeTrue();

        // The shop marks the order shipped: Ready, and bulk export now takes it.
        await shipments.MarkOrderShippedAsync(order.Id);
        (await _db.SalesOrders.AsNoTracking().SingleAsync(o => o.Id == order.Id)).Status.Should().Be(SalesOrderStatus.Shipped);
        (await _invoiceService.GetWaitingReasonsAsync(invoice.Id)).Should().BeEmpty();
        (await _invoiceService.MarkExportedAsync([invoice.Id])).Should().Be(1);
    }

    [Fact]
    public async Task Readiness_NewCustomer_WaitsOnNewClientFormAndBillingContact_UntilSetUp()
    {
        var order = await SeedOrderAsync(quantity: 100, unitPrice: 1m, chargeAmount: null, customerSetUp: false);
        var invoice = await _invoiceService.CreateFromSalesOrderAsync(order.Id);
        await _invoiceService.SetBillBeforeShipAsync(invoice.Id, true);

        (await _invoiceService.GetWaitingReasonsAsync(invoice.Id)).Should().Equal(
            LabelsMis.Domain.Invoicing.CustomerBillingRules.NewClientFormBlocker,
            LabelsMis.Domain.Invoicing.CustomerBillingRules.NoBillingContactBlocker);

        var customer = await _db.Customers.SingleAsync(c => c.Id == order.CustomerId);
        customer.SetQuickBooksSetup(null, true, null, TestUserId, DateTime.UtcNow);
        _db.Contacts.Add(Contact.Create(Guid.NewGuid(), customer.Id, "Ann", "Payable", "ap@example.com",
            null, "Accounts Payable", false, true, TestUserId, DateTime.UtcNow));
        await _db.SaveChangesAsync();

        (await _invoiceService.GetWaitingReasonsAsync(invoice.Id)).Should().BeEmpty();
    }

    [Fact]
    public async Task Readiness_NoBillingContact_PrimaryContactsEmailStandsIn_WithAWarningOnThePreview()
    {
        var order = await SeedOrderAsync(quantity: 100, unitPrice: 1m, chargeAmount: null, customerSetUp: false);
        var invoice = await _invoiceService.CreateFromSalesOrderAsync(order.Id);
        await _invoiceService.SetBillBeforeShipAsync(invoice.Id, true);
        var customer = await _db.Customers.SingleAsync(c => c.Id == order.CustomerId);
        customer.SetQuickBooksSetup("QB-PRIMARY", true, null, TestUserId, DateTime.UtcNow);
        // A role that reads like billing no longer counts: only the Billing tick does.
        _db.Contacts.Add(Contact.Create(Guid.NewGuid(), customer.Id, "Pat", "Buyer", "buyer@example.com",
            null, "Billing", false, false, TestUserId, DateTime.UtcNow));
        await _db.SaveChangesAsync();

        (await _invoiceService.GetWaitingReasonsAsync(invoice.Id)).Should()
            .Equal(LabelsMis.Domain.Invoicing.CustomerBillingRules.NoBillingContactBlocker);

        _db.Contacts.Add(Contact.Create(Guid.NewGuid(), customer.Id, "Pia", "Primary", "owner@example.com",
            null, "Owner", true, false, TestUserId, DateTime.UtcNow));
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        (await _invoiceService.GetWaitingReasonsAsync(invoice.Id)).Should().BeEmpty();
        var mapping = new LabelsMis.Web.Services.QuickBooks.QuickBooksMappingService(_db, new StubCurrentUserService(TestUserId));
        var previews = new LabelsMis.Web.Services.QuickBooks.QuickBooksInvoiceService(_db, _invoiceService, mapping, new StubCurrentUserService(TestUserId));
        var preview = await previews.GetPreviewAsync(invoice.Id);
        preview!.BillingEmail.Should().Be("owner@example.com");
        preview.BillingEmailIsPrimaryFallback.Should().BeTrue();
        preview.Warnings.Should().Contain(w => w.StartsWith("No contact is ticked Billing"));
    }

    [Fact]
    public async Task QuickBooksMapping_MapsProductChargeAndShippingLines()
    {
        var order = await SeedOrderAsync(quantity: 1000, unitPrice: 0.50m, chargeAmount: 75m);
        var invoice = await _invoiceService.CreateFromSalesOrderAsync(order.Id);
        var service = new LabelsMis.Web.Services.QuickBooks.QuickBooksMappingService(_db, new StubCurrentUserService(TestUserId));

        var mapped = await service.MapInvoiceAsync(invoice.Id);

        mapped!.Lines.Select(l => (l.LineNumber, l.IsProductLine, l.Mapping.Item, l.Mapping.Class)).Should().Equal(
            (1, true, "Sales", "Roll Label"),
            (2, false, "Die Creation", "Roll Label"));
        mapped.Shipping.Item.Should().Be("Shipping");
        mapped.Shipping.Class.Should().Be("Shipping", "the shipping line never inherits the job's class");
        mapped.Shipping.ClassSource.Should().Be("Shipping class");
        mapped.JobClass.Should().Be("Roll Label");
        (await service.MapInvoiceAsync(Guid.NewGuid())).Should().BeNull();
    }

    [Fact]
    public async Task QuickBooksPreview_ShapesTheInvoice_AppliesOverrides_AndKeepsThemThroughAPriceEdit()
    {
        var order = await SeedOrderAsync(quantity: 1000, unitPrice: 0.12345m, chargeAmount: 75m);
        var invoice = await _invoiceService.CreateFromSalesOrderAsync(order.Id);
        var mapping = new LabelsMis.Web.Services.QuickBooks.QuickBooksMappingService(_db, new StubCurrentUserService(TestUserId));
        var previews = new LabelsMis.Web.Services.QuickBooks.QuickBooksInvoiceService(_db, _invoiceService, mapping, new StubCurrentUserService(TestUserId));

        var preview = await previews.GetPreviewAsync(invoice.Id);

        preview!.DocNumber.Should().Be(invoice.InvoiceNumber);
        preview.QuickBooksCustomerId.Should().StartWith("QB-");
        preview.BillingEmail.Should().StartWith("ap-");
        preview.Terms.Should().Be("Net 30");
        preview.Lines.Select(l => (l.Item, l.Class, l.Quantity, l.Rate, l.Amount)).Should().Equal(
            ("Sales", "Roll Label", 1000, 0.1235m, 123.45m),
            ("Die Creation", "Roll Label", 1, 75m, 75m));
        preview.Total.Should().Be(198.45m + preview.Shipping.Amount);
        preview.Warnings.Should().Contain(w => w.Contains("key the amount, not the rate"),
            "the rate column keeps 4 decimals while the line total kept 1000 x 0.12345");
        preview.Status.Should().Be("Waiting");
        preview.Blockers.Should().Equal("Not shipped yet (0 of 1 lines)");
        (await previews.GetPreviewAsync(Guid.NewGuid())).Should().BeNull();

        // Override the charge line from the preview, then edit the order's price: the rebuilt draft keeps it.
        var charge = await _db.InvoiceLines.AsNoTracking().SingleAsync(l => l.InvoiceId == invoice.Id && l.SalesOrderLineId == null);
        var saved = await previews.SetLineOverridesAsync(invoice.Id, charge.Id, "Design", "Buyout");
        saved.Mapping.Item.Should().Be("Design");
        saved.Mapping.ClassSource.Should().Be("Override");
        var line = await _db.SalesOrderLines.SingleAsync(l => l.SalesOrderId == order.Id);
        line.Update(1000, 0.2m, null, TestUserId, DateTime.UtcNow);
        await _db.SaveChangesAsync();
        await _invoiceService.SyncDraftFromSalesOrderAsync(order.Id);
        _db.ChangeTracker.Clear();

        preview = await previews.GetPreviewAsync(invoice.Id);
        preview!.Lines[0].Amount.Should().Be(200m);
        preview.Lines[1].Should().Match<LabelsMis.Web.Services.QuickBooks.QbPreviewLine>(l =>
            l.Item == "Design" && l.Class == "Buyout" && l.ItemSource == "Override" && l.ItemOverride == "Design");

        // Once exported, the preview refuses changes.
        var exported = await _db.Invoices.SingleAsync(i => i.Id == invoice.Id);
        exported.MarkExported(DateTime.UtcNow, TestUserId, DateTime.UtcNow);
        await _db.SaveChangesAsync();
        var act = () => previews.SetLineOverridesAsync(invoice.Id, preview.Lines[1].InvoiceLineId, null, null);
        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    // Hey Lucky (2026-12-16): design is not taxable.

    [Fact]
    public async Task DesignCharge_IsNotTaxed_WhileTheLabelsAre()
    {
        var order = await SeedOrderAsync(quantity: 1000, unitPrice: 0.50m, chargeAmount: 75m, chargeDescription: "Artwork / design time (1 hr)");

        var invoice = await _invoiceService.CreateFromSalesOrderAsync(order.Id);

        var lines = await _db.InvoiceLines.AsNoTracking().Where(l => l.InvoiceId == invoice.Id).OrderBy(l => l.LineNumber).ToListAsync();
        lines.Select(l => (l.Description, l.TaxCode)).Should().Equal(
            ("Sync test labels", "TAX"),
            ("Artwork / design time (1 hr)", "NON"));
        invoice.Subtotal.Should().Be(575m, "the design charge is still billed");
        invoice.TaxAmount.Should().Be(Math.Round(500m * 0.0825m, 4, MidpointRounding.AwayFromZero), "tax on the labels only");
        invoice.Total.Should().Be(575m + invoice.TaxAmount + invoice.ShippingAmount);

        var detail = (await _invoiceService.GetDetailAsync(invoice.Id))!;
        detail.Invoice.Lines.Single(l => l.SalesOrderLineId == null).IsTaxable.Should().BeFalse();
        detail.Invoice.Lines.Single(l => l.SalesOrderLineId != null).IsTaxable.Should().BeTrue();
    }

    [Fact]
    public async Task DieCreationCharge_StaysTaxable()
    {
        var order = await SeedOrderAsync(quantity: 1000, unitPrice: 0.50m, chargeAmount: 75m, chargeDescription: "Die creation");

        var invoice = await _invoiceService.CreateFromSalesOrderAsync(order.Id);

        invoice.TaxAmount.Should().Be(Math.Round(575m * 0.0825m, 4, MidpointRounding.AwayFromZero));
        (await _db.InvoiceLines.AsNoTracking().Where(l => l.InvoiceId == invoice.Id).ToListAsync())
            .Should().OnlyContain(l => l.TaxCode == "TAX");
    }

    [Fact]
    public async Task TaxExemptCustomer_StillPaysNoTaxOnAnything()
    {
        var order = await SeedOrderAsync(quantity: 1000, unitPrice: 0.50m, chargeAmount: 75m, chargeDescription: "Artwork", taxExempt: true);

        var invoice = await _invoiceService.CreateFromSalesOrderAsync(order.Id);

        invoice.TaxAmount.Should().Be(0m);
        (await _db.InvoiceLines.AsNoTracking().Where(l => l.InvoiceId == invoice.Id).ToListAsync())
            .Should().OnlyContain(l => l.TaxCode == "NON");
    }

    [Fact]
    public async Task DesignCharge_PriceEditRebuild_KeepsItNonTaxable()
    {
        var order = await SeedOrderAsync(quantity: 1000, unitPrice: 0.50m, chargeAmount: 75m, chargeDescription: "Proof revisions");
        var invoice = await _invoiceService.CreateFromSalesOrderAsync(order.Id);

        var line = await _db.SalesOrderLines.SingleAsync(l => l.SalesOrderId == order.Id);
        line.Update(1000, 0.60m, null, TestUserId, DateTime.UtcNow);
        await _db.SaveChangesAsync();
        await _invoiceService.SyncDraftFromSalesOrderAsync(order.Id);

        var reloaded = await _db.Invoices.AsNoTracking().SingleAsync(i => i.Id == invoice.Id);
        reloaded.Subtotal.Should().Be(675m);
        reloaded.TaxAmount.Should().Be(Math.Round(600m * 0.0825m, 4, MidpointRounding.AwayFromZero));
        (await _db.InvoiceLines.AsNoTracking().SingleAsync(l => l.InvoiceId == invoice.Id && l.SalesOrderLineId == null))
            .TaxCode.Should().Be("NON");
    }

    [Fact]
    public async Task ItemOverrideToDesign_MakesTheLineNonTaxable_AndBack()
    {
        var order = await SeedOrderAsync(quantity: 1000, unitPrice: 0.50m, chargeAmount: 75m, chargeDescription: "Logo cleanup");
        var invoice = await _invoiceService.CreateFromSalesOrderAsync(order.Id);
        invoice.TaxAmount.Should().Be(Math.Round(575m * 0.0825m, 4, MidpointRounding.AwayFromZero), "no design keyword matches \"Logo cleanup\"");
        var mapping = new LabelsMis.Web.Services.QuickBooks.QuickBooksMappingService(_db, new StubCurrentUserService(TestUserId));
        var previews = new LabelsMis.Web.Services.QuickBooks.QuickBooksInvoiceService(_db, _invoiceService, mapping, new StubCurrentUserService(TestUserId));
        var charge = await _db.InvoiceLines.AsNoTracking().SingleAsync(l => l.InvoiceId == invoice.Id && l.SalesOrderLineId == null);

        // Sabrina sets the line's QuickBooks item to Design on the preview: it is design, so no tax.
        var saved = await previews.SetLineOverridesAsync(invoice.Id, charge.Id, "Design", null);
        saved.Mapping.LineType.Should().Be(LabelsMis.Domain.Invoicing.QbLineType.Design);
        _db.ChangeTracker.Clear();
        var after = await _db.Invoices.AsNoTracking().SingleAsync(i => i.Id == invoice.Id);
        after.TaxAmount.Should().Be(Math.Round(500m * 0.0825m, 4, MidpointRounding.AwayFromZero));
        after.Total.Should().Be(575m + after.TaxAmount + after.ShippingAmount);
        (await _db.InvoiceLines.AsNoTracking().SingleAsync(l => l.Id == charge.Id)).TaxCode.Should().Be("NON");
        var preview = (await previews.GetPreviewAsync(invoice.Id))!;
        preview.Lines.Single(l => l.InvoiceLineId == charge.Id).NonTaxable.Should().BeTrue();
        preview.Lines.Single(l => l.InvoiceLineId != charge.Id).NonTaxable.Should().BeFalse();

        // Back to the mapping: taxable again.
        await previews.SetLineOverridesAsync(invoice.Id, charge.Id, null, null);
        _db.ChangeTracker.Clear();
        (await _db.Invoices.AsNoTracking().SingleAsync(i => i.Id == invoice.Id)).TaxAmount
            .Should().Be(Math.Round(575m * 0.0825m, 4, MidpointRounding.AwayFromZero));
        (await _db.InvoiceLines.AsNoTracking().SingleAsync(l => l.Id == charge.Id)).TaxCode.Should().Be("TAX");
    }

    [Fact]
    public async Task Preview_TellsQuickBooksWhatTheInvoiceTaxed_WhenTheKeywordsChangedAfterTheDraftWasBuilt()
    {
        var order = await SeedOrderAsync(quantity: 1000, unitPrice: 0.50m, chargeAmount: 75m, chargeDescription: "Logo cleanup");
        var invoice = await _invoiceService.CreateFromSalesOrderAsync(order.Id);
        var taxedAll = Math.Round(575m * 0.0825m, 4, MidpointRounding.AwayFromZero);
        invoice.TaxAmount.Should().Be(taxedAll, "no design keyword matches \"Logo cleanup\" when the draft is built");
        var mapping = new LabelsMis.Web.Services.QuickBooks.QuickBooksMappingService(_db, new StubCurrentUserService(TestUserId));
        var previews = new LabelsMis.Web.Services.QuickBooks.QuickBooksInvoiceService(_db, _invoiceService, mapping, new StubCurrentUserService(TestUserId));
        var charge = await _db.InvoiceLines.AsNoTracking().SingleAsync(l => l.InvoiceId == invoice.Id && l.SalesOrderLineId == null);

        var defaultKeywords = await SetDesignKeywordsAsync(QuickBooksMapping.Default.DesignKeywords + ", logo");
        try
        {
            // The keyword now says design, but this draft taxed the line: QuickBooks must match the invoice, and the preview says so.
            var stale = (await previews.GetPreviewAsync(invoice.Id))!;
            var staleLine = stale.Lines.Single(l => l.InvoiceLineId == charge.Id);
            staleLine.LineType.Should().Be(nameof(QbLineType.Design));
            staleLine.NonTaxable.Should().BeFalse("the stored tax code (TAX) is what the invoice's tax and PDF used");
            stale.Warnings.Should().ContainSingle(w => w.Contains("Logo cleanup") && w.Contains("QuickBooks gets TAX") && w.Contains("Edit the order"));

            // A rebuild settles the codes under the current keywords; the disagreement is gone.
            await _invoiceService.SyncDraftFromSalesOrderAsync(order.Id);
            _db.ChangeTracker.Clear();
            (await _db.Invoices.AsNoTracking().SingleAsync(i => i.Id == invoice.Id)).TaxAmount
                .Should().Be(Math.Round(500m * 0.0825m, 4, MidpointRounding.AwayFromZero));
            var settled = (await previews.GetPreviewAsync(invoice.Id))!;
            settled.Lines.Single(l => !l.IsProductLine).NonTaxable.Should().BeTrue();
            settled.Warnings.Should().NotContain(w => w.Contains("QuickBooks gets"));
        }
        finally
        {
            await SetDesignKeywordsAsync(defaultKeywords);
        }
    }

    [Fact]
    public async Task ItemOverrideToDesign_OnASentInvoice_LeavesItsTaxAlone_AndQuickBooksGetsTax()
    {
        var order = await SeedOrderAsync(quantity: 100, unitPrice: 1m, chargeAmount: 75m, chargeDescription: "Logo cleanup");
        var invoice = await _invoiceService.CreateFromSalesOrderAsync(order.Id);
        var taxedAll = Math.Round(175m * 0.0825m, 4, MidpointRounding.AwayFromZero);
        var sent = await _db.Invoices.SingleAsync(i => i.Id == invoice.Id);
        sent.MarkSent(null, TestUserId, DateTime.UtcNow);
        await _db.SaveChangesAsync();
        var mapping = new LabelsMis.Web.Services.QuickBooks.QuickBooksMappingService(_db, new StubCurrentUserService(TestUserId));
        var previews = new LabelsMis.Web.Services.QuickBooks.QuickBooksInvoiceService(_db, _invoiceService, mapping, new StubCurrentUserService(TestUserId));
        var charge = await _db.InvoiceLines.AsNoTracking().SingleAsync(l => l.InvoiceId == invoice.Id && l.SalesOrderLineId == null);

        await previews.SetLineOverridesAsync(invoice.Id, charge.Id, "Design", null);
        _db.ChangeTracker.Clear();

        (await _db.Invoices.AsNoTracking().SingleAsync(i => i.Id == invoice.Id)).TaxAmount.Should().Be(taxedAll, "a sent invoice is never rewritten");
        (await _db.InvoiceLines.AsNoTracking().SingleAsync(l => l.Id == charge.Id)).TaxCode.Should().Be("TAX");
        var preview = (await previews.GetPreviewAsync(invoice.Id))!;
        var line = preview.Lines.Single(l => l.InvoiceLineId == charge.Id);
        line.LineType.Should().Be(nameof(QbLineType.Design));
        line.NonTaxable.Should().BeFalse("QuickBooks must tax what the sent invoice taxed");
        preview.Warnings.Should().ContainSingle(w => w.Contains("QuickBooks gets TAX") && w.Contains("void it and generate a new one"));
    }

    /// <summary>Sets the Setup → QuickBooks design keywords (creating the settings row if needed) and
    /// returns what they were, so a test can put them back.</summary>
    private async Task<string> SetDesignKeywordsAsync(string designKeywords)
    {
        var settings = await _db.QuickBooksSettings.SingleOrDefaultAsync();
        if (settings is null)
        {
            settings = QuickBooksSettings.CreateDefault(TestUserId, DateTime.UtcNow);
            _db.QuickBooksSettings.Add(settings);
        }

        var before = settings.DesignKeywords;
        settings.Update(settings.ToMapping() with { DesignKeywords = designKeywords }, TestUserId, DateTime.UtcNow);
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        return before;
    }

    [Fact]
    public async Task RecomputeTax_NeverRewritesASentOrExportedInvoice()
    {
        var order = await SeedOrderAsync(quantity: 100, unitPrice: 1m, chargeAmount: 75m, chargeDescription: "Artwork");
        var invoice = await _invoiceService.CreateFromSalesOrderAsync(order.Id);
        var sent = await _db.Invoices.SingleAsync(i => i.Id == invoice.Id);
        sent.MarkSent(null, TestUserId, DateTime.UtcNow);
        await _db.SaveChangesAsync();

        (await _invoiceService.RecomputeTaxAsync(invoice.Id)).Outcome.Should().Be(InvoiceSyncOutcome.SkippedSent);
    }

    [Fact]
    public async Task MarkOneExported_RecordsWhoAndWhen_WaitingNeedsExportAnyway()
    {
        var order = await SeedOrderAsync(quantity: 300, unitPrice: 1m, chargeAmount: null);
        var invoice = await _invoiceService.CreateFromSalesOrderAsync(order.Id);

        var refused = () => _invoiceService.MarkOneExportedAsync(invoice.Id, exportAnyway: false);
        await refused.Should().ThrowAsync<InvalidOperationException>().WithMessage("*isn't ready for QuickBooks*Not shipped yet*");

        var before = DateTime.UtcNow.AddSeconds(-1);
        (await _invoiceService.MarkOneExportedAsync(invoice.Id, exportAnyway: true)).Should().Be(invoice.InvoiceNumber);
        var exported = await _db.Invoices.AsNoTracking().SingleAsync(i => i.Id == invoice.Id);
        exported.QbExportedById.Should().Be(TestUserId);
        exported.QbExportedAt.Should().BeOnOrAfter(before);

        var again = () => _invoiceService.MarkOneExportedAsync(invoice.Id, exportAnyway: true);
        await again.Should().ThrowAsync<InvalidOperationException>().WithMessage("*already marked exported*");
    }

    [Fact]
    public async Task MarkOrderShipped_RefusedWhileALineHasShippedNothing()
    {
        var order = await SeedOrderAsync(quantity: 500, unitPrice: 0.40m, chargeAmount: null);
        var shipments = new LabelsMis.Web.Services.Shipments.ShipmentService(
            _db, new StubCurrentUserService(TestUserId), new DocumentNumberService(_db), _invoiceService);

        var act = () => shipments.MarkOrderShippedAsync(order.Id);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*hasn't shipped anything*");
    }

    private async Task<Guid> SeedMethodAsync(ShippingMethodType type)
    {
        var id = Guid.NewGuid();
        _db.ShippingMethods.Add(ShippingMethod.Create(
            id, $"Test {type} {id.ToString("N")[..8]}", type, type == ShippingMethodType.Carrier ? 35m : 0m,
            type != ShippingMethodType.Pickup, TestUserId, DateTime.UtcNow));
        await _db.SaveChangesAsync();
        return id;
    }

    /// <summary>A package-less shipped shipment; <paramref name="methodType"/> null leaves
    /// BilledShipping unset, like a shipment recorded before billed shipping existed.</summary>
    private async Task<Shipment> SeedShippedShipmentAsync(Guid salesOrderId, ShippingMethodType? methodType, decimal? carrierCost)
    {
        var now = DateTime.UtcNow;
        var shipment = Shipment.CreatePending(
            Guid.NewGuid(), $"SHP-T-{Guid.NewGuid().ToString("N")[..10]}", salesOrderId, DateOnly.FromDateTime(now),
            Carrier.Fedex, null, null, ShippingAddress.Empty, ShippingAddress.Empty, null,
            0m, BillingType.Sender, null, TestUserId, now, carrierCost);
        shipment.MarkShippedWithoutPackages(TestUserId, now);
        if (methodType is not null)
        {
            shipment.ComputeBilledShipping(methodType, LabelsMis.Domain.Shipping.ShippingBillingSettings.Default);
        }

        _db.Shipments.Add(shipment);
        await _db.SaveChangesAsync();
        return shipment;
    }

    private async Task<SalesOrder> SeedOrderAsync(
        int quantity,
        decimal unitPrice,
        decimal? chargeAmount,
        bool withSpec = false,
        Guid? shippingMethodId = null,
        decimal shippingCost = 0m,
        bool customerSetUp = true,
        string chargeDescription = "Die creation",
        bool taxExempt = false)
    {
        var now = DateTime.UtcNow;
        var suffix = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var customerId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var stockId = Guid.NewGuid();

        _db.Suppliers.Add(Supplier.Create(supplierId, $"Sync Sup {suffix}", $"SS{suffix}"[..10], "Net 30", 7, null, TestUserId, now));
        var customer = Customer.Create(customerId, $"Sync Customer {suffix}", $"SC{suffix}"[..10],
            PaymentTerms.Net30, taxExempt, 0.45m, CustomerStatus.Active, null, null, TestUserId, now);
        _db.Customers.Add(customer);
        if (customerSetUp)
        {
            // Set up for QuickBooks (E7): tax form back and a Billing contact with an email.
            customer.SetQuickBooksSetup($"QB-{suffix}", true, null, TestUserId, now);
            _db.Contacts.Add(Contact.Create(Guid.NewGuid(), customerId, "Bea", "Biller", $"ap-{suffix}@example.com",
                null, "Billing", true, true, TestUserId, now));
        }
        _db.Stocks.Add(Stock.Create(stockId, $"ST{suffix}"[..10], "BOPP", "BOPP", "Acrylic", "PET", 2.3m, 13.5m,
            supplierId, null, 0.85m, 1000m, TestUserId, now));

        var product = Product.Create(
            Guid.NewGuid(), customerId, [customerId], $"SKU-{suffix}", null, "Sync test labels", null,
            4, 3, 0.125m, stockId, InkSet.CMYK, "[]", null, null, null, TestUserId, now);
        _db.Products.Add(product);
        foreach (var assignment in product.CustomerAssignments)
        {
            _db.ProductCustomers.Add(assignment);
        }

        var spec = withSpec
            ? LabelSpec.Create(4m, 3m, 0.125m, 0.0625m, 0.0625m, 0.0625m, stockId, null,
                InkSet.CMYK, 0, 1m, "[]", "[]", 250m, 0.04m, null, null, null)
            : null;

        var order = SalesOrder.CreateOpen(
            Guid.NewGuid(), $"SO-{suffix}", customerId, null, null, null, now, null, null, null,
            shippingMethodId, shippingCost, ShippingAddress.Empty, TestUserId, now);
        var orderLine = SalesOrderLine.Create(
            Guid.NewGuid(), order.Id, 1, product.Id, "Sync test labels", null, quantity, unitPrice, null,
            spec, TestUserId, now);
        order.AddLine(orderLine);
        _db.SalesOrders.Add(order);
        _db.SalesOrderLines.Add(orderLine);

        if (chargeAmount is { } amount)
        {
            var charge = SalesOrderCharge.Create(
                Guid.NewGuid(), order.Id, 1, chargeDescription, null, 1, amount, TestUserId, now);
            order.ReplaceCharges([charge]);
            _db.SalesOrderCharges.Add(charge);
        }

        await _db.SaveChangesAsync();
        return order;
    }

    private sealed class StubCurrentUserService(Guid userId) : ICurrentUserService
    {
        public Guid? UserId => userId;
        public bool CanEditMasterData => true;
        public Task<Infrastructure.Identity.ApplicationUser?> GetUserAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<Infrastructure.Identity.ApplicationUser?>(null);
    }

    private sealed class NoopEmailSender : LabelsMis.Domain.Email.IEmailSender
    {
        public Task SendAsync(
            string to,
            string subject,
            string body,
            IReadOnlyList<string>? attachmentPaths = null,
            string? cc = null,
            CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    /// <summary>Bypasses the DbContext so the tax rate falls back to <see cref="InvoiceOptions.DefaultTaxRate"/>.</summary>
    private sealed class StubGeneralSettingsService(GeneralSettings? settings) : GeneralSettingsService(null!, null!)
    {
        public override Task<GeneralSettings?> GetAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(settings);
    }
}
