# Hey Lucky meeting updates — 2026-12-16

Thad met the Hey Lucky team on 2026-12-16 and brought back three changes. This is what was built,
how it was verified, and what going live takes. Branch `feature/heylucky-meeting-2026-12-16`
(worktree `~/Documents/LabelShop/dev/wt/heylucky-meeting`), three commits off `origin/main` `5e7284a`:

| Commit | Item |
|---|---|
| `a5869e6` Bill UPS shipments at a $20 minimum; add UPS service methods | 1a + 1b |
| `836344e` Map the QuickBooks shipping line to its own Shipping class | 2 |
| `3e31e96` Make design charges non-taxable | 3 |

Nothing was pushed, merged or deployed; `main` and `origin/main` are unchanged.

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
- Scope: **per shipment**. The invoice sums its shipments' billed shipping, so an order shipped in
  two UPS boxes bills at least $40. Assumption: this follows the existing model where each shipment
  owns its billed shipping (`Shipment.BilledShipping`) and the invoice adds them up
  (`InvoiceShippingRules`); the shop's phrasing ("UPS services always have a minimum") reads as
  per-shipment too. Easy to revisit if they meant per order.
- Explicit overrides: a shipping amount **set by hand on a draft invoice still wins**, minimum
  included (deliberate — Accounting may be matching a quote). It is never silent: the invoice page
  now says *"Set by hand — the shipments would bill $20.00"* (`InvoiceShippingResolution.AutomaticAmount`
  / `OverridesAutomatic`). The order's quoted `ShippingCost` is not floored (it is a quote, typed by
  the CSR, and a minimum is not a price); the floor lands once a shipment's cost is known.
- Unchanged: pickup and customer-account methods bill $0; local delivery bills its flat fee; FedEx
  and other carriers bill cost × multiplier with no floor; a UPS shipment with no cost yet stays
  pending (nothing is billed until the cost is entered); sent / exported invoices are not touched
  (their shipping was fixed when they were sent; the rule only runs on drafts).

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

## Tests and commands

```
export PATH=$HOME/.dotnet:$HOME/.dotnet/tools:$PATH DOTNET_ROOT=$HOME/.dotnet
dotnet build LabelsMis.sln                      # 0 warnings, 0 errors (warnings are errors)
dropdb labels_mis_test; createdb labels_mis_test
ConnectionStrings__Default='Host=localhost;Port=5432;Database=labels_mis_test;Username=Thaddeus;Password=' \
  dotnet test LabelsMis.sln --no-build -m:1 -- xUnit.ParallelizeTestCollections=false
dotnet ef migrations script --idempotent --no-build --project src/LabelsMis.Infrastructure --startup-project src/LabelsMis.Web
```

| Project | origin/main 5e7284a | branch 3e31e96 |
|---|---|---|
| Domain | 851 pass, 1 skip | **914 pass**, 1 skip |
| Infrastructure | 76 pass | 76 pass |
| Web | 355 pass, 1 fail | **369 pass**, 1 fail |

The one Web failure, `CarrierTrackingTests.Poller_TurnsAShipmentDelivered_AndStopsAskingAboutIt`,
fails identically on origin/main (already noted in the LabelShop README as a pre-existing
time-of-day failure from the carrier-labels work). Not touched here.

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
      if the shop meant something else).
- [ ] **Setup → QuickBooks → Classes**: Refresh the lists, confirm a class named **Shipping**
      exists in QuickBooks (create it there if not) and that the Shipping class picker is not
      flagged "Not in QuickBooks". Until it does, sends will stop with "Pick the right class".
- [ ] **Setup → QuickBooks → Design keywords**: check *design, art, artwork, proof* cover what the
      shop calls design time; a charge whose description matches none is taxed. Any draft invoice
      with a design charge made before this deploy picks the rule up when its order is next edited
      (rebuild) or its line's item is changed; or void + regenerate it. Sent / exported invoices are
      left as they are.
- [ ] One real order end to end: Record shipment → rates show the floor; invoice; QuickBooks
      preview shows the Shipping class and NON on design.

## Assumptions and limitations

- The UPS minimum is per shipment, not per order or per package (see 1a). The order's quoted
  shipping is not floored.
- A hand-set invoice shipping amount beats the minimum (now visibly).
- "Design" = the QuickBooks design keywords / Design item. A line that the shop considers design
  but describes with none of the keywords stays taxable until the keyword is added or the item is
  set to Design on the preview.
- Shipping-method services are limited to the seven WWEX quotes for the account. Adding a service
  WWEX does not quote would make Record shipment fall back to the default service.
- `dotnet ef` tools are 10.0.12 against runtime 10.0.16 (warning only, as before).
- `.github` CI has been red since August for unrelated reasons; CI does not gate the DO deploy.
