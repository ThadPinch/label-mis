# Hey Lucky meeting updates — 2026-12-16

Thad met the Hey Lucky team on 2026-12-16 and brought back three changes. This is what was built,
how it was verified, and what going live takes. Branch `feature/heylucky-meeting-2026-12-16`
(worktree `~/Documents/LabelShop/dev/wt/heylucky-meeting`), off `origin/main` `5e7284a`:

| Commit | Item |
|---|---|
| `a5869e6` Bill UPS shipments at a $20 minimum; add UPS service methods | 1a + 1b |
| `836344e` Map the QuickBooks shipping line to its own Shipping class | 2 |
| `3e31e96` Make design charges non-taxable | 3 |
| `9461f8f` Document the Hey Lucky meeting changes | docs |
| `738dc71` Pin the UPS minimum to one floor per shipment, not per box | review follow-up, tests |
| `776060f` Tell QuickBooks what the invoice taxed, not the live keywords | review follow-up, 3 |
| `225cdab` Record the fresh-database verification and the decisions left for Thad | docs |
| `799e3aa` Hold the UPS minimum on the invoice itself: overrides, quotes and stale drafts | 1c (approved) |
| `f92efec` Say what an unfloored override departs from in words that fit before and after shipping | 1c copy |

Nothing was pushed, merged or deployed by the agent; `main` and `origin/main` are unchanged.
Thad approved pushing all of it to main on 2026-12-16 ("yeah lets cover those too, fix that then push").

## 1a. UPS minimum: a UPS shipment bills the customer at least $20

What the shop asked: "minimum UPS is $20 — UPS services always have a minimum of $20 charged."

Reading: **billed shipping = max($20, carrier cost × multiplier)** for a UPS shipment. Not a flat $20
(a $54 Next Day Air label still bills $81), not a change to the carrier cost (what WWEX charges the
shop is recorded as before), and nothing to do with pickups, local delivery or other carriers.

How it works:

- `ShippingBillingRules.BilledShipping(methodType, carrier, carrierCost, settings)` — the rule now
  takes the shipment's carrier. The UPS floor applies when the method is a carrier method (or the
  order has none), the shipment's carrier is UPS and cost × multiplier (rounded to cents) is under
  the minimum. `ShippingBillingSettings` carries `UpsMinimumCharge` next to `LocalDeliveryFee` and
  `CarrierCostMultiplier`; `GeneralSettings.UpsMinimumCharge` stores it (default 20; 0 turns it off;
  guard 0–10,000). Edited on **Setup → Shipping carrier → What the customer is billed**, shown
  read-only on Settings → General and in the Setup → QuickBooks shipping summary.
- Every UPS shipment is covered because `Shipment.Carrier` is the identity: a label bought in
  LabelShop (always UPS through WWEX), a shipment recorded by hand with carrier UPS, and the
  multiplier/minimum re-derivation for shipments recorded before billed shipping existed
  (`InvoiceService.ResolveShippingAsync` passes the carrier through).
- Record shipment: the rates table and the hand-recorded preview show the billed amount with the
  floor; a rate at the floor gets a **min** badge; the JS preview matches the server rule.
- The shipment page says *"(the UPS minimum; cost × multiplier would be less)"* when the floor is
  what was billed; the method line reads "Carrier cost × 1.5, UPS at least $20.00".
- Scope: **per shipment** — one floor per `Shipment` row, however many boxes it has. A shipment's
  carrier cost covers all its packages (WWEX quotes the shipment; a hand-recorded one sums its
  package costs), and the floor is applied once to that total. So one UPS shipment of two boxes
  bills at least $20; two separate UPS shipments on one order bill at least $40 (the invoice sums
  its shipments' billed shipping). Assumption: this follows the existing model where each shipment
  owns its billed shipping (`Shipment.BilledShipping`) and the invoice adds them up
  (`InvoiceShippingRules`); the shop's phrasing ("UPS services always have a minimum") reads as
  per-shipment too. Easy to revisit if they meant per order or per package. Tests:
  `SetCarrierCost_OnUpsShipmentWithTwoPackages_BillsOneMinimumNotOnePerPackage`,
  `BoughtLabel_WithTwoBoxes_IsOneShipment_AndBillsTheMinimumOnce`,
  `HandRecordedUpsShipment_WithTwoPackages_BillsTheMinimumOnce`,
  `TwoUpsShipmentsOnOneOrder_EachBillTheMinimum_TheInvoiceSumsThem`.
- Explicit overrides and the quote: see **1c** — since Thad's approval of the always-minimum
  reading they are floored too. (The first cut let a hand-set amount win and left the quote alone;
  that is gone.)
- Unchanged: pickup and customer-account methods bill $0; local delivery bills its flat fee; FedEx
  and other carriers bill cost × multiplier with no floor; a UPS shipment with no cost yet stays
  pending (nothing is billed for it until the cost is entered); sent / exported invoices are not
  touched (their shipping was fixed when they were sent; the rule only runs on drafts).

## 1c. The minimum holds on the invoice: overrides, quotes, stale drafts (approved 2026-12-16)

Thad: "yeah lets cover those too". So a draft invoice never bills UPS shipping under the minimum,
whatever the amount's source. Enforced in the service layer (every path that resolves a draft's
shipping), not in the browser.

- **The invoice's floor** — `InvoiceShippingRules.UpsMinimumFloor(methodType, methodCarrier,
  shippedShipments, settings)`:
  - once shipments exist: **one minimum per shipped UPS shipment**, however many boxes each has;
    a FedEx shipment adds nothing (mixed order: one minimum per UPS shipment); the order's method
    no longer matters (a UPS-method order that actually went FedEx has no floor);
  - before anything ships: **one minimum when the order's shipping method is a Carrier method on
    UPS** (the quote, or an amount typed on the invoice, can't go under it);
  - **0** when the minimum is off (setting 0), the method is pickup / customer account / local
    delivery (they never bill the carrier), or nothing says UPS (no method, a carrier method with no
    carrier, FedEx).
- **`InvoiceShippingRules.Resolve(…, upsMinimum)`** raises whatever the source said to the floor:
  a manual override (**$0 included**), the quote, a pending amount (the floor doesn't depend on the
  cost, so it holds while the cost is unknown), or a shipments sum stored before the minimum was
  raised in settings. `InvoiceShippingResolution` gained `UpsMinimum`, `AmountBeforeMinimum` and
  `MinimumApplied`; equal-or-above amounts stand untouched (`MinimumApplied` false). The typed
  override is kept in `Invoice.ShippingOverride` so the page can say what was typed; `ShippingAmount`
  is what bills.
- **Where it runs** — `InvoiceService.ResolveShippingAsync` now always loads the order's method
  (type + carrier) and the billing settings, so create (order / shipment), rebuild after an order
  edit, shipment sync, and `SetShippingOverrideAsync` all floor. New
  `InvoiceService.RefreshDraftShippingAsync(invoiceId)` re-settles a **draft, unexported** invoice
  whose stored shipping differs from the rules now, and runs: in `GetDetailAsync` (the invoice page,
  its PDF download and the email send all go through it), in `QuickBooksSendService.QueueAsync`
  / `RetryAsync` before an invoice is queued, and before an invoice is marked exported
  (`MarkExportedAsync`, `MarkOneExportedAsync`, the two CSV exports), since marking exported freezes
  it. That is how drafts written before this rule (a $12.50
  UPS Ground quote invoiced bill-before-ship) are raised the first time anyone opens or sends them;
  the Total and Balance due move with the shipping. Sent, paid and exported invoices are never
  rewritten (`SkippedSent` / `SkippedExported`).
- **Copy** — the invoice page now says *"Set by hand at $12.53 — raised to the UPS minimum, $20.00"*,
  *"Quoted $10.00 on the order — raised to the UPS minimum, $20.00; replaced by billed shipping once
  it ships"*, *"Billed shipping from the order's shipments — raised to the UPS minimum, …"* or, while
  pending, *"; held at the UPS minimum, $20.00, meanwhile"*; an unfloored override says *"Set by hand
  — without it the invoice would bill $X"*. The override form carries *"UPS minimum $40.00 applies
  whatever is typed."* (the invoice's own floor). Setup → Documentation → Shipping charges rewritten
  to match. "Override wins" wording is gone everywhere.
- **No schema change**: the floor is derived from existing columns (`ShippingMethod.Carrier`,
  `Shipment.Carrier`, `GeneralSettings.UpsMinimumCharge`, `Invoice.ShippingOverride`). The three
  migrations of this branch are unchanged; `dotnet ef migrations has-pending-model-changes` says
  none; the idempotent script is byte-identical to the one checked at `225cdab`.
- Tests (all on a fresh database): `InvoiceShippingRulesTests` (+15: below / zero / equal / above
  for overrides, two UPS shipments vs their combined floor, quote under / at / above, pending held
  at the floor, shipments sum under a raised setting, minimum off, negative minimum, and
  `UpsMinimumFloor` for every method / carrier / shipment mix); `UpsMinimumBillingTests` (+8 over
  the real services: override below / $0 / equal / above and cleared with the PDF text checked,
  two UPS shipments can't be undercut, mixed UPS + FedEx, unshipped UPS-method quote under / at /
  above the floor with bill-before-ship, FedEx / no-carrier / pickup exempt incl. $0 overrides,
  unknown cost held then followed, minimum off, a draft written under the minimum raised when
  looked at while a sent one is not); `QuickBooksSendIntegrationTests` (+2: a stale bill-before-ship
  UPS draft queued → the fake-gateway payload's shipping line and `QbTotal` carry $20, the preview
  agrees; a FedEx one carries its $10 quote).
- HTTP smoke (branch build on :5000 over throwaway `labels_mis_floor_smoke`, no carrier keys, no
  QuickBooks connection, the `CarrierLog` / `QuickBooksSyncLog` tables asserted empty at the end):
  **55/55 PASS** — a UPS Ground order quoted $10 invoiced at $20 with the page copy, bill-before-ship
  on, $5 / $0 overrides raised, $25 standing, PDF and QuickBooks preview at $20; shipped by hand at
  $8.35 → $20, overrides $12.53 / $0 raised, $25 standing, cleared → $20; a two-line order shipped in
  two UPS shipments → $40, override $30 → $40 with the "$40.00 applies" hint, $45 standing; the
  minimum switched off on Setup → Shipping carrier, a $10 draft made, the minimum switched back on,
  the draft still $10 in the database until its page is opened → $20 saved with total and balance;
  a Pickup order at $0 with a $0 override standing. Script, log and screenshots (desktop + mobile):
  `~/.hermes/profiles/fable---dev/cache/scratch/hl/floor/` (`smoke_floor.py`, `smoke_floor.out`,
  `shots/`).

## 1b. The rest of the UPS services as shipping methods

Thad had put "UPS Ground" in by hand. The supported list comes from what the WWEX account actually
quotes: `UpsServices.Domestic` in `CarrierRules.cs`, which the production shopFlow of 2026-12-07
(`smoke/2026-12-07-wwex-production-test/responses/050146-shopFlow.response.json`) returned exactly:

| Code | Name | Prod rate, 1 lb Phoenix→Phoenix |
|---|---|---|
| GND | UPS Ground | $8.35 |
| 3DS | UPS 3 Day Select | $12.99 |
| 2DA | UPS 2nd Day Air | $13.26 |
| 2DM | UPS 2nd Day Air A.M. | $14.87 |
| 1DP | UPS Next Day Air Saver | $18.56 |
| 1DA | UPS Next Day Air | $24.44 |
| 1DM | UPS Next Day Air Early | $54.44 |

No other services are offered (no Ground Saver, no international, no freight): the integration only
buys what shopFlow quotes, and the method form refuses a code outside this list.

- `ShippingMethod.UpsServiceCode` (nullable, ≤10) on a UPS carrier method, picked from a dropdown
  on the method form ("Any — the carrier page's default service" is still allowed). Kept only when
  the method is a Carrier method on UPS; blanked otherwise. Shipping methods list and Setup →
  Shipping carrier's methods table show the service.
- Record shipment: for an order on a method with a service, that rate is **preselected** and
  badged "order's method" (`RecordShipmentDefaults.PreferredRate`: the method's service, else the
  carrier page's default service, else the cheapest). Other rates stay available — the service is
  a default, not a lock.
- `ShippingMethod.CreateDefaults` now seeds one method per service (fixed ids
  `22222222-2222-2222-2222-2222222222{10..16}`) for a fresh install.
- Migration **`AddShippingMethodUpsService`** for an existing installation: adds the column, tags
  the shop's own UPS "Ground" method `GND` **keeping its id, price and notes** (a Carrier method on
  UPS — or with no carrier and "UPS" in the name — whose name has "Ground" but not "Saver"; a
  no-carrier one becomes UPS at the same time), then inserts the services not yet present at that
  Ground method's price (else 35), copying tenant/creator from the oldest method. A service is
  skipped when a method already sells it, a method already has that name (case-insensitive), or
  the fixed id is taken — so a re-run or a hand-made method changes nothing more. `Down` removes
  only the seeded ids and only when no order/estimate references them.
- Rehearsed on a throwaway DB (`labels_mis_mig`) built by booting origin/main's build (production's
  shape: 4 default methods) plus a hand-made "UPS Ground" (random id, $12.50, a note), an inactive
  hand-made "ups 2nd day air" and a "UPS Ground Saver": **Up → Down → Up** clean; Ground kept its
  id/price/notes and got GND; the hand-made 2nd Day Air blocked the seeded one by name; Ground
  Saver untouched; 5 services inserted at $12.50; a second run of the data SQL changed 0 rows. Log:
  `~/.hermes/profiles/fable---dev/cache/scratch/hl/migrate_rehearsal.out`.

## 2. QuickBooks: the shipping line gets the Shipping class

The shipping line was taking the job's class (the first product line's: Roll Label / Shrink
Sleeves / Buyout). Now:

- `QuickBooksMapping.ShippingClass` (default `"Shipping"`), stored as `QuickBooksSettings.ShippingClass`,
  edited on **Setup → QuickBooks → Classes** with the same name picker and "Not in QuickBooks" check
  as the other classes (`QuickBooksMappingCheck` has a ninth slot), and offered in the per-line
  class dropdown.
- `QuickBooksMappingRules.MapShippingLine(mapping)` no longer takes the job's class at all, so
  shipping can't inherit a product class. Charge lines still take the job's class (not asked to
  change). A per-line class override on the preview still wins, as before.
- Preview and sent payload: the Shipping ClassRef is resolved from the cached class list like any
  class; a missing one is the usual "Pick the right class on Setup → QuickBooks" problem that
  blocks the send, not a silent fallback.
- Migration **`AddQuickBooksShippingClass`**: one NOT NULL column, default 'Shipping'. From the
  next send on, shipping books under "Shipping". Invoices already in QuickBooks are not re-sent.

## 3. Design is non-taxable

- `InvoiceTaxRules` (Domain): a line's tax code is **NON for a design line** and otherwise follows
  the customer (TAX unless tax exempt). `Invoice.TaxAmount` is the rate on the TAX lines only.
- "Design" is the identity the QuickBooks mapping already uses, not display text: a charge line is
  design when a Setup → QuickBooks **design keyword** (default *design, art, artwork, proof*)
  matches its description, or its QuickBooks **item was set to the Design item** on the preview
  (`QuickBooksMappingRules.ChargeLineType`; an item override to one of the mapping's items now
  also sets the line's type). Product (label) lines are goods and stay taxable.
- `InvoiceService` settles every line's `TaxCode` after the per-line overrides are carried over,
  then computes the tax — on create, on the shipment-born invoice and on the rebuild after an
  order edit. Changing a line's item on the preview calls `InvoiceService.RecomputeTaxAsync`, which
  re-derives a **draft, unexported** invoice's codes and tax (`Invoice.ApplyTax` moves total and
  balance by the difference). Sent, paid and exported invoices are never rewritten.
- Invoice page and PDF mark a non-taxable line on an invoice that taxes something
  ("non-taxable" badge / "(non-taxable)" after the description); a tax-exempt invoice says
  nothing extra. The QuickBooks preview says "non-taxable (NON)" on design lines, and the payload
  sends `TaxCodeRef NON` for them whatever the Design item's own taxable flag in QuickBooks is
  (other lines still follow their item). No schema change (`InvoiceLine.TaxCode` already existed).
- **QuickBooks follows the stored code, not the live keywords.** The preview/payload's NON-for-design
  flag is read from `InvoiceLine.TaxCode` — the code the invoice's tax, total and PDF were computed
  with — so QuickBooks and the LabelShop invoice always agree on what was taxed. The live
  keywords/item still say what the line *is* on the preview; when the two disagree the preview adds
  a warning saying what QuickBooks gets and how to settle it: a draft built before a keyword was
  added ("Edit the order (the draft rebuilds) or change the line's item here"), or an item set to
  Design by hand on a *sent* invoice, whose tax is never rewritten ("void it and generate a new
  one"). A tax-exempt customer's lines carry their item's code as before. Tests:
  `Preview_TellsQuickBooksWhatTheInvoiceTaxed_WhenTheKeywordsChangedAfterTheDraftWasBuilt`,
  `ItemOverrideToDesign_OnASentInvoice_LeavesItsTaxAlone_AndQuickBooksGetsTax`.
- Where tax is computed: **only on the invoice**. Estimates, quotes and sales orders carry no tax
  anywhere in LabelShop (no field, no PDF line), so there is no estimate/order tax for the design
  rule to reach; the classification runs when invoice lines are built or re-settled (above).

## Tests and commands

```
export PATH=$HOME/.dotnet:$HOME/.dotnet/tools:$PATH DOTNET_ROOT=$HOME/.dotnet
dotnet build LabelsMis.sln                      # 0 warnings, 0 errors (warnings are errors)
createdb labels_mis_fu_<label>                  # a NEW throwaway database per run (local Postgres is trust-auth)
ConnectionStrings__Default='Host=localhost;Port=5432;Database=labels_mis_fu_<label>;Username=Thaddeus' \
  dotnet test LabelsMis.sln --no-build -m:1 -- xUnit.ParallelizeTestCollections=false
dotnet ef migrations script --idempotent --no-build --project src/LabelsMis.Infrastructure --startup-project src/LabelsMis.Web
```

Every integration fixture (15 files under `tests/`) reads `ConnectionStrings__Default` first and only
falls back to `labels_mis_test`; no test reads `appsettings*.json` or uses `WebApplicationFactory`.
The follow-up verification of 2026-12-16 (parent review) ran each suite on its own brand-new
database and checked `pg_stat_database` for `labels_mis` / `labels_mis_test` before and after
(no tuples inserted, updated or deleted).

| Project | origin/main 5e7284a (fresh DB) | branch, first run (fresh DB) | both, second run on the same DB |
|---|---|---|---|
| Domain | 851 pass, 1 skip | **915 pass**, 1 skip | same |
| Infrastructure | 76 pass | 76 pass | 67 pass, **9 fail** (both) |
| Web | 355 pass, 1 fail | **372 pass**, 1 fail | 2 fail (both) |

The one first-run Web failure, `CarrierTrackingTests.Poller_TurnsAShipmentDelivered_AndStopsAskingAboutIt`,
fails identically on origin/main (already noted in the LabelShop README as a pre-existing
time-of-day failure from the carrier-labels work). Not touched here.

**Re-running the suite on a database that already ran it** fails 11 tests — the *identical* set
on origin/main and on this branch: `MasterDataPersistenceTests` ×7 and
`TransactionFlowPersistenceTests` ×2 insert fixed codes/names (`23505 duplicate key … IX_Customer_Code`,
`IX_ShippingMethod_Name`, …), `CarrierLabelFileTests.AShipmentRecordedByHand_HasNoLabelToPrint`
reuses a fixed tracking number, plus the poller test. That is what a run against the long-lived
shared `labels_mis_test` shows (67/9 and 2 Web failures). It is residue from pre-existing fixture
hygiene on main, not a regression of this branch; a separate task should give those fixtures
unique keys. Until then: fresh database per run.

New tests: `ShippingBillingRulesTests` (rewritten), `ShipmentBillingTests` (+5),
`ShippingMethodTests` (+6), `InvoiceShippingRulesTests` (+3), `UpsMinimumBillingTests` (8, real
shipment + invoice services over the DB with the fake carrier: bought label under/over the floor,
two shipments on one order, hand-recorded UPS vs FedEx, pending cost, minimum off, override),
`QuickBooksMappingRulesTests` (+6), `QuickBooksInvoicePayloadBuilderTests` (+3: mixed
roll-label/shrink/buyout invoice resolving ClassRef 23 for shipping, missing Shipping class as a
problem, Design line NON with a taxable Design item), `QuickBooksSendIntegrationTests` (asserts
ClassRef on the product and shipping lines of the fake-gateway send), `InvoiceTaxRulesTests` (7),
`InvoiceSyncIntegrationTests` (+6: mixed taxable labels + design, die creation taxed, tax-exempt
customer, rebuild after price edit, override to Design and back, sent invoice untouched).

HTTP smoke (branch build on :5000 over throwaway DB `labels_mis_smoke`, no carrier keys, no
QuickBooks connection — nothing real can be bought or sent): **34/34 PASS**. Through the real
forms: customer, supplier, stock, product, an order on UPS Ground with 1000 labels @ $0.50 + $75
design + $60 die; the invoice taxes $560 at 8.25% = $46.20 with codes TAX/NON/TAX; a UPS shipment
recorded by hand at $8.35 bills $20.00 and the shipment page says why; the invoice follows
($701.20); a $12.53 override wins and the page says the shipments would bill $20.00; clearing it
returns to $20.00; the QuickBooks preview shows the shipping line on class Shipping / "Shipping
class" and the design line "non-taxable (NON)"; the PDF prints "(non-taxable)" once and Shipping
20.00. Script and log: `~/.hermes/profiles/fable---dev/cache/scratch/hl/smoke_heylucky.py`, `.out`.
Screenshots (desktop 1440 + mobile 390) in `~/.hermes/profiles/fable---dev/cache/scratch/hl/shots/`.
The WWEX rate path (Get rates / Buy) was not exercised over HTTP — no keys in the smoke DB by
design; it is covered by `UpsMinimumBillingTests` with the fake carrier.

## Migrations and go-live checklist

Migrations (all additive; applied automatically at startup):

1. `20261216060734_AddUpsMinimumCharge` — `GeneralSettings.UpsMinimumCharge numeric(18,4) NOT NULL DEFAULT 20`.
2. `20261216061203_AddShippingMethodUpsService` — `ShippingMethod.UpsServiceCode varchar(10) NULL`
   + guarded data step (tag Ground, seed the other six).
3. `20261216062302_AddQuickBooksShippingClass` — `QuickBooksSettings.ShippingClass varchar(100) NOT NULL DEFAULT 'Shipping'`.

After deploy, on the live site (nothing of this was done; Thad decides):

- [ ] **Setup → Shipping methods**: confirm the shop's "UPS Ground" now shows service *UPS Ground*
      and six new UPS methods appeared at Ground's price; set each one's quote price (they start as
      the same placeholder — the invoice bills the label's real cost anyway); deactivate any the
      shop doesn't want to offer. If the shop's Ground method wasn't matched (name not containing
      "Ground", or carrier FedEx), a seeded "UPS Ground" will sit next to it — keep one, deactivate
      the other.
- [ ] **Setup → Shipping carrier → What the customer is billed**: UPS minimum shows $20.00 (change
      if the shop meant something else; 0 turns the whole rule off — shipments, quotes and overrides).
- [ ] **Draft invoices from before the deploy** (1c): a draft on a UPS-method order quoted under $20,
      or carrying a hand-set amount under the minimum, is raised the first time it is opened, emailed
      or queued for QuickBooks — nothing to do, but expect the Total to move on those. Sent / exported
      invoices keep what they went out with. To find them beforehand:
      `select "InvoiceNumber", "ShippingAmount" from "Invoice" where "Status" = 0 and "QbExportedAt" is null and "ShippingAmount" < 20`
      (then check each one's order method / shipments; not all of those are UPS).
- [ ] **Setup → QuickBooks → Classes**: Refresh the lists, confirm a class named **Shipping**
      exists in QuickBooks (create it there if not) and that the Shipping class picker is not
      flagged "Not in QuickBooks". Until it does, sends will stop with "Pick the right class".
- [ ] **Setup → QuickBooks → Design keywords**: check *design, art, artwork, proof* cover what the
      shop calls design time; a charge whose description matches none is taxed. Any draft invoice
      with a design charge made before this deploy picks the rule up when its order is next edited
      (rebuild) or its line's item is changed; or void + regenerate it. Sent / exported invoices are
      left as they are (the QuickBooks preview warns when a line's stored tax code differs from the
      current keywords, and QuickBooks gets what the invoice taxed).
- [ ] One real order end to end: Record shipment → rates show the floor; invoice; try a shipping
      override under $20 and see it raised; QuickBooks preview shows the Shipping class and NON on
      design.

## Assumptions and limitations

- The UPS minimum is per shipment, not per order or per package (see 1a); on the invoice it is one
  minimum per shipped UPS shipment, or one for an unshipped order on a UPS method (see 1c).
- "UPS" before shipping means the order's shipping method is a Carrier method whose carrier is UPS.
  A carrier method with no carrier set (possible for methods made by hand before carriers existed)
  gets no pre-shipment floor; the floor lands when the shipment (always carrying a carrier) is
  recorded. The seeded UPS methods and the migration-tagged Ground method all carry UPS.
- A draft's shipping is re-settled when it is looked at (page / PDF / email), when it is queued or
  retried for QuickBooks, and when it is marked exported (one at a time, in bulk, or by the CSV
  export). A draft nobody opens, sends or exports keeps its stored amount until then.
- "Design" = the QuickBooks design keywords / Design item. A line that the shop considers design
  but describes with none of the keywords stays taxable until the keyword is added or the item is
  set to Design on the preview. Keywords match the **start of a word**, case-insensitively, in the
  order Die Creation → Rush → Design: "art" matches "Artwork" and "art charge" (also "article");
  "Rush artwork" is a rush charge (taxed); "Plate art" is die creation (taxed).
- QuickBooks is told what the invoice taxed (the stored line code), never a reclassification the
  invoice itself did not get; the preview warns when they differ (see 3).
- Shipping-method services are limited to the seven WWEX quotes for the account. Adding a service
  WWEX does not quote would make Record shipment fall back to the default service.
- `dotnet ef` tools are 10.0.12 against runtime 10.0.16 (warning only, as before).
- `.github` CI has been red since August for unrelated reasons; CI does not gate the DO deploy.
- Nine Infrastructure tests and one Web test fail on a database that has already run the suite
  (fixed keys; identical on origin/main) — run on a fresh database until a separate task fixes
  the fixtures (see Tests and commands).

### Decisions (resolved by Thad on 2026-12-16, built in 1c)

1. **Hand-set invoice shipping below the UPS minimum** — resolved: *always the minimum*. An
   override (including $0) is raised to the invoice's floor; the page says so. Built in `799e3aa`.
2. **The order's quoted shipping** — resolved: floored on UPS-method orders before anything ships,
   so a bill-before-ship invoice can't go out under it. The order's own `ShippingCost` field is left
   as typed (it is the CSR's quote); the invoice is what bills. Built in `799e3aa`.
3. **Per shipment vs per order** — kept per shipment (one minimum per UPS shipment; two UPS
   shipments on one order → $40, and an override can't undercut that). Thad's "cover those too" did
   not ask for per-order; `InvoiceShippingRules.UpsMinimumFloor` is the one place to change if the
   shop ever wants one minimum per order.
4. **Tax-exempt customers in QuickBooks** — still open, pre-existing, not part of the Hey Lucky
   changes: their lines go to QuickBooks with their item's code and the exemption is the customer's
   record in QuickBooks, while LabelShop prints $0 tax. Sending NON for every line of an exempt
   customer would make the two agree without depending on the QuickBooks customer flag.
