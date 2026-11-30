using System.Diagnostics;
using TwinCatMcp.Hmi.Catalog;

namespace TwinCatMcp.Hmi.Tests.Catalog;

/// <summary>Cases found by running the catalog over real projects, rebuilt on the fake tree.</summary>
public class CatalogReviewTests
{
    private const string FrameworkRuntime = @"Packages\Beckhoff.TwinCAT.HMI.Framework.1.0.0\runtimes\native1.12-tchmi";
    private const string ControlsRuntime = @"Packages\Fake.Controls.2.0.0\runtimes\native1.12-tchmi";

    [Fact]
    public void ToolboxNamesMayBeLocalizedAndThe112SystemCategoryIsKnown()
    {
        using var fixture = new CatalogFixture();
        // 1.12 Framework: no provideMetadata, modules in "Beckhoff.TwinCAT.HMI:200".
        WriteRoot(fixture, Path.Combine(FrameworkRuntime, "Manifest.json"), """
            {
                "apiVersion": 1,
                "modules": [
                    { "type": "Control", "basePath": "Controls/System/TcHmiControl", "descriptionFile": "Description.json", "toolboxCategory": "Beckhoff.TwinCAT.HMI:200" },
                    { "type": "Control", "basePath": "Controls/System/TcHmiUserControlHost", "descriptionFile": "Description.json", "toolboxCategory": "Beckhoff.TwinCAT.HMI:200" }
                ]
            }
            """);
        // Vision.Controls style: localized names.
        WriteRoot(fixture, Path.Combine(ControlsRuntime, "Manifest.json"), """
            {
                "apiVersion": 1,
                "provideMetadata": { "toolbox": { "Fake.Controls": {
                    "200": { "de-DE": "Allgemein", "en-US": "Common" },
                    "210": { "default": "Fancy", "de-DE": "Schick", "en-US": "Fancy (en)" } } } },
                "modules": [
                    { "type": "Control", "basePath": "TcHmiButton", "descriptionFile": "Description.json", "toolboxCategory": "Fake.Controls:200" },
                    { "type": "Control", "basePath": "TcHmiFancyButton", "descriptionFile": "Description.json", "toolboxCategory": "Fake.Controls:210" }
                ]
            }
            """);
        var catalog = HmiControlCatalog.Load(fixture.ProjectDirectory);

        Assert.Equal("System", catalog.FindType("TcHmi.Controls.System.TcHmiControl")!.Category);
        Assert.Equal("Common", catalog.FindType("TcHmiButton")!.Category);
        Assert.Equal("Fancy", catalog.FindType("TcHmiFancyButton")!.Category);
    }

    [Fact]
    public void ReturnValueNullMeansNoReturnValue()
    {
        using var fixture = new CatalogFixture();
        fixture.Write(@"Functions\Async.function.json", """
            { "apiVersion": 1, "function": { "name": "Async", "namespace": "P", "returnValue": null, "arguments": [] } }
            """);
        fixture.Write(@"Functions\Undeclared.function.json", """
            { "apiVersion": 1, "function": { "name": "Undeclared", "namespace": "P", "arguments": [] } }
            """);
        var functions = HmiControlCatalog.Load(fixture.ProjectDirectory).Functions;

        Assert.Equal(HmiFunctionCatalog.NoReturnValue, functions.Find("P.Async")!.ReturnType);
        Assert.Null(functions.Find("P.Async")!.ReturnTypeRef);
        Assert.Equal("Any", functions.Find("P.Undeclared")!.ReturnType);
    }

    [Fact]
    public void CloseMatchesForAMistypedUserControlPath()
    {
        using var fixture = new CatalogFixture();
        var catalog = HmiControlCatalog.Load(fixture.ProjectDirectory);

        Assert.Null(catalog.Describe("Controls/Lmp.usercontrol", out var matches));
        Assert.Equal("Controls/Lamp.usercontrol", Assert.Single(matches));
        Assert.Contains("Controls/Lamp.usercontrol", catalog.CloseMatches(@"Controls\Lam.usercontrol"));
    }

    [Fact]
    public void OddUserControlRootElementsStillLoad()
    {
        using var fixture = new CatalogFixture();
        // A repeated attribute used to throw out of Load (ToDictionary on duplicate keys).
        fixture.Write(@"Controls\Twice.usercontrol",
            "<div id=\"Twice\" data-tchmi-type=\"TcHmi.Controls.System.TcHmiUserControl\" data-tchmi-creator-viewport-width=\"300\" data-tchmi-creator-viewport-height=\"120\" data-tchmi-creator-viewport-width=\"999\"></div>");
        // A comment before the root element.
        fixture.Write(@"Controls\Commented.usercontrol",
            "<!-- Lamp > variant -->\r\n<div id=\"Commented\" data-tchmi-type=\"TcHmi.Controls.System.TcHmiUserControl\" data-tchmi-creator-viewport-width=\"64\" data-tchmi-creator-viewport-height=\"32\"></div>");
        var catalog = HmiControlCatalog.Load(fixture.ProjectDirectory);

        Assert.Equal(new HmiSize(300, 120), catalog.FindType("Controls/Twice")!.DefaultSize);
        Assert.Equal(new HmiSize(64, 32), catalog.FindType("Controls/Commented")!.DefaultSize);
    }

    [Fact]
    public void JunctionsInsideTheProjectAreNotFollowed()
    {
        using var fixture = new CatalogFixture();
        var link = Path.Combine(fixture.ProjectDirectory, "Controls", "Loop");
        if (!TryCreateJunction(link, fixture.ProjectDirectory))
            return; // mklink unavailable: nothing to check on this machine.
        try
        {
            var catalog = HmiControlCatalog.Load(fixture.ProjectDirectory);
            Assert.Single(catalog.ControlTypes, t => t.IsUserControl);
            Assert.Single(catalog.Functions.All, f => f.IsProjectFunction);
        }
        finally
        {
            Directory.Delete(link); // removes the junction only
        }
    }

    [Fact]
    public void UnresolvedPlcTypesAreGuessedWithoutPrefixFalsePositives()
    {
        using var fixture = new CatalogFixture();
        var catalog = HmiControlCatalog.Load(fixture.ProjectDirectory);

        var array = catalog.ResolveType("tchmi:server#/definitions/PLC1.ARRAY (0..3) OF STRING(80)");
        Assert.False(array.Found);
        Assert.Equal(HmiTypeKind.Array, array.Kind);
        Assert.True(array.IsComplex);
        Assert.Equal(HmiTypeKind.Array, catalog.ResolveType("tchmi:server#/definitions/ADS-PLC.ARRAY_0..9_OF-ST_Motor").Kind);
        Assert.Equal(HmiTypeKind.String, catalog.ResolveType("tchmi:server#/definitions/ADS-PLC.STRING-64").Kind);

        // Struct names that merely start like a PLC primitive.
        Assert.Equal(HmiTypeKind.Unknown, catalog.ResolveType("tchmi:server#/definitions/PLC1.IntervalData").Kind);
        Assert.Equal(HmiTypeKind.Unknown, catalog.ResolveType("tchmi:server#/definitions/PLC1.RealValues").Kind);
        Assert.Equal(HmiTypeKind.Unknown, catalog.ResolveType("tchmi:general#/definitions/Interval").Kind);
        // eventFilter is not a PLC type but TcHmiSrv.Schema.json's filter array, known by name (CatalogPlacementTests).
        Assert.Equal(HmiTypeKind.Array, catalog.ResolveType("tchmi:server#/definitions/eventFilter").Kind);

        Assert.Equal(HmiTypeKind.Integer, catalog.ResolveType("tchmi:general#/definitions/UINT32").Kind);
        Assert.Equal(HmiTypeKind.Integer, catalog.ResolveType("tchmi:general#/definitions/ULINT").Kind);
        Assert.Equal(HmiTypeKind.Number, catalog.ResolveType("tchmi:general#/definitions/LREAL").Kind);
        Assert.Equal(HmiTypeKind.Number, catalog.ResolveType("tchmi:general#/definitions/REAL32").Kind);
    }

    [Fact]
    public void ACachedCatalogResolvesTypesFromManyThreads()
    {
        using var fixture = new CatalogFixture();
        var catalog = HmiControlCatalog.Load(fixture.ProjectDirectory);
        var refs = Enumerable.Range(0, 2000).Select(i => $"tchmi:general#/definitions/T{i}").ToList();

        Parallel.ForEach(refs, new ParallelOptions { MaxDegreeOfParallelism = 8 }, r => Assert.False(catalog.ResolveType(r).Found));
        Parallel.For(0, 200, _ => Assert.NotNull(catalog.Describe("TcHmiButton")));
    }

    private static void WriteRoot(CatalogFixture fixture, string relativePath, string content)
        => File.WriteAllText(Path.Combine(fixture.Root, relativePath), content);

    private static bool TryCreateJunction(string link, string target)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
            {
                UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
            })!;
            process.WaitForExit(10000);
            return process.ExitCode == 0 && Directory.Exists(link);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }
}
