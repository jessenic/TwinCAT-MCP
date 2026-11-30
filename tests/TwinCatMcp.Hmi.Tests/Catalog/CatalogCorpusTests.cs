using TwinCatMcp.Hmi.Catalog;
using TwinCatMcp.Hmi.Tests.Project;
using Xunit.Abstractions;

namespace TwinCatMcp.Hmi.Tests.Catalog;

/// <summary>
/// Runs against the real TE2000 14.x project named by TWINCAT_HMI_CORPUS, with restored packages. Skipped when the
/// variable is unset or the project or its Packages folder is not on this machine. Read-only.
/// </summary>
public sealed class HmiCorpusProjectFactAttribute : FactAttribute
{
    public static string ProjectDirectory => HmiCorpus.Project14;

    public HmiCorpusProjectFactAttribute()
    {
        Skip = RestoredSkip(HmiCorpus.Project14Variable, "TE2000");
    }

    internal static string? RestoredSkip(string variable, string what)
    {
        if (HmiCorpus.Folders(variable) is not [var folder, ..])
            return $"Set {variable} to a real {what} HMI project folder with restored packages (read-only).";
        if (!File.Exists(Path.Combine(folder, "packages.config"))
            || HmiPackages.Read(folder).Find(HmiPackages.FrameworkId) is not { Restored: true })
            return $"No restored {what} project at {folder} ({variable}).";
        return null;
    }
}

/// <summary>A 1.12-generation project (Framework 12.x) named by TWINCAT_HMI_CORPUS_2, with restored packages.</summary>
public sealed class HmiCorpus112FactAttribute : FactAttribute
{
    public static string ProjectDirectory => HmiCorpus.Project112;

    public HmiCorpus112FactAttribute()
    {
        Skip = HmiCorpusProjectFactAttribute.RestoredSkip(HmiCorpus.Project112Variable, "1.12");
    }
}

public class CatalogCorpusTests(ITestOutputHelper output)
{
    [HmiCorpusProjectFact]
    public void RealProject14x()
    {
        var catalog = HmiControlCatalog.Load(HmiCorpusProjectFactAttribute.ProjectDirectory);
        Assert.False(catalog.RestoreNeeded);

        var packageTypes = catalog.ControlTypes.Count(t => !t.IsUserControl);
        var userControls = catalog.ControlTypes.Where(t => t.IsUserControl).ToList();
        output.WriteLine($"Framework {catalog.Packages.FrameworkVersion}: {catalog.ControlTypes.Count} control types ({packageTypes} from packages, {userControls.Count} user controls), {catalog.Functions.All.Count} functions ({catalog.Functions.All.Count(f => f.IsProjectFunction)} project).");
        output.WriteLine("Schema definitions: " + string.Join(", ", catalog.Schemas.DefinitionCounts.Select(c => $"{c.Key} {c.Value}")));
        foreach (var warning in catalog.Warnings)
            output.WriteLine("warning: " + warning);

        var button = catalog.Describe("TcHmiButton")!;
        Assert.Equal("TcHmi.Controls.Beckhoff.TcHmiButton", button.Type.FullName);
        Assert.Equal("Common", button.Type.Category);
        Assert.Equal(new HmiSize(100, 50), button.Type.DefaultSize);
        Assert.Contains("TcHmi.Controls.System.TcHmiControl", button.BaseChain);
        foreach (var inherited in new[] { "data-tchmi-left", "data-tchmi-top", "data-tchmi-width", "data-tchmi-height" })
            Assert.Equal("TcHmi.Controls.System.TcHmiControl", button.FindAttribute(inherited)!.DeclaredIn);
        Assert.Equal("TcHmi.Controls.Beckhoff.TcHmiButton", button.FindAttribute("data-tchmi-text")!.DeclaredIn);
        Assert.Equal("String", button.FindAttribute("data-tchmi-text")!.TypeSummary);
        Assert.Equal("enum Left|Center|Right", button.FindAttribute("data-tchmi-text-horizontal-alignment")!.TypeSummary);
        Assert.True(button.FindAttribute("data-tchmi-text-color")!.IsComplex);
        Assert.True(button.FindAttribute("data-tchmi-background-color")!.IsComplex);
        Assert.True(button.FindAttribute("data-tchmi-trigger")!.IsComplex);
        Assert.False(button.FindAttribute("data-tchmi-left")!.IsComplex);
        // Written inline as %s%…%/s% on real pages (e.g. a toggle button); it used to say [script block].
        var stateSymbol = button.FindAttribute("data-tchmi-state-symbol")!;
        Assert.Equal("symbol of Boolean", stateSymbol.TypeSummary);
        Assert.False(stateSymbol.IsComplex);
        Assert.True(stateSymbol.IsBindingOnly);
        Assert.Contains(button.Events, e => e.Name == ".onPressed");
        output.WriteLine($"TcHmiButton: {button.Attributes.Count} attributes, {button.Events.Count} events; e.g.");
        foreach (var a in button.Attributes.Take(8))
            output.WriteLine($"  {a.HtmlName}: {a.TypeSummary}{(a.IsComplex ? " [script]" : "")} = {a.DefaultValue ?? "-"} ({a.DeclaredIn})");

        // Every attribute type of every package control resolves.
        var unresolved = catalog.ControlTypes.Where(t => !t.IsUserControl)
            .SelectMany(t => catalog.Describe(t.FullName)!.Attributes)
            .Where(a => a.TypeRef is not null && !catalog.ResolveType(a.TypeRef).Found)
            .Select(a => a.TypeRef!).Distinct().ToList();
        output.WriteLine($"Unresolved attribute types: {unresolved.Count} {string.Join(", ", unresolved.Take(10))}");
        Assert.Empty(unresolved);

        var alignment = catalog.ResolveType("tchmi:framework#/definitions/HorizontalAlignment");
        Assert.Equal(["Left", "Center", "Right"], alignment.EnumValues);
        Assert.Equal(HmiTypeKind.String, catalog.ResolveType("tchmi:general#/definitions/String").Kind);

        var format = catalog.Functions.Find("TcHmi.Functions.Beckhoff.FormatString")!;
        Assert.Equal("Beckhoff.TwinCAT.HMI.Functions", format.Source);
        Assert.True(format.Arguments[^1].IsRest);
        Assert.Equal(HmiFunctionCatalog.NoReturnValue, catalog.Functions.Find("TcHmi.Functions.Beckhoff.ActivateRecipe")!.ReturnType);
        Assert.All(catalog.ControlTypes, t => Assert.DoesNotContain(":", t.Category));

        // Every user control of the project is described, placed by its own path and has only data-tchmi-* parameters.
        foreach (var userControl in userControls)
        {
            var described = catalog.Describe(userControl.FullName)!;
            output.WriteLine($"{userControl.FullName}: {described.Type.DefaultSize} ({described.Type.DefaultSizeSource}), parameters {string.Join(", ", described.Parameters.Select(p => p.HtmlName))}");
            Assert.EndsWith(".usercontrol", userControl.FullName);
            Assert.False(string.IsNullOrEmpty(described.Type.DefaultSizeSource));
            Assert.All(described.Parameters, p => Assert.StartsWith("data-tchmi-", p.HtmlName));
            Assert.Contains($"data-tchmi-target-user-control=\"{userControl.FullName}\"", described.PlacementHint());
            var target = described.FindAttribute("data-tchmi-target-user-control")!;
            Assert.True(target.Required);
            Assert.False(target.ReadOnly);
        }
        // User controls with parameters get project schema definitions named after their paths ("Controls/Motor" is
        // "Controls_Motor"); at least one of them resolves.
        var withParameters = userControls.Where(u => catalog.Describe(u.FullName)!.Parameters.Count > 0).ToList();
        if (withParameters.Count > 0)
            Assert.Contains(withParameters, u => catalog.ResolveType("tchmi:project#/definitions/" + u.FullName[..^".usercontrol".Length].Replace('/', '_')).Found);
    }

    [HmiCorpus112Fact]
    public void RealProjectGeneration112()
    {
        var catalog = HmiControlCatalog.Load(HmiCorpus112FactAttribute.ProjectDirectory);
        output.WriteLine($"Framework {catalog.Packages.FrameworkVersion}: {catalog.ControlTypes.Count} control types, {catalog.Functions.All.Count} functions, restore needed: {catalog.RestoreNeeded}.");
        foreach (var warning in catalog.Warnings)
            output.WriteLine("warning: " + warning);

        Assert.StartsWith("12.", catalog.Packages.FrameworkVersion);
        var button = catalog.Describe("TcHmiButton")!;
        Assert.Equal("TcHmi.Controls.System.TcHmiControl", button.FindAttribute("data-tchmi-left")!.DeclaredIn);
        Assert.Equal("String", button.FindAttribute("data-tchmi-text")!.TypeSummary);
        Assert.Contains(catalog.Functions.All, f => f.IsProjectFunction);
        // The 1.12 Framework's "Beckhoff.TwinCAT.HMI:200" is named nowhere in its manifest.
        Assert.Equal("System", catalog.FindType("TcHmi.Controls.System.TcHmiControl")!.Category);
        Assert.All(catalog.ControlTypes, t => Assert.DoesNotContain(":", t.Category));
    }
}
