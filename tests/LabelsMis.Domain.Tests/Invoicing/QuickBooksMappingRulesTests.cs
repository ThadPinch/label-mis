using LabelsMis.Domain.Entities;
using LabelsMis.Domain.Enums;
using LabelsMis.Domain.Invoicing;

namespace LabelsMis.Domain.Tests.Invoicing;

public class QuickBooksMappingRulesTests
{
    private static readonly QuickBooksMapping Map = QuickBooksMapping.Default;

    [Theory]
    [InlineData("SMKB7771", StockType.Substrate, false, "Roll Label")]
    [InlineData("OUTSOURCED", StockType.Substrate, false, "Buyout")]
    [InlineData("outsourced ", StockType.Substrate, false, "Buyout")]
    [InlineData("SHRINK50", StockType.Shrink, false, "Shrink Sleeves")]
    [InlineData("SMKB7771", StockType.Substrate, true, "Buyout")]
    public void ClassFor_FollowsTheSubstrateRule(string code, StockType type, bool outsourced, string expected)
    {
        QuickBooksMappingRules.ClassFor(new QbProductFacts(code, type, outsourced), Map).Should().Be(expected);
    }

    [Theory]
    [InlineData("Die creation", QbLineType.DieCreation, "Die Creation")]
    [InlineData("New diecut tooling", QbLineType.DieCreation, "Die Creation")]
    [InlineData("Rush fee", QbLineType.Rush, "Rush")]
    [InlineData("Artwork / design time (1 hr)", QbLineType.Design, "Design")]
    [InlineData("Proof revisions", QbLineType.Design, "Design")]
    [InlineData("Rush design", QbLineType.Rush, "Rush")]
    [InlineData("Partial pallet handling", QbLineType.Sales, "Sales")]
    [InlineData("", QbLineType.Sales, "Sales")]
    public void MapChargeLine_ClassifiesByKeyword_AndInheritsTheJobClass(string description, QbLineType type, string item)
    {
        var mapped = QuickBooksMappingRules.MapChargeLine(description, "Shrink Sleeves", Map);

        mapped.LineType.Should().Be(type);
        mapped.Item.Should().Be(item);
        mapped.Class.Should().Be("Shrink Sleeves");
    }

    [Fact]
    public void MapProductLine_IsSales_AndOverridesWin()
    {
        var facts = new QbProductFacts("SMKB7771", StockType.Substrate, false);

        QuickBooksMappingRules.MapProductLine(facts, Map).Should().Be(
            new QbLineMapping(QbLineType.Sales, "Sales", "Roll Label", "Product line", "Substrate"));
        var overridden = QuickBooksMappingRules.MapProductLine(facts, Map, " Design ", "Buyout");
        overridden.Item.Should().Be("Design");
        overridden.Class.Should().Be("Buyout");
        overridden.ItemSource.Should().Be("Override");
        overridden.ClassSource.Should().Be("Override");
    }

    [Fact]
    public void ItemOverride_ToOneOfTheMappingsItems_MakesTheLineThatKind()
    {
        // A die charge whose QuickBooks item Sabrina set to Design is a design line (so it is not taxed).
        var mapped = QuickBooksMappingRules.MapChargeLine("Die creation", "Roll Label", Map, itemOverride: "Design");
        mapped.LineType.Should().Be(QbLineType.Design);
        mapped.Item.Should().Be("Design");
        mapped.ItemSource.Should().Be("Override");

        QuickBooksMappingRules.MapChargeLine("Artwork", "Roll Label", Map, itemOverride: "Sales").LineType.Should().Be(QbLineType.Sales);
        QuickBooksMappingRules.MapChargeLine("Artwork", "Roll Label", Map, itemOverride: "Consulting").LineType
            .Should().Be(QbLineType.Design, "an item the mapping doesn't know leaves the keyword type alone");
        QuickBooksMappingRules.MapProductLine(new QbProductFacts("S", StockType.Substrate, false), Map, " design ").LineType
            .Should().Be(QbLineType.Design, "item names compare trimmed and without case");
    }

    [Fact]
    public void ChargeLineType_IsTheKeywordType_UnlessAnItemOverrideSays()
    {
        QuickBooksMappingRules.ChargeLineType("Artwork / design time", Map).Should().Be(QbLineType.Design);
        QuickBooksMappingRules.ChargeLineType("Die creation", Map).Should().Be(QbLineType.DieCreation);
        QuickBooksMappingRules.ChargeLineType("Die creation", Map, "Design").Should().Be(QbLineType.Design);
        QuickBooksMappingRules.ChargeLineType("Artwork", Map, "Die Creation").Should().Be(QbLineType.DieCreation);
        QuickBooksMappingRules.ChargeLineType("Pallet handling", Map).Should().Be(QbLineType.Sales);
    }

    [Fact]
    public void TypeOfItem_NamesTheMappingsItems_AndNothingElse()
    {
        Map.TypeOfItem("Design").Should().Be(QbLineType.Design);
        Map.TypeOfItem("Die Creation").Should().Be(QbLineType.DieCreation);
        Map.TypeOfItem("shipping").Should().Be(QbLineType.Shipping);
        Map.TypeOfItem("Sales").Should().Be(QbLineType.Sales);
        Map.TypeOfItem("Something else").Should().BeNull();
        Map.TypeOfItem(" ").Should().BeNull();
        Map.TypeOfItem(null).Should().BeNull();
    }

    [Fact]
    public void JobClass_IsTheFirstProductLines_ElseRollLabel()
    {
        QuickBooksMappingRules.JobClass([
            new QbProductFacts("SHRINK50", StockType.Shrink, false),
            new QbProductFacts("SMKB7771", StockType.Substrate, false)
        ], Map).Should().Be("Shrink Sleeves");
        QuickBooksMappingRules.JobClass([], Map).Should().Be("Roll Label");
    }

    [Fact]
    public void ShippingLine_UsesTheShippingItemAndTheShippingClass_NeverTheJobs()
    {
        // Hey Lucky (2026-12-16): shipping was landing in the product's class (Roll Label / Shrink
        // Sleeves / Buyout); it goes to its own Shipping class.
        QuickBooksMappingRules.MapShippingLine(Map).Should().Be(
            new QbLineMapping(QbLineType.Shipping, "Shipping", "Shipping", "Shipping", "Shipping class"));

        var shop = Map with { ShippingClass = "Freight Out", RollLabelClass = "Labels" };
        QuickBooksMappingRules.MapShippingLine(shop).Class.Should().Be("Freight Out");
    }

    [Fact]
    public void Mapping_DefaultShippingClass_IsShipping_AndIsOfferedAsAClass()
    {
        QuickBooksMapping.Default.ShippingClass.Should().Be("Shipping");
        QuickBooksMapping.Default.Classes.Should().Equal("Roll Label", "Shrink Sleeves", "Buyout", "Shipping");
        new QuickBooksMapping("S", "Sh", "D", "R", "Die", "RL", "SS", "B", "", "", "", "OUT").ShippingClass
            .Should().Be("Shipping", "a mapping built without the new slot still gets the default");
    }

    [Fact]
    public void Settings_ShippingClass_IsSavedTrimmed_RequiredAndRoundTrips()
    {
        var settings = QuickBooksSettings.CreateDefault(Guid.NewGuid(), DateTime.UtcNow);
        settings.ShippingClass.Should().Be("Shipping");

        settings.Update(Map with { ShippingClass = "  Freight Out " }, Guid.NewGuid(), DateTime.UtcNow);
        settings.ShippingClass.Should().Be("Freight Out");
        settings.ToMapping().ShippingClass.Should().Be("Freight Out");

        ((Action)(() => settings.Update(Map with { ShippingClass = "" }, Guid.NewGuid(), DateTime.UtcNow)))
            .Should().Throw<ArgumentException>().WithMessage("Shipping class is required.");
    }

    [Fact]
    public void Settings_Update_NormalizesKeywords_AndRequiresItemAndClassNames()
    {
        var settings = QuickBooksSettings.CreateDefault(Guid.NewGuid(), DateTime.UtcNow);
        settings.ToMapping().Should().Be(QuickBooksMapping.Default);

        settings.Update(Map with { RushKeywords = " Rush ;HOT,, expedite ", SalesItem = " Labels " }, Guid.NewGuid(), DateTime.UtcNow);
        settings.RushKeywords.Should().Be("rush, hot, expedite");
        settings.SalesItem.Should().Be("Labels");

        ((Action)(() => settings.Update(Map with { BuyoutClass = " " }, Guid.NewGuid(), DateTime.UtcNow)))
            .Should().Throw<ArgumentException>().WithMessage("Buyout class is required.");
    }
}
