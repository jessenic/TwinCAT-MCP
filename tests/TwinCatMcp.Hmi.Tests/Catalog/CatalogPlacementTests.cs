using TwinCatMcp.Hmi.Catalog;
using TwinCatMcp.Hmi.Markup;

namespace TwinCatMcp.Hmi.Tests.Catalog;

/// <summary>What an agent needs to write a new instance: which values go inline, what is required, where and how big.</summary>
public class CatalogPlacementTests
{
    [Fact]
    public void SymbolAndControlAttributesAreBindingsNotScriptBlocks()
    {
        using var fixture = new CatalogFixture();
        var catalog = HmiControlCatalog.Load(fixture.ProjectDirectory);
        var button = catalog.Describe("TcHmiButton")!;

        // StateSymbol is allOf [ Symbol {type: object}, { frameworkSymbolSubType } ]; it used to be "object … [script block]",
        // while the corpus writes all 345 symbol attributes as inline %s%…%/s% bindings and none as a script block.
        var state = button.FindAttribute("data-tchmi-state-symbol")!;
        Assert.Equal("symbol of Boolean", state.TypeSummary);
        Assert.False(state.IsComplex);
        Assert.True(state.IsBindingOnly);
        Assert.Equal(HmiTypeKind.Symbol, state.TypeKind);

        // Control references (keyboard, target region) are %ctrl% bindings, never literal JSON.
        var keyboard = button.FindAttribute("data-tchmi-keyboard")!;
        Assert.Equal("control", keyboard.TypeSummary);
        Assert.False(keyboard.IsComplex);
        Assert.True(keyboard.IsBindingOnly);
        Assert.Equal("control (TcHmiButton)", button.FindAttribute("data-tchmi-partner")!.TypeSummary);

        // Real objects stay complex.
        Assert.True(button.FindAttribute("data-tchmi-text-color")!.IsComplex);
        Assert.False(button.FindAttribute("data-tchmi-text-color")!.IsBindingOnly);
        Assert.False(button.FindAttribute("data-tchmi-text")!.IsBindingOnly);

        var symbol = catalog.ResolveType("tchmi:framework#/definitions/TcHmi.Controls.Beckhoff.TcHmiButton.StateSymbol");
        Assert.Equal(HmiTypeKind.Symbol, symbol.Kind);
        Assert.False(symbol.IsComplex);
    }

    [Fact]
    public void ServerFilterTypesAreArraysWithoutTheServerSchema()
    {
        // The fixture has no TcHmiSrv.Schema.json (as in projects without Server.Engineering restored): the corpus writes
        // these 56 times as script blocks, so they must be complex even when unresolved.
        using var fixture = new CatalogFixture();
        var catalog = HmiControlCatalog.Load(fixture.ProjectDirectory);
        foreach (var name in new[] { "filter", "eventFilter" })
        {
            var info = catalog.ResolveType("tchmi:server#/definitions/" + name);
            Assert.False(info.Found);
            Assert.Equal(HmiTypeKind.Array, info.Kind);
            Assert.True(info.IsComplex);
        }
    }

    [Fact]
    public void RequiredAttributesAreNotReadOnly()
    {
        using var fixture = new CatalogFixture();
        var lamp = HmiControlCatalog.Load(fixture.ProjectDirectory).Describe("Controls/Lamp.usercontrol")!;

        // readOnly + requiredOnCompile in Description.json: no setter, but written once on every host.
        var target = lamp.FindAttribute("data-tchmi-target-user-control")!;
        Assert.False(target.ReadOnly);
        Assert.True(target.Required);

        // readOnly alone is a runtime output.
        var current = lamp.FindAttribute("data-tchmi-current-user-control")!;
        Assert.True(current.ReadOnly);
        Assert.False(current.Required);
    }

    [Fact]
    public void AUserControlSaysHowToPlaceIt()
    {
        using var fixture = new CatalogFixture();
        var catalog = HmiControlCatalog.Load(fixture.ProjectDirectory);
        var lamp = catalog.Describe("Controls/Lamp")!;

        Assert.Equal(["data-tchmi-state", "data-tchmi-label"], lamp.Parameters.Select(p => p.HtmlName));
        Assert.Equal(
            "<div id=\"Lamp_1\" data-tchmi-type=\"TcHmi.Controls.System.TcHmiUserControlHost\" data-tchmi-target-user-control=\"Controls/Lamp.usercontrol\" "
            + "data-tchmi-left=\"0\" data-tchmi-top=\"0\" data-tchmi-width=\"240\" data-tchmi-height=\"80\" data-tchmi-state=\"…\" data-tchmi-label=\"…\">",
            lamp.PlacementHint());

        var button = catalog.Describe("TcHmiButton")!;
        Assert.Empty(button.Parameters);
        Assert.Equal("<div id=\"TcHmiButton_1\" data-tchmi-type=\"TcHmi.Controls.Beckhoff.TcHmiButton\" data-tchmi-left=\"0\" data-tchmi-top=\"0\" data-tchmi-width=\"100\" data-tchmi-height=\"50\">",
            button.PlacementHint());
        Assert.Equal("Description.json", button.Type.DefaultSizeSource);
    }

    [Fact]
    public void AUserControlsDefaultSizeIsItsOwnSize()
    {
        using var fixture = new CatalogFixture();
        const string head = "<div id=\"Root\" data-tchmi-type=\"TcHmi.Controls.System.TcHmiUserControl\" ";
        fixture.Write(@"Controls\Fixed.usercontrol", head + "data-tchmi-width=\"180\" data-tchmi-height=\"500\" data-tchmi-creator-viewport-width=\"500\" data-tchmi-creator-viewport-height=\"500\"></div>");
        fixture.Write(@"Controls\New.usercontrol", head + "data-tchmi-width=\"100\" data-tchmi-width-unit=\"%\" data-tchmi-height=\"100\" data-tchmi-height-unit=\"%\" data-tchmi-creator-viewport-width=\"500\" data-tchmi-creator-viewport-height=\"500\"></div>");
        fixture.Write(@"Controls\Mixed.usercontrol", head + "data-tchmi-width=\"300\" data-tchmi-height-mode=\"Content\" data-tchmi-creator-viewport-width=\"640\" data-tchmi-creator-viewport-height=\"480\"></div>");
        var catalog = HmiControlCatalog.Load(fixture.ProjectDirectory);

        // A fixed root size is the user control's size; the creator viewport (500x500) used to win.
        var fixedSize = catalog.FindType("Controls/Fixed")!;
        Assert.Equal(new HmiSize(180, 500), fixedSize.DefaultSize);
        Assert.Equal("root size", fixedSize.DefaultSizeSource);
        Assert.Equal("W180 H500", fixedSize.RootLayout);

        // A 100% root at the untouched 500x500 viewport is flagged as never sized.
        var fresh = catalog.FindType("Controls/New")!;
        Assert.Equal(new HmiSize(500, 500), fresh.DefaultSize);
        Assert.Contains("designer's default", fresh.DefaultSizeSource);

        var mixed = catalog.FindType("Controls/Mixed")!;
        Assert.Equal(new HmiSize(300, 480), mixed.DefaultSize);
        Assert.Equal("root size and creator viewport", mixed.DefaultSizeSource);
        Assert.Equal("W300 HContent", mixed.RootLayout);

        var lamp = catalog.FindType("Controls/Lamp")!;
        Assert.Equal("creator viewport", lamp.DefaultSizeSource);
        Assert.Equal("W100% H100%", lamp.RootLayout);
    }

    [Fact]
    public void UsageGivesTheSizeExistingInstancesHave()
    {
        using var fixture = new CatalogFixture();
        var catalog = HmiControlCatalog.Load(fixture.ProjectDirectory);
        const string host = "<div id=\"{0}\" data-tchmi-type=\"TcHmi.Controls.System.TcHmiUserControlHost\" data-tchmi-target-user-control=\"{1}\" {2}></div>";
        var page = HmiMarkupDocument.Parse("<div id=\"P\" data-tchmi-type=\"TcHmi.Controls.System.TcHmiContent\">"
            + string.Format(host, "A", "Controls/Lamp.usercontrol", "data-tchmi-width=\"74\" data-tchmi-height=\"28\"")
            + string.Format(host, "B", @"Controls\Lamp.usercontrol", "data-tchmi-width=\"74\" data-tchmi-height=\"28\" data-tchmi-width-unit=\"px\"")
            + string.Format(host, "C", "controls/lamp.usercontrol", "data-tchmi-width=\"100\" data-tchmi-height=\"50\"")
            + string.Format(host, "D", "Controls/Lamp.usercontrol", "data-tchmi-width=\"100\" data-tchmi-width-unit=\"%\" data-tchmi-height-mode=\"Content\"")
            + "</div>");

        var usage = HmiControlCatalog.UserControlUsage([page])["Controls/Lamp.usercontrol"];
        Assert.Equal(4, usage.Instances);
        Assert.Equal(new HmiSize(74, 28), usage.CommonSize);
        Assert.Equal(2, usage.CommonSizeCount);
        Assert.Contains("data-tchmi-width=\"74\" data-tchmi-height=\"28\"", catalog.Describe("Controls/Lamp")!.PlacementHint(usage));
    }

    [Fact]
    public void OneInstanceOfManyDoesNotOverrideTheDesignedSize()
    {
        // A value-field user control seen with 12 hosts, no two the same size; the designed 400x30 beats the first host's 325x40.
        using var fixture = new CatalogFixture();
        var lamp = HmiControlCatalog.Load(fixture.ProjectDirectory).Describe("Controls/Lamp")!;
        Assert.Contains("data-tchmi-width=\"240\" data-tchmi-height=\"80\"",
            lamp.PlacementHint(new HmiUserControlUsage("Controls/Lamp.usercontrol", 12, new HmiSize(325, 40), 1)));
        // The only instance, or one shared by several, is the project's convention.
        Assert.Contains("data-tchmi-width=\"325\" data-tchmi-height=\"40\"",
            lamp.PlacementHint(new HmiUserControlUsage("Controls/Lamp.usercontrol", 1, new HmiSize(325, 40), 1)));
        Assert.Contains("data-tchmi-width=\"325\" data-tchmi-height=\"40\"",
            lamp.PlacementHint(new HmiUserControlUsage("Controls/Lamp.usercontrol", 12, new HmiSize(325, 40), 2)));
    }
}
