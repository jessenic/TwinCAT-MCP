using System.Diagnostics;
using TwinCatMcp.Hmi.Analysis;
using TwinCatMcp.Hmi.Project;
using TwinCatMcp.Hmi.Tests.Catalog;
using TwinCatMcp.Hmi.Tests.Project;

namespace TwinCatMcp.Hmi.Tests.Analysis;

/// <summary>
/// Regression tests for the review of validation and references: each one reproduces a false positive or a missed
/// reference seen on a real project, on hand-made pages in the Mini fixture (packages not restored) or the catalog
/// fixture (packages restored).
/// </summary>
public sealed class HmiAnalysisReviewTests : IDisposable
{
    private readonly MiniProject _mini = new();

    public void Dispose() => _mini.Dispose();

    private HmiWorkspace Workspace() => HmiWorkspace.Load(_mini.HmiprojPath);

    private const string MotorJson = """
        {
          "$schema": "",
          "parameters": [
            { "name": "data-tchmi-speed", "propertyName": "Speed", "type": "tchmi:general#/definitions/Number", "defaultValue": 0 },
            { "name": "data-tchmi-names", "propertyName": "Names", "type": "tchmi:general#/definitions/Array", "defaultValue": [] }
          ]
        }
        """;

    private static string Trigger(string json) => $"""<script data-tchmi-target-attribute="data-tchmi-trigger" type="application/json">{json}</script>""";

    // Review #2, #15, #33: an indexed or member parameter binding is a use of the declared parameter.
    [Fact]
    public void ParameterWithIndexOrMemberIsTheDeclaredParameter()
    {
        _mini.Write(@"Controls\Motor.usercontrol.json", MotorJson);
        _mini.Write(@"Controls\Motor.usercontrol", """
            <div id="Motor" data-tchmi-type="TcHmi.Controls.System.TcHmiUserControl">
            <div id="A" data-tchmi-type="TcHmi.Controls.Beckhoff.TcHmiTextblock" data-tchmi-text="%pp%Names[0]%/pp%"></div>
            <div id="B" data-tchmi-type="TcHmi.Controls.Beckhoff.TcHmiTextblock" data-tchmi-text="%pp%Speed::a[1]::b%/pp%"></div>
            <div id="C" data-tchmi-type="TcHmi.Controls.Beckhoff.TcHmiTextblock" data-tchmi-text="%pp%Speed.Value%/pp%"></div>
            <div id="D" data-tchmi-type="TcHmi.Controls.Beckhoff.TcHmiTextblock" data-tchmi-text="%pp%Torque[2]%/pp%"></div>
            </div>
            """);

        var issues = HmiPageValidator.Validate(Workspace(), ["Controls/Motor.usercontrol"], includeProject: false)
            .Where(i => i.Code == "UNKNOWN_PARAMETER").ToList();

        var torque = Assert.Single(issues);
        Assert.Equal("D", torque.ControlId);
        Assert.Contains("%pp%Torque%/pp%", torque.Message, StringComparison.Ordinal);
    }

    // Review #3, #14: references to a parameter include its indexed and member uses, in attributes and triggers.
    [Fact]
    public void ParameterReferencesIncludeIndexesAndMembers()
    {
        _mini.Write(@"Controls\Motor.usercontrol.json", MotorJson);
        _mini.Write(@"Controls\Motor.usercontrol", "<div id=\"Motor\" data-tchmi-type=\"TcHmi.Controls.System.TcHmiUserControl\">\n" +
            "<div id=\"A\" data-tchmi-type=\"TcHmi.Controls.Beckhoff.TcHmiTextblock\" data-tchmi-text=\"%pp%Names[0]%/pp%\"></div>\n" +
            "<div id=\"B\" data-tchmi-type=\"TcHmi.Controls.Beckhoff.TcHmiTextblock\" data-tchmi-text=\"%pp%Speed::Status%/pp%\">\n" +
            Trigger("""[{"event":"%pp%Speed::Status%/pp%","actions":[]}]""") + "\n</div>\n" +
            "<div id=\"C\" data-tchmi-type=\"TcHmi.Controls.Beckhoff.TcHmiTextblock\" data-tchmi-text=\"%pp%SpeedLimit%/pp%\"></div>\n" +
            "</div>");
        var workspace = Workspace();

        Assert.Equal(["A"], HmiReferences.Find(workspace, HmiReferenceKind.Parameter, "Names").Select(r => r.ControlId));
        var speed = HmiReferences.Find(workspace, HmiReferenceKind.Parameter, "Speed");
        Assert.Equal(2, speed.Count);
        Assert.All(speed, r => Assert.Equal("B", r.ControlId));
        Assert.Contains(speed, r => r.Where.StartsWith("trigger", StringComparison.Ordinal));
    }

    // Review #4, #16, #17, #34: unrestored packages give one RESTORE_NEEDED, not an UNKNOWN_ATTRIBUTE for every
    // inherited attribute of a user control host nor an UNKNOWN_FUNCTION for every framework function.
    [Fact]
    public void UnrestoredPackagesDoNotFloodAttributeAndFunctionWarnings()
    {
        _mini.Write(@"Pages\Main.content", """
            <div id="Main" data-tchmi-type="TcHmi.Controls.System.TcHmiContent">
            <div id="M1" data-tchmi-type="TcHmi.Controls.System.TcHmiUserControlHost" data-tchmi-target-user-control="Controls/Motor.usercontrol"
                 data-tchmi-left="10" data-tchmi-top="20" data-tchmi-width="100" data-tchmi-height="50" data-tchmi-zindex="3"
                 data-tchmi-text="%f%TcHmi.Functions.Beckhoff.ToString(1)%/f%">
            <script data-tchmi-target-attribute="data-tchmi-trigger" type="application/json">
            [{"event":"M1.onAttached","actions":[
              {"objectType":"Function","active":true,"fn":"TcHmi.Functions.Beckhoff.CreateBinding","fnParams":[]},
              {"objectType":"Function","active":true,"fn":"TcHmi.Functions.HMI.Formatt","fnParams":[]}]}]
            </script>
            </div>
            </div>
            """);

        var issues = HmiPageValidator.Validate(Workspace(), ["Pages/Main.content"], includeProject: false);

        Assert.Single(issues, i => i.Code == "RESTORE_NEEDED");
        Assert.DoesNotContain(issues, i => i.Code == "UNKNOWN_ATTRIBUTE");
        // A misspelt function in the project's own namespace is still found; Beckhoff ones cannot be judged.
        var function = Assert.Single(issues, i => i.Code == "UNKNOWN_FUNCTION");
        Assert.Contains("TcHmi.Functions.HMI.Formatt", function.Message, StringComparison.Ordinal);
    }

    // Review #20 and the restored side of #4: with the packages there, attributes and %f% calls are checked.
    [Fact]
    public void RestoredCatalogChecksAttributesAndFunctionExpressionCalls()
    {
        using var fixture = RestoredCatalog();
        fixture.Write(@"Pages\Page.content", """
            <div id="Page" data-tchmi-type="TcHmi.Controls.System.TcHmiContent">
            <div id="Lamp1" data-tchmi-type="TcHmi.Controls.System.TcHmiUserControlHost" data-tchmi-target-user-control="Controls/Lamp.usercontrol"
                 data-tchmi-left="10" data-tchmi-width="80" data-tchmi-label="L1"></div>
            <div id="Btn" data-tchmi-type="TcHmi.Controls.Beckhoff.TcHmiButton" data-tchmi-bogus="1"
                 data-tchmi-text="%f%TcHmi.Functions.Fake.FormatThng(Number(%s%PLC1.MAIN.Number%/s%))%/f%">
            <script data-tchmi-target-attribute="data-tchmi-trigger" type="application/json">
            [{"event":"Btn.onPressed","actions":[{"objectType":"WriteToSymbol","active":true,"symbolExpression":"%i%X%/i%",
              "value":{"objectType":"FunctionExpression","valueType":"tchmi:general#/definitions/String","functionExpression":"%f%TcHmi.Functions.Fake.Missing(1)%/f%"}}]}]
            </script>
            </div>
            <div id="Ok" data-tchmi-type="TcHmi.Controls.Beckhoff.TcHmiButton" data-tchmi-text="%f%TcHmi.Functions.Fake.FormatThing(1).toFixed(0)%/f%"></div>
            </div>
            """);

        var workspace = HmiWorkspace.Load(Path.Combine(fixture.ProjectDirectory, "HMI.hmiproj"));
        Assert.False(workspace.Catalog.RestoreNeeded);
        var issues = HmiPageValidator.Validate(workspace, ["Pages/Page.content"], includeProject: false);

        Assert.DoesNotContain(issues, i => i.Code == "RESTORE_NEEDED");
        Assert.Equal(["Btn"], issues.Where(i => i.Code == "UNKNOWN_ATTRIBUTE").Select(i => i.ControlId));
        var functions = issues.Where(i => i.Code == "UNKNOWN_FUNCTION").Select(i => i.Message).ToList();
        Assert.Equal(2, functions.Count);
        Assert.Contains(functions, m => m.Contains("TcHmi.Functions.Fake.FormatThng", StringComparison.Ordinal));
        Assert.Contains(functions, m => m.Contains("TcHmi.Functions.Fake.Missing", StringComparison.Ordinal));
    }

    // Review #5, #21: hidden mapped symbols and server-extension symbols are not unmapped PLC symbols.
    [Fact]
    public void HiddenAndExtensionSymbolsAreNotReportedAsUnmapped()
    {
        // A hand-made fake server config: only SYMBOLS matters here.
        _mini.Write(@"Server\TcHmiSrv\TcHmiSrv.Config.default.json", """
            {
              "SYMBOLS": {
                "PLC1.MAIN.bStart": { "DOMAIN": "ADS", "MAPPING": "PLC1::MAIN::bStart" },
                "PLC1.MAIN.bHidden": { "DOMAIN": "ADS", "MAPPING": "PLC1::MAIN::bHidden", "HIDDEN": true },
                "TcHmiRecipeManagement.Config": { "DOMAIN": "TcHmiRecipeManagement", "HIDDEN": true }
              }
            }
            """);
        _mini.Write(@"Pages\Main.content", """
            <div id="Main" data-tchmi-type="TcHmi.Controls.System.TcHmiContent">
            <div id="A" data-tchmi-type="TcHmi.Controls.Beckhoff.TcHmiTextblock" data-tchmi-text="%s%PLC1.MAIN.bHidden%/s%"></div>
            <div id="B" data-tchmi-type="TcHmi.Controls.Beckhoff.TcHmiTextblock" data-tchmi-text="%s%TcHmiRecipeManagement.Config::recipeList%/s%"></div>
            <div id="C" data-tchmi-type="TcHmi.Controls.Beckhoff.TcHmiTextblock" data-tchmi-text="%s%TcHmiEventLogger.Config::x%/s%"></div>
            <div id="D" data-tchmi-type="TcHmi.Controls.Beckhoff.TcHmiTextblock" data-tchmi-text="%s%PLC1.MAIN.bMissing%/s%"></div>
            </div>
            """);
        var workspace = Workspace();

        var issues = HmiPageValidator.Validate(workspace, ["Pages/Main.content"], includeProject: false);

        Assert.Equal(["D"], issues.Where(i => i.Code == "UNKNOWN_SYMBOL").Select(i => i.ControlId));
        // The symbol list for picking a binding still leaves the hidden ones out.
        Assert.Null(workspace.Symbols.Get("PLC1.MAIN.bHidden"));
        Assert.Contains("PLC1", workspace.AdsRuntimes);
    }

    // Review #7, #26: a requested page that does not exist is an error, not a clean result.
    [Fact]
    public void RequestedPagesThatDoNotExistAreErrors()
    {
        var issues = HmiPageValidator.Validate(Workspace(), ["Nonexistent.view", @"..\Other\Desktop.view", @"C:\Windows\win.ini", "pages/main.content"], includeProject: false);

        var missing = issues.Where(i => i.Code == "PAGE_NOT_FOUND").ToList();
        Assert.Equal(3, missing.Count);
        Assert.All(missing, i => Assert.Equal(HmiIssueSeverity.Error, i.Severity));
        Assert.Contains(missing, i => i.Path == "Nonexistent.view");
        Assert.DoesNotContain(missing, i => i.Path!.Contains("main", StringComparison.OrdinalIgnoreCase));
    }

    // Review #8, #22: a 1.10 project gets one LEGACY_PROJECT instead of an error per control.
    [Fact]
    public void LegacyProjectIsReportedOnceInsteadOfUnknownTypes()
    {
        using var fixture = RestoredCatalog();
        fixture.Write(@"Desktop.view", """
            <div id="Desktop" data-tchmi-type="tchmi-view">
            <div id="T1" data-tchmi-type="tchmi-textblock" data-tchmi-text="a"></div>
            <div id="T2" data-tchmi-type="tchmi-textbox"></div>
            </div>
            """);

        var issues = HmiPageValidator.Validate(HmiWorkspace.Load(Path.Combine(fixture.ProjectDirectory, "HMI.hmiproj")));

        Assert.Single(issues, i => i.Code == "LEGACY_PROJECT" && i.Severity == HmiIssueSeverity.Info);
        Assert.DoesNotContain(issues, i => i.Code is "UNKNOWN_TYPE" or "UNKNOWN_ATTRIBUTE" or "RESTORE_NEEDED");
    }

    // Review #11, #23: the designer's %ctx%owner spelling is labelled with the event name.
    [Fact]
    public void OwnerEventIsLabelledWithTheEventName()
    {
        _mini.Write(@"Pages\Main.content", "<div id=\"Main\" data-tchmi-type=\"TcHmi.Controls.System.TcHmiContent\">\n" +
            "<div id=\"Btn\" data-tchmi-type=\"TcHmi.Controls.Beckhoff.TcHmiButton\">\n" +
            Trigger("""[{"event":"%ctx%owner::id|EventRegistrationMode=Resolve%/ctx%.onPressed","actions":[{"objectType":"WriteToSymbol","active":true,"symbolExpression":"%s%PLC1.MAIN.bStart%/s%","value":true}]}]""") +
            "\n</div>\n</div>");

        var reference = Assert.Single(HmiReferences.Find(Workspace(), HmiReferenceKind.Symbol, "PLC1.MAIN.bStart"));
        Assert.Equal("trigger onPressed", reference.Where);
    }

    // Review #12: symbols in fnParams, conditions, SwitchCase, function expressions and JavaScript are references too.
    [Fact]
    public void SymbolReferencesSearchTheWholeTrigger()
    {
        _mini.Write(@"Pages\Main.content", "<div id=\"Main\" data-tchmi-type=\"TcHmi.Controls.System.TcHmiContent\">\n" +
            "<div id=\"Btn\" data-tchmi-type=\"TcHmi.Controls.Beckhoff.TcHmiButton\">\n" +
            Trigger("""
                [{"event":"Btn.onPressed","actions":[
                  {"objectType":"SwitchCase","active":true,"compare":{"objectType":"Symbol","symbolExpression":"%s%PLC1.A.Compare%/s%"},
                   "cases":[{"caseValue":{"objectType":"StaticValue","value":1},"actions":[
                     {"objectType":"Function","active":true,"fn":"TcHmi.Functions.Beckhoff.CreateBinding","fnParams":[
                       {"objectType":"Symbol","symbolExpression":"%s%PLC1.A.FnParam%/s%"}]}]}]},
                  {"objectType":"Condition","active":true,"parts":[{"if":[{"compare1":{"objectType":"Symbol","symbolExpression":"%s%PLC1.A.Cond%/s%"},"compareOperator":"==","compare2":{"objectType":"StaticValue","value":true}}],"then":[]}]},
                  {"objectType":"WriteToSymbol","active":true,"symbolExpression":"%i%X%/i%","value":{"objectType":"FunctionExpression","functionExpression":"%f%Number(%s%PLC1.A.Expr%/s%)%/f%"}},
                  {"objectType":"JavaScript","active":true,"sourceLines":["var x = '%s%PLC1.A.Script%/s%';"]}]},
                 {"event":"Btn.onMouseEnter","actions":[{"objectType":"WriteToSymbol","active":true,"symbolExpression":"%s%PLC1.B.Other%/s%","value":1}]}]
                """) + "\n</div>\n</div>");
        var workspace = Workspace();

        foreach (var symbol in new[] { "PLC1.A.Compare", "PLC1.A.FnParam", "PLC1.A.Cond", "PLC1.A.Expr", "PLC1.A.Script" })
            Assert.Equal("trigger onPressed", Assert.Single(HmiReferences.Find(workspace, HmiReferenceKind.Symbol, symbol)).Where);
        // Review #24: only the event that uses the target is reported, not every event of the attribute.
        Assert.Equal("trigger onMouseEnter", Assert.Single(HmiReferences.Find(workspace, HmiReferenceKind.Symbol, "PLC1.B")).Where);
    }

    // Review #13: a control is referenced by the events it raises and by %ctrl% bindings in fnParams.
    [Fact]
    public void ControlReferencesIncludeEventSourcesAndFnParams()
    {
        _mini.Write(@"Pages\Main.content", "<div id=\"Main\" data-tchmi-type=\"TcHmi.Controls.System.TcHmiContent\">\n" +
            "<div id=\"Grid\" data-tchmi-type=\"TcHmi.Controls.Beckhoff.TcHmiDatagrid\"></div>\n" +
            "<div id=\"Watcher\" data-tchmi-type=\"TcHmi.Controls.Beckhoff.TcHmiButton\">\n" +
            Trigger("""
                [{"event":"Grid.onDataChanged","actions":[{"objectType":"Comment","comment":"x"}]},
                 {"event":"%ctrl%Grid%/ctrl%.onSelectionChanged","actions":[]},
                 {"event":"Watcher.onPressed","actions":[{"objectType":"Function","active":true,"fn":"TcHmi.Functions.Beckhoff.RemoveBinding","fnParams":[{"objectType":"Symbol","symbolExpression":"%ctrl%Grid%/ctrl%"}]}]},
                 {"event":"Watcher.onMouseEnter","actions":[]}]
                """) + "\n</div>\n</div>");

        var references = HmiReferences.Find(Workspace(), HmiReferenceKind.Control, "Grid");

        Assert.Equal(["trigger Grid.onDataChanged", "trigger Grid.onSelectionChanged", "trigger onPressed"], references.Select(r => r.Where));
        Assert.All(references, r => Assert.Equal("Watcher", r.ControlId));
    }

    // Review #19: functions match as whole names, ignoring case, in attributes and trigger expressions alike.
    [Fact]
    public void FunctionReferencesMatchWholeNames()
    {
        _mini.Write(@"Pages\Main.content", "<div id=\"Main\" data-tchmi-type=\"TcHmi.Controls.System.TcHmiContent\">\n" +
            "<div id=\"A\" data-tchmi-type=\"TcHmi.Controls.Beckhoff.TcHmiButton\" data-tchmi-visibility=\"%f%TcHmi.Functions.Beckhoff.ConvertBooleanToVisibility(%s%PLC1.MAIN.Number%/s% == 0, 'Number(')%/f%\">\n" +
            Trigger("""[{"event":"A.onPressed","actions":[{"objectType":"WriteToSymbol","active":true,"symbolExpression":"%i%X%/i%","value":{"objectType":"FunctionExpression","functionExpression":"%f%TcHmi.Functions.Beckhoff.ToString(1)%/f%"}}]}]""") +
            "\n</div>\n</div>");
        var workspace = Workspace();

        Assert.Empty(HmiReferences.Find(workspace, HmiReferenceKind.Function, "Visibility"));
        Assert.Empty(HmiReferences.Find(workspace, HmiReferenceKind.Function, "Number"));
        Assert.Single(HmiReferences.Find(workspace, HmiReferenceKind.Function, "convertbooleantovisibility"));
        Assert.Single(HmiReferences.Find(workspace, HmiReferenceKind.Function, "Beckhoff.ConvertBooleanToVisibility"));
        Assert.StartsWith("trigger", Assert.Single(HmiReferences.Find(workspace, HmiReferenceKind.Function, "tostring")).Where, StringComparison.Ordinal);
    }

    // Review #24: page and user control URLs match whole path segments, with or without a leading slash.
    [Fact]
    public void PageReferencesMatchWholePathSegments()
    {
        _mini.Write(@"Pages\Main.content", """
            <div id="Main" data-tchmi-type="TcHmi.Controls.System.TcHmiContent">
            <div id="Other" data-tchmi-type="TcHmi.Controls.System.TcHmiUserControlHost" data-tchmi-target-user-control="Controls/BigMotor.usercontrol"></div>
            <div id="Slash" data-tchmi-type="TcHmi.Controls.System.TcHmiUserControlHost" data-tchmi-target-user-control="/Controls/Motor.usercontrol"></div>
            </div>
            """);
        var workspace = Workspace();

        Assert.Equal(["Slash"], HmiReferences.Find(workspace, HmiReferenceKind.UserControl, "Motor.usercontrol").Select(r => r.ControlId));
        Assert.Equal(["Slash"], HmiReferences.Find(workspace, HmiReferenceKind.UserControl, "Controls/Motor.usercontrol").Select(r => r.ControlId));
    }

    [Theory]
    [InlineData("Controls/Motor.usercontrol", "Motor.usercontrol", true)]
    [InlineData("/Controls/Motor.usercontrol", "Controls/Motor.usercontrol", true)]
    [InlineData("Controls\\Motor.usercontrol", "controls/motor.usercontrol", true)]
    [InlineData("Controls/BigMotor.usercontrol", "Motor.usercontrol", false)]
    [InlineData("Motor.usercontrol", "Controls/Motor.usercontrol", false)]
    [InlineData("Controls/Motor.usercontrol.json", "Controls/Motor.usercontrol", false)]
    public void UrlMatchingIsAnchored(string value, string target, bool expected)
        => Assert.Equal(expected, HmiAnalysisText.UrlMatches(value, target));

    [Theory]
    [InlineData("MotorNames[0]", "MotorNames")]
    [InlineData("Axis::Status", "Axis")]
    [InlineData("Recipe.fSpeeds[0]", "Recipe")]
    [InlineData("Obj::a[1]::b", "Obj")]
    [InlineData(" Speed |BindingMode=TwoWay", "Speed")]
    public void RootNameCutsIndexesAndMembers(string path, string expected)
        => Assert.Equal(expected, HmiAnalysisText.RootName(path));

    // Review #18: %ctrl% bindings and trigger targets must name a control that exists.
    [Fact]
    public void ReferencesToMissingControlsAreReported()
    {
        _mini.Write(@"Controls\Motor.usercontrol.json", MotorJson);
        _mini.Write(@"Controls\Motor.usercontrol", """
            <div id="Motor" data-tchmi-type="TcHmi.Controls.System.TcHmiUserControl">
            <div id="Motor_Inner" data-tchmi-type="TcHmi.Controls.Beckhoff.TcHmiTextblock" data-tchmi-text="%ctrl%Motor_Twin::Text%/ctrl%"></div>
            <div id="Motor_Twin" data-tchmi-type="TcHmi.Controls.Beckhoff.TcHmiTextblock" data-tchmi-text="%ctrl%Start::Text%/ctrl%"></div>
            </div>
            """);
        _mini.Write(@"Pages\Main.content", "<div id=\"Main\" data-tchmi-type=\"TcHmi.Controls.System.TcHmiContent\">\n" +
            "<div id=\"Start\" data-tchmi-type=\"TcHmi.Controls.Beckhoff.TcHmiButton\" data-tchmi-text=\"%ctrl%Gone::Text%/ctrl%\">\n" +
            Trigger("""
                [{"event":"Ghost.onPressed","actions":[{"objectType":"ControlApiFunction","active":true,"control":"Phantom","fn":"close","fnParams":[]}]},
                 {"event":"Start.onPressed","actions":[{"objectType":"WriteToSymbol","active":true,"symbolExpression":"%ctrl%Motor_Inner::Text%/ctrl%","value":"x"},
                   {"objectType":"WriteToSymbol","active":true,"symbolExpression":"%ctrl%Desktop::Width%/ctrl%","value":1}]}]
                """) + "\n</div>\n</div>");

        var issues = HmiPageValidator.Validate(Workspace(), ["Pages/Main.content", "Controls/Motor.usercontrol"], includeProject: false)
            .Where(i => i.Code == "UNKNOWN_CONTROL").ToList();

        // Gone, Ghost and Phantom exist nowhere; Motor_Inner exists only inside the user control. Desktop (another
        // page) and the user control's own ids used inside it are fine.
        Assert.Equal(4, issues.Count);
        Assert.All(issues, i => Assert.Equal("Pages/Main.content", i.Path));
        foreach (var id in new[] { "'Gone'", "'Ghost'", "'Phantom'", "'Motor_Inner'" })
            Assert.Contains(issues, i => i.Message.Contains(id, StringComparison.Ordinal));
    }

    [Fact]
    public void RepeatedAttributeIsReported()
    {
        _mini.Write(@"Pages\Main.content", """
            <div id="Main" data-tchmi-type="TcHmi.Controls.System.TcHmiContent">
            <div id="A" data-tchmi-type="TcHmi.Controls.Beckhoff.TcHmiButton" data-tchmi-zindex="1" data-tchmi-text="a" data-tchmi-ZINDEX="2"></div>
            </div>
            """);

        var issue = Assert.Single(HmiPageValidator.Validate(Workspace(), ["Pages/Main.content"], includeProject: false), i => i.Code == "DUPLICATE_ATTRIBUTE");
        Assert.Equal("A", issue.ControlId);
        Assert.Equal(HmiIssueSeverity.Warning, issue.Severity);
    }

    // Review #29: the page scan does not follow junctions and stops at its caps with a warning.
    [Fact]
    public void PageScanSkipsJunctionsAndReportsCaps()
    {
        var outside = Path.Combine(_mini.Root, "Outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "Foreign.content"), "<div></div>");
        var link = Path.Combine(_mini.HmiDirectory, "Linked");
        if (CreateJunction(link, outside))
        {
            try
            {
                var workspace = Workspace();
                Assert.DoesNotContain(workspace.Pages.Keys, k => k.StartsWith("Linked/", StringComparison.OrdinalIgnoreCase));
                Assert.Empty(workspace.ScanWarnings);
            }
            finally
            {
                // Removing the link itself (not recursively) leaves the target alone, and the fixture cleanup cannot.
                Directory.Delete(link);
            }
        }

        var warnings = new List<string>();
        var found = HmiWorkspace.EnumeratePageFiles(_mini.HmiDirectory, warnings, maxDirectories: 2);
        Assert.NotEmpty(warnings);
        Assert.True(found.Count < Directory.GetFiles(_mini.HmiDirectory, "*.content", SearchOption.AllDirectories).Length + 2);

        warnings.Clear();
        HmiWorkspace.EnumeratePageFiles(_mini.HmiDirectory, warnings, maxDepth: 0);
        Assert.Contains(warnings, w => w.Contains("deeper", StringComparison.Ordinal));
    }

    /// <summary>The catalog fixture with only restored packages pinned, so RestoreNeeded is false.</summary>
    private static CatalogFixture RestoredCatalog()
    {
        var fixture = new CatalogFixture();
        fixture.Write("packages.config", """
            <?xml version="1.0" encoding="utf-8"?>
            <packages>
              <package id="Beckhoff.TwinCAT.HMI.Framework" version="1.0.0" targetFramework="native1.12-tchmi" />
              <package id="Fake.Controls" version="2.0.0" targetFramework="native1.12-tchmi" />
              <package id="Beckhoff.TwinCAT.HMI.Server.Engineering" version="1.0.0" targetFramework="native1.12-tchmi" />
            </packages>
            """);
        return fixture;
    }

    private static bool CreateJunction(string link, string target)
    {
        if (!OperatingSystem.IsWindows())
            return false;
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
