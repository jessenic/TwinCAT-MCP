using TwinCatMcp.Hmi.Analysis;
using TwinCatMcp.Hmi.Tests.Project;

namespace TwinCatMcp.Hmi.Tests.Analysis;

/// <summary>Validation and references over the Mini fixture project (its packages are not restored, on purpose).</summary>
public sealed class HmiAnalysisTests : IDisposable
{
    private readonly MiniProject _mini = new();

    public HmiAnalysisTests()
    {
        _mini.Write(@"Controls\Motor.usercontrol.json", """
            {
              "$schema": "",
              "parameters": [
                { "name": "data-tchmi-speed", "propertyName": "Speed", "type": "tchmi:general#/definitions/Number", "defaultValue": 0 }
              ]
            }
            """);
        _mini.Write(@"Controls\Motor.usercontrol", """
            <div id="Motor" data-tchmi-type="TcHmi.Controls.System.TcHmiUserControl">
            <div id="Motor_Speed" data-tchmi-type="TcHmi.Controls.Beckhoff.TcHmiTextblock" data-tchmi-text="%pp%Speed%/pp%"></div>
            <div id="Motor_Torque" data-tchmi-type="TcHmi.Controls.Beckhoff.TcHmiTextblock" data-tchmi-text="%pp%Torque%/pp%"></div>
            </div>
            """);
        _mini.Write(@"Pages\Main.content", """
            <div id="Main" data-tchmi-type="TcHmi.Controls.System.TcHmiContent" data-tchmi-width="1366" data-tchmi-height="668">
            <div id="Start" data-tchmi-type="TcHmi.Controls.Beckhoff.TcHmiButton" data-tchmi-text="%s%PLC1.MAIN.sLabel%/s%">
            <script data-tchmi-target-attribute="data-tchmi-trigger" type="application/json">
            [{"event":"Start.onPressed","actions":[{"objectType":"WriteToSymbol","active":true,"symbolExpression":"%s%PLC1.MAIN.bStart%/s%","value":true,"asyncWait":true}]}]
            </script>
            </div>
            <div id="Echo" data-tchmi-type="TcHmi.Controls.Beckhoff.TcHmiTextblock" data-tchmi-text="%ctrl%Start::Text%/ctrl%"></div>
            <div id="Echo" data-tchmi-type="TcHmi.Controls.Beckhoff.TcHmiTextblock"></div>
            <div id="M1" data-tchmi-type="TcHmi.Controls.System.TcHmiUserControlHost" data-tchmi-target-user-control="Controls/Motor.usercontrol" data-tchmi-speed="%s%PLC1.MAIN.Motor.rSpeed%/s%"></div>
            <div id="V1" data-tchmi-type="TcHmi.Controls.System.TcHmiUserControlHost" data-tchmi-target-user-control="Controls/Valve.usercontrol"></div>
            <div id="X1" data-tchmi-type="TcHmi.Controls.System.TcHmiUserControlHost" data-tchmi-target-user-control="Controls/Nope.usercontrol"></div>
            </div>
            """);
    }

    public void Dispose() => _mini.Dispose();

    private HmiWorkspace Workspace() => HmiWorkspace.Load(_mini.HmiprojPath);

    [Fact]
    public void ValidatorReportsPageProblemsAndProjectIssues()
    {
        var issues = HmiPageValidator.Validate(Workspace());
        string[] Codes(string page) => issues.Where(i => i.Path == page).Select(i => $"{i.Code}:{i.ControlId}").ToArray();

        Assert.Contains("DUPLICATE_ID:Echo", Codes("Pages/Main.content"));
        Assert.Contains("UNREGISTERED_USERCONTROL:V1", Codes("Pages/Main.content"));
        Assert.Contains("MISSING_USERCONTROL:X1", Codes("Pages/Main.content"));
        Assert.DoesNotContain("UNREGISTERED_USERCONTROL:M1", Codes("Pages/Main.content"));
        Assert.Contains("UNKNOWN_PARAMETER:Motor_Torque", Codes("Controls/Motor.usercontrol"));
        Assert.DoesNotContain("UNKNOWN_PARAMETER:Motor_Speed", Codes("Controls/Motor.usercontrol"));
        // The packages are not restored: the validator says so instead of calling every control type unknown.
        Assert.Contains(issues, i => i.Code == "RESTORE_NEEDED");
        Assert.DoesNotContain(issues, i => i.Code == "UNKNOWN_TYPE");
        // Project consistency issues come along (the fixture has an orphan script).
        Assert.Contains(issues, i => i.Code == "ORPHAN_SCRIPT");
    }

    [Fact]
    public void ValidatorCanCheckSelectedPagesOnly()
    {
        var issues = HmiPageValidator.Validate(Workspace(), ["Controls/Motor.usercontrol"], includeProject: false);
        Assert.All(issues.Where(i => i.Code != "RESTORE_NEEDED"), i => Assert.Equal("Controls/Motor.usercontrol", i.Path));
        Assert.Contains(issues, i => i.Code == "UNKNOWN_PARAMETER");
    }

    [Fact]
    public void ReferencesFindAttributesAndTriggerActions()
    {
        var workspace = Workspace();

        var symbol = HmiReferences.Find(workspace, HmiReferenceKind.Symbol, "PLC1.MAIN.bStart");
        var trigger = Assert.Single(symbol);
        Assert.Equal("Start", trigger.ControlId);
        Assert.StartsWith("trigger", trigger.Where);

        // A symbol finds its members too.
        Assert.Single(HmiReferences.Find(workspace, HmiReferenceKind.Symbol, "PLC1.MAIN.Motor"));

        // The control's own trigger event (Start.onPressed) is a reference too: renaming Start breaks it.
        var control = HmiReferences.Find(workspace, HmiReferenceKind.Control, "Start");
        Assert.Equal(["Start", "Echo"], control.Select(r => r.ControlId));

        var hosts = HmiReferences.Find(workspace, HmiReferenceKind.UserControl, "Controls/Motor.usercontrol");
        Assert.Contains(hosts, r => r.ControlId == "M1" && r.Where == "data-tchmi-target-user-control");

        var parameter = HmiReferences.Find(workspace, HmiReferenceKind.Parameter, "Speed");
        Assert.Equal("Motor_Speed", Assert.Single(parameter).ControlId);
    }

    [Theory]
    [InlineData("PLC1.MAIN.Motor", "PLC1.MAIN.Motor", true)]
    [InlineData("PLC1.MAIN.Motor.rSpeed", "PLC1.MAIN.Motor", true)]
    [InlineData("PLC1.MAIN.Motor::rSpeed", "PLC1.MAIN.Motor", true)]
    [InlineData("PLC1.MAIN.Motor[2]", "PLC1.MAIN.Motor", true)]
    [InlineData("PLC1.MAIN.Motor|BindingMode=TwoWay", "PLC1.MAIN.Motor", true)]
    [InlineData("PLC1.MAIN.Motors", "PLC1.MAIN.Motor", false)]
    public void SymbolMatchingCoversMembersButNotLookalikes(string symbol, string target, bool expected)
        => Assert.Equal(expected, HmiReferences.SymbolMatches(symbol, target));

    [Fact]
    public void ConventionsSummarizeTheProject()
    {
        var digest = HmiConventions.Digest(Workspace());
        Assert.Contains(digest.PageFolders, f => f.StartsWith("Pages", StringComparison.Ordinal));
        Assert.Contains(digest.UserControlFolders, f => f.StartsWith("Controls", StringComparison.Ordinal));
        Assert.Contains(digest.ControlTypes, t => t.StartsWith("TcHmiUserControlHost", StringComparison.Ordinal));
    }
}
