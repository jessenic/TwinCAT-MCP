using TwinCatMcp.Hmi.Catalog;

namespace TwinCatMcp.Hmi.Tests.Catalog;

public class HmiControlCatalogTests
{
    private const string Button = "TcHmi.Controls.Beckhoff.TcHmiButton";
    private const string Control = "TcHmi.Controls.System.TcHmiControl";

    [Fact]
    public void ListsControlsOfThePinnedVersionsAndProjectUserControls()
    {
        using var fixture = new CatalogFixture();
        var catalog = HmiControlCatalog.Load(fixture.ProjectDirectory);

        var names = catalog.ControlTypes.Select(t => t.FullName).ToList();
        Assert.Contains(Button, names);
        Assert.Contains("Fake.Controls.TcHmiFancyButton", names);
        Assert.Contains(Control, names);
        // Fake.Controls 1.0.0 is in the Packages folder but packages.config pins 2.0.0.
        Assert.DoesNotContain("Fake.Controls.TcHmiOldOnly", names);
        Assert.Contains(catalog.Warnings, w => w.Contains("TcHmiMissing"));
        Assert.True(catalog.RestoreNeeded);

        var button = catalog.FindType(Button)!;
        Assert.Equal("TcHmiButton", button.ShortName);
        Assert.Equal("Fake.Controls", button.Package);
        Assert.Equal("Button", button.DisplayName);
        Assert.Equal("Common", button.Category);
        Assert.Equal("A simple button.", button.Description);
        Assert.Equal(Control, button.BaseType);
        Assert.Equal(new HmiSize(100, 50), button.DefaultSize);
        Assert.True(button.Visible);
        Assert.False(catalog.FindType(Control)!.Visible);
        Assert.Null(catalog.FindType(Control)!.DefaultSize);
        Assert.Equal("Fancy", catalog.FindType("TcHmiFancyButton")!.Category);
        Assert.Equal("System", catalog.FindType(Control)!.Category);

        var lamp = catalog.FindType("Controls/Lamp.usercontrol")!;
        Assert.True(lamp.IsUserControl);
        Assert.Equal("Lamp", lamp.ShortName);
        Assert.Null(lamp.Package);
        Assert.Equal(HmiControlCatalog.UserControlCategory, lamp.Category);
        Assert.Equal(HmiControlCatalog.UserControlHostType, lamp.BaseType);
        Assert.Equal("A lamp.", lamp.Description);
        Assert.Equal(new HmiSize(240, 80), lamp.DefaultSize);
        Assert.Same(lamp, catalog.ControlTypes[^1]);
    }

    [Fact]
    public void DescribeMergesTheBaseChain()
    {
        using var fixture = new CatalogFixture();
        var description = HmiControlCatalog.Load(fixture.ProjectDirectory).Describe("TcHmiButton")!;

        Assert.Equal([Button, Control], description.BaseChain);
        Assert.Null(description.MissingBase);

        foreach (var inherited in new[] { "data-tchmi-left", "data-tchmi-top", "data-tchmi-height", "id" })
            Assert.Equal(Control, description.FindAttribute(inherited)!.DeclaredIn);

        // Redeclared by the button: listed once, from the button.
        var width = Assert.Single(description.Attributes, a => a.HtmlName == "data-tchmi-width");
        Assert.Equal(Button, width.DeclaredIn);
        Assert.Equal("100", width.DefaultValue);

        // heritable=false stays with the base.
        Assert.Null(description.FindAttribute("data-tchmi-base-only"));
        Assert.DoesNotContain(description.Events, e => e.Name == ".onBaseOnly");
        Assert.Equal([".onToggled", ".onPressed"], description.Events.Select(e => e.Name));
        Assert.Equal(Control, description.Events[1].DeclaredIn);

        // Own attributes come first.
        Assert.Equal("data-tchmi-text", description.Attributes[0].HtmlName);

        var text = description.FindAttribute("Text")!;
        Assert.Equal("data-tchmi-text", text.HtmlName);
        Assert.Equal("String", text.TypeSummary);
        Assert.False(text.IsComplex);
        Assert.Equal("\"\"", text.DefaultValue);
        Assert.Equal("Common", text.Category);
        Assert.Equal("Standard", text.Themeable);
        Assert.True(text.Bindable);
        Assert.Equal("Button text.", text.Description);

        var alignment = description.FindAttribute("text-horizontal-alignment")!;
        Assert.Equal("enum Left|Center|Right", alignment.TypeSummary);
        Assert.Equal("\"Center\"", alignment.DefaultValue);

        Assert.Equal("enum Push|Toggle", description.FindAttribute("data-tchmi-mode")!.TypeSummary);

        var textColor = description.FindAttribute("data-tchmi-text-color")!;
        Assert.True(textColor.IsComplex);
        Assert.Equal("object (SolidColor)", textColor.TypeSummary);

        var background = description.FindAttribute("data-tchmi-background-color")!;
        Assert.True(background.IsComplex);
        Assert.Equal("object (Color)", background.TypeSummary);
        Assert.Null(background.DefaultValue);

        var trigger = description.FindAttribute("data-tchmi-trigger")!;
        Assert.True(trigger.IsComplex);
        Assert.Equal("array of object (Trigger)", trigger.TypeSummary);

        Assert.Equal("Number", description.FindAttribute("data-tchmi-left")!.TypeSummary);
        Assert.Equal("String", description.FindAttribute("id")!.TypeSummary);
        Assert.True(description.FindAttribute("id")!.ReadOnly);
    }

    [Fact]
    public void DescribeWalksSeveralLevelsAndKeepsUnresolvedTypes()
    {
        using var fixture = new CatalogFixture();
        var description = HmiControlCatalog.Load(fixture.ProjectDirectory).Describe("Fake.Controls.TcHmiFancyButton")!;

        Assert.Equal(["Fake.Controls.TcHmiFancyButton", Button, Control], description.BaseChain);
        Assert.Equal("INT16", description.FindAttribute("data-tchmi-sparkles")!.TypeSummary);
        Assert.Contains("unresolved", description.FindAttribute("data-tchmi-palette")!.TypeSummary);
        Assert.Equal(Button, description.FindAttribute("data-tchmi-text")!.DeclaredIn);
    }

    [Fact]
    public void DescribesUserControlsAsHostPlusParameters()
    {
        using var fixture = new CatalogFixture();
        var catalog = HmiControlCatalog.Load(fixture.ProjectDirectory);

        foreach (var spelling in new[] { "Controls/Lamp.usercontrol", @"Controls\Lamp.usercontrol", "Controls/Lamp", "Lamp" })
            Assert.Equal("Controls/Lamp.usercontrol", catalog.Describe(spelling)?.Type.FullName);

        var lamp = catalog.Describe("Controls/Lamp")!;
        Assert.Equal(["Controls/Lamp.usercontrol", HmiControlCatalog.UserControlHostType, Control], lamp.BaseChain);
        var state = lamp.FindAttribute("data-tchmi-state")!;
        Assert.Equal("Boolean", state.TypeSummary);
        Assert.Equal("Controls/Lamp.usercontrol", state.DeclaredIn);
        Assert.Equal("\"LAMP\"", lamp.FindAttribute("Label")!.DefaultValue);
        Assert.Equal(HmiControlCatalog.UserControlHostType, lamp.FindAttribute("data-tchmi-target-user-control")!.DeclaredIn);
        Assert.NotNull(lamp.FindAttribute("data-tchmi-left"));
    }

    [Fact]
    public void UnknownTypeGivesCloseMatches()
    {
        using var fixture = new CatalogFixture();
        var catalog = HmiControlCatalog.Load(fixture.ProjectDirectory);

        Assert.Null(catalog.Describe("TcHmiButon", out var matches));
        Assert.Equal(Button, matches[0]);
        Assert.Null(catalog.Describe("TcHmi.Controls.Beckhoff.Fancy", out matches));
        Assert.Contains("Fake.Controls.TcHmiFancyButton", matches);
        Assert.Null(catalog.Describe("Zzzzzzzzzz", out matches));
        Assert.Empty(matches);
    }

    [Fact]
    public void ResolvesTypeRefsInAllNamespaces()
    {
        using var fixture = new CatalogFixture();
        var catalog = HmiControlCatalog.Load(fixture.ProjectDirectory);

        var alignment = catalog.ResolveType("tchmi:framework#/definitions/HorizontalAlignment");
        Assert.True(alignment.Found);
        Assert.Equal(HmiTypeKind.Enum, alignment.Kind);
        Assert.Equal(["Left", "Center", "Right"], alignment.EnumValues);
        Assert.EndsWith("Types.Schema.json", alignment.SourceFile);

        var color = catalog.ResolveType("tchmi:framework#/definitions/SolidColor");
        Assert.Equal(HmiTypeKind.Object, color.Kind);
        Assert.True(color.IsComplex);
        Assert.Contains("\"color\"", color.SchemaJson);
        Assert.DoesNotContain("propertiesMeta", color.SchemaJson);

        var number = catalog.ResolveType("tchmi:general#/definitions/Number");
        Assert.Equal(HmiTypeKind.Number, number.Kind);
        Assert.Equal("Number", number.Summary);

        var lamp = catalog.ResolveType("tchmi:project#/definitions/Controls_Lamp");
        Assert.True(lamp.Found);
        Assert.Equal(HmiTypeKind.Object, lamp.Kind);
        Assert.DoesNotContain("frameworkControlType", lamp.SchemaJson);

        var unknown = catalog.ResolveType("tchmi:framework#/definitions/Nope");
        Assert.False(unknown.Found);
        Assert.Equal(HmiTypeKind.Unknown, unknown.Kind);

        // Not in the fake general schema, guessed from the well-known name.
        var dint = catalog.ResolveType("tchmi:general#/definitions/DINT");
        Assert.False(dint.Found);
        Assert.Equal(HmiTypeKind.Integer, dint.Kind);
    }

    [Fact]
    public void ListsPackageAndProjectFunctions()
    {
        using var fixture = new CatalogFixture();
        fixture.Write(@"bin\Copied.function.json", """{ "function": { "name": "FromBin", "namespace": "X" } }""");
        fixture.Write(@"Server\Secret.function.json", """{ "function": { "name": "FromServer", "namespace": "X" } }""");
        var functions = HmiControlCatalog.Load(fixture.ProjectDirectory).Functions;

        Assert.Equal(["TcHmi.Functions.Fake.FormatThing", "TcHmi.Functions.Fake.LooseOldStyle", "TcHmi.Functions.HMI.ProjectFunc"],
            functions.All.Select(f => f.FullName));

        var format = functions.Find("FormatThing")!;
        Assert.Equal("Fake.Controls", format.Source);
        Assert.Equal("TcHmi.Functions.Fake", format.Namespace);
        Assert.Equal("Formatting", format.Category);
        Assert.Equal("String", format.ReturnType);
        Assert.False(format.IsProjectFunction);
        Assert.Equal(3, format.Arguments.Count);
        Assert.Equal(("value", "Number", true, true), (format.Arguments[0].Name, format.Arguments[0].TypeSummary, format.Arguments[0].Required, format.Arguments[0].Bindable));
        Assert.Equal("enum Left|Center|Right", format.Arguments[1].TypeSummary);
        Assert.Equal("\"Left\"", format.Arguments[1].DefaultValue);
        Assert.False(format.Arguments[1].Bindable);
        Assert.True(format.Arguments[2].IsRest);

        // An old flat file that is not listed in the manifest.
        var loose = functions.Find("TcHmi.Functions.Fake.LooseOldStyle")!;
        Assert.Equal("Boolean", loose.ReturnType);
        Assert.True(loose.Arguments[0].Required);

        var project = functions.Find("ProjectFunc")!;
        Assert.True(project.IsProjectFunction);
        Assert.Equal("Functions/ProjectFunc.function.json", project.Source);
        Assert.Equal("VOID", project.ReturnType);
        Assert.Null(project.Category);

        Assert.Single(functions.Search("format"));
        Assert.Contains("TcHmi.Functions.Fake.FormatThing", functions.CloseMatches("FormatThng"));
    }

    [Fact]
    public void WithoutRestoredPackagesOnlyProjectItemsAreListed()
    {
        using var fixture = new CatalogFixture(restored: false);
        var catalog = HmiControlCatalog.Load(fixture.ProjectDirectory);

        Assert.True(catalog.RestoreNeeded);
        var lamp = Assert.Single(catalog.ControlTypes);
        Assert.True(lamp.IsUserControl);
        var description = catalog.Describe(lamp.FullName)!;
        Assert.Equal(HmiControlCatalog.UserControlHostType, description.MissingBase);
        // Without the server package the general names are still known.
        Assert.Equal("Boolean", description.FindAttribute("data-tchmi-state")!.TypeSummary);
        Assert.Equal(["TcHmi.Functions.HMI.ProjectFunc"], catalog.Functions.All.Select(f => f.FullName));
    }

    [Fact]
    public void CacheIsReusedUntilAUserControlChanges()
    {
        using var fixture = new CatalogFixture();
        var first = HmiControlCatalog.Load(fixture.ProjectDirectory);
        Assert.Same(first, HmiControlCatalog.Load(fixture.ProjectDirectory + Path.DirectorySeparatorChar));

        var config = Path.Combine(fixture.ProjectDirectory, "Controls", "Lamp.usercontrol.json");
        File.SetLastWriteTimeUtc(config, File.GetLastWriteTimeUtc(config).AddMinutes(1));
        var second = HmiControlCatalog.Load(fixture.ProjectDirectory);
        Assert.NotSame(first, second);

        fixture.Write(@"Controls\Extra.usercontrol", "<div id=\"Extra\" data-tchmi-type=\"TcHmi.Controls.System.TcHmiUserControl\"></div>");
        Assert.NotNull(HmiControlCatalog.Load(fixture.ProjectDirectory).FindType("Controls/Extra.usercontrol"));
    }
}
