using System.Diagnostics;
using TwinCatMcp.Hmi.Analysis;
using TwinCatMcp.Hmi.Tests.Catalog;
using TwinCatMcp.Hmi.Tests.Project;

namespace TwinCatMcp.Hmi.Tests.Analysis;

/// <summary>
/// Regression tests from the re-review of the validation and references fixes: places where the first fix went too
/// far (true findings lost) or not far enough.
/// </summary>
public sealed class HmiAnalysisReReviewTests : IDisposable
{
    private readonly MiniProject _mini = new();

    public void Dispose() => _mini.Dispose();

    // Review #21 follow-up: limiting UNKNOWN_SYMBOL to ADS runtimes dropped real findings on a real project whose pages bind
    // symbols such as ExternalCtrl.* and "Other Server.*", roots that are neither a runtime nor an extension of the project.
    // Extension symbols (by extension name, DOMAIN, TcHmi prefix) and dot-less built-ins stay unchecked.
    [Fact]
    public void DottedSymbolsUnderAnUnknownRootAreReported()
    {
        // A hand-made fake server config: only SYMBOLS and EXTENSIONS matter here.
        _mini.Write(@"Server\TcHmiSrv\TcHmiSrv.Config.default.json", """
            {
              "EXTENSIONS": { "MyRecipes": { "NAME": "MyRecipes", "ENABLED": true } },
              "SYMBOLS": {
                "PLC1.MAIN.bStart": { "DOMAIN": "ADS", "MAPPING": "PLC1::MAIN::bStart" },
                "ADS.AdsSync": { "DOMAIN": "ADS", "HIDDEN": true },
                "Vendor.Config": { "DOMAIN": "VendorExt", "HIDDEN": true }
              }
            }
            """);
        _mini.Write(@"Pages\Main.content", """
            <div id="Main" data-tchmi-type="TcHmi.Controls.System.TcHmiContent">
            <div id="Old" data-tchmi-type="TcHmi.Controls.Beckhoff.TcHmiTextblock" data-tchmi-text="%s%ExternalCtrl.GVL_Data.nCounter%/s%"></div>
            <div id="Spaced" data-tchmi-type="TcHmi.Controls.Beckhoff.TcHmiTextblock" data-tchmi-text="%s%Other Server.GVL_IO.bSensor1%/s%"></div>
            <div id="Missing" data-tchmi-type="TcHmi.Controls.Beckhoff.TcHmiTextblock" data-tchmi-text="%s%PLC1.MAIN.bMissing%/s%"></div>
            <div id="Ok" data-tchmi-type="TcHmi.Controls.Beckhoff.TcHmiTextblock" data-tchmi-text="%s%PLC1.MAIN.bStart|BindingMode=TwoWay%/s%"></div>
            <div id="Ext1" data-tchmi-type="TcHmi.Controls.Beckhoff.TcHmiTextblock" data-tchmi-text="%s%MyRecipes.Config::list%/s%"></div>
            <div id="Ext2" data-tchmi-type="TcHmi.Controls.Beckhoff.TcHmiTextblock" data-tchmi-text="%s%Vendor.Other%/s%"></div>
            <div id="Ext3" data-tchmi-type="TcHmi.Controls.Beckhoff.TcHmiTextblock" data-tchmi-text="%s%ADS.Diagnostics.x%/s%"></div>
            <div id="Ext4" data-tchmi-type="TcHmi.Controls.Beckhoff.TcHmiTextblock" data-tchmi-text="%s%TcHmiEventLogger.Config::x%/s%"></div>
            <div id="Builtin" data-tchmi-type="TcHmi.Controls.Beckhoff.TcHmiTextblock" data-tchmi-text="%s%ServerTime::x%/s%"></div>
            </div>
            """);
        var workspace = HmiWorkspace.Load(_mini.HmiprojPath);

        var issues = HmiPageValidator.Validate(workspace, ["Pages/Main.content"], includeProject: false)
            .Where(i => i.Code == "UNKNOWN_SYMBOL").ToList();

        Assert.Equal(["Missing", "Old", "Spaced"], issues.Select(i => i.ControlId).Order(StringComparer.Ordinal));
        var old = Assert.Single(issues, i => i.ControlId == "Old");
        // The fixture's ADS config has runtimes PLC1 and PLC2; the message names them so the fix is obvious.
        Assert.Contains("'ExternalCtrl' is not an ADS runtime of this project (PLC1, PLC2)", old.Message, StringComparison.Ordinal);
        Assert.Contains("MyRecipes", workspace.ServerDomains);
        Assert.DoesNotContain("PLC1", workspace.ServerDomains);
    }

    // Review #8 follow-up: one legacy-spelled element pasted into a current project must not switch off the catalog.
    [Fact]
    public void OneStrayLegacyTypeDoesNotMakeTheProjectLegacy()
    {
        using var fixture = new CatalogFixture();
        fixture.Write("packages.config", """
            <?xml version="1.0" encoding="utf-8"?>
            <packages>
              <package id="Beckhoff.TwinCAT.HMI.Framework" version="1.0.0" targetFramework="native1.12-tchmi" />
              <package id="Fake.Controls" version="2.0.0" targetFramework="native1.12-tchmi" />
              <package id="Beckhoff.TwinCAT.HMI.Server.Engineering" version="1.0.0" targetFramework="native1.12-tchmi" />
            </packages>
            """);
        fixture.Write(@"Pages\Page.content", """
            <div id="Page" data-tchmi-type="TcHmi.Controls.System.TcHmiContent">
            <div id="B1" data-tchmi-type="TcHmi.Controls.Beckhoff.TcHmiButton"></div>
            <div id="B2" data-tchmi-type="TcHmi.Controls.Beckhoff.TcHmiButton"></div>
            <div id="Stray" data-tchmi-type="tchmi-textblock"></div>
            </div>
            """);
        var workspace = HmiWorkspace.Load(Path.Combine(fixture.ProjectDirectory, "HMI.hmiproj"));

        var issues = HmiPageValidator.Validate(workspace, ["Pages/Page.content"], includeProject: false);

        Assert.DoesNotContain(issues, i => i.Code == "LEGACY_PROJECT");
        Assert.Contains(issues, i => i.Code == "UNKNOWN_TYPE" && i.ControlId == "Stray");
    }

    // Review #29 rest: pages the .hmiproj lists explicitly are not read through a junction either.
    [Fact]
    public void ListedPagesBehindAJunctionAreNotRead()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var pages = Path.Combine(_mini.HmiDirectory, "Pages");
        var outside = Path.Combine(_mini.Root, "OutsidePages");
        Directory.Move(pages, outside);
        if (!CreateJunction(pages, outside))
            return;
        try
        {
            Assert.True(HmiWorkspace.IsBehindLink(_mini.HmiDirectory, "Pages/Main.content"));
            Assert.False(HmiWorkspace.IsBehindLink(_mini.HmiDirectory, "Desktop.view"));

            var workspace = HmiWorkspace.Load(_mini.HmiprojPath);
            // Pages/Main.content and Pages/Unlisted.content are Content items of the fixture's .hmiproj.
            Assert.DoesNotContain(workspace.Pages.Keys, k => k.StartsWith("Pages/", StringComparison.OrdinalIgnoreCase));
            Assert.Contains("Desktop.view", workspace.Pages.Keys);
            Assert.Contains(workspace.ScanWarnings, w => w.Contains("junction", StringComparison.Ordinal));
        }
        finally
        {
            // Remove the link itself, not its target, before the fixture deletes the tree.
            Directory.Delete(pages);
        }
    }

    private static bool CreateJunction(string link, string target)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
            {
                UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
            });
            process!.WaitForExit(10000);
            return process.ExitCode == 0 && Directory.Exists(link);
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { return false; }
    }
}
