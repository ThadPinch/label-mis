using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LabelsMis.Infrastructure.Migrations
{
    /// <summary>
    /// Hey Lucky (meeting of 2026-12-16): the shop had put "UPS Ground" in by hand and asked for
    /// the rest of the UPS services. A shipping method now says which UPS service it sells
    /// (<c>UpsServiceCode</c>, Worldwide Express's code), and an existing installation gets one
    /// method per service the account offers. Everything here is guarded so running it again, or
    /// running it on a database that already has some of the methods, changes nothing more.
    /// </summary>
    public partial class AddShippingMethodUpsService : Migration
    {
        /// <summary>The UPS services Worldwide Express sells for domestic small package, with the
        /// fixed id each seeded method gets (same pattern as Pickup …2201 / Delivery …2202 / FedEx
        /// …2203 / Customer account …2204). Mirrors <c>UpsServices.Domestic</c> and
        /// <c>ShippingMethod.UpsServiceMethodId</c>.</summary>
        private static readonly (string Id, string Code, string Name)[] Services =
        [
            ("22222222-2222-2222-2222-222222222210", "GND", "UPS Ground"),
            ("22222222-2222-2222-2222-222222222211", "3DS", "UPS 3 Day Select"),
            ("22222222-2222-2222-2222-222222222212", "2DA", "UPS 2nd Day Air"),
            ("22222222-2222-2222-2222-222222222213", "2DM", "UPS 2nd Day Air A.M."),
            ("22222222-2222-2222-2222-222222222214", "1DP", "UPS Next Day Air Saver"),
            ("22222222-2222-2222-2222-222222222215", "1DA", "UPS Next Day Air"),
            ("22222222-2222-2222-2222-222222222216", "1DM", "UPS Next Day Air Early")
        ];

        private const string Notes = "estimate — replaced by the UPS label''s cost × multiplier at shipment (at least the UPS minimum)";

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "UpsServiceCode",
                schema: "public",
                table: "ShippingMethod",
                type: "character varying(10)",
                maxLength: 10,
                nullable: true);

            // 1. The shop's own Ground method keeps its id and becomes the GND method: a carrier
            //    method on UPS (or whose carrier was never said but whose name says UPS) named
            //    Ground, but not Ground Saver (a different UPS product WWEX doesn't sell). A method
            //    whose carrier was "not said" is made UPS at the same time, which is how Record
            //    shipment already treated it.
            migrationBuilder.Sql("""
                UPDATE public."ShippingMethod"
                SET "UpsServiceCode" = 'GND',
                    "Carrier" = 1
                WHERE "MethodType" = 2
                  AND "UpsServiceCode" IS NULL
                  AND ("Carrier" = 1 OR ("Carrier" IS NULL AND "Name" ~* '\mups\M'))
                  AND "Name" ~* '\mground\M'
                  AND "Name" !~* 'saver';
                """);

            // 2. The services the shop doesn't have yet. Audit/tenant columns are borrowed from the
            //    oldest method row, so a fresh database (no rows, no users yet) is a no-op and the
            //    seeder inserts them with the defaults. The price is the shop's own UPS Ground
            //    price when it has one (the same placeholder for every service: the invoice bills
            //    the label's real cost), else the seeded FedEx placeholder of 35. A service is
            //    skipped when a method already sells it (by code), a method already has that
            //    name (unique index), or the fixed id is already taken.
            foreach (var (id, code, name) in Services)
            {
                migrationBuilder.Sql($"""
                    INSERT INTO public."ShippingMethod"
                        ("Id", "Name", "MethodType", "Price", "RequiresAddress", "Notes", "RequiresShipmentRecord",
                         "Carrier", "UpsServiceCode", "IsActive", "TenantId", "CreatedAt", "CreatedById")
                    SELECT '{id}', '{name}', 2,
                           COALESCE(
                               (SELECT g."Price" FROM public."ShippingMethod" g
                                WHERE g."UpsServiceCode" = 'GND' AND g."IsActive"
                                ORDER BY g."CreatedAt", g."Id" LIMIT 1),
                               35),
                           TRUE, '{Notes}', TRUE, 1, '{code}', TRUE,
                           src."TenantId", now(), src."CreatedById"
                    FROM (SELECT "TenantId", "CreatedById"
                          FROM public."ShippingMethod"
                          ORDER BY "CreatedAt", "Id"
                          LIMIT 1) AS src
                    WHERE NOT EXISTS (
                        SELECT 1 FROM public."ShippingMethod"
                        WHERE "Id" = '{id}'
                           OR "UpsServiceCode" = '{code}'
                           OR lower(btrim("Name")) = lower('{name}'));
                    """);
            }
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Remove the methods this migration seeded (by their fixed ids) unless an order or
            // estimate already uses one (the FK is Restrict); a kept row is skipped by the next
            // Up's NOT EXISTS guard. The shop's own Ground method is never removed; it only loses
            // the code with the column.
            foreach (var (id, _, _) in Services)
            {
                migrationBuilder.Sql($"""
                    DELETE FROM public."ShippingMethod" s
                    WHERE s."Id" = '{id}'
                      AND NOT EXISTS (SELECT 1 FROM public."SalesOrder" o WHERE o."ShippingMethodId" = s."Id")
                      AND NOT EXISTS (SELECT 1 FROM public."Estimate" e WHERE e."ShippingMethodId" = s."Id");
                    """);
            }

            migrationBuilder.DropColumn(
                name: "UpsServiceCode",
                schema: "public",
                table: "ShippingMethod");
        }
    }
}
