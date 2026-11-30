using TwinCatMcp.Hmi.Preview;
using TwinCatMcp.Hmi.Project;
using static TwinCatMcp.Hmi.Tests.PreviewLayout.LayoutBuilder;

namespace TwinCatMcp.Hmi.Tests.PreviewLayout;

public class HmiLayoutAnalyzerTests
{
    private static List<HmiLayoutFinding> Of(IEnumerable<HmiLayoutFinding> findings, string code) => findings.Where(f => f.Code == code).ToList();

    // --- TEXT_OVERFLOW ---------------------------------------------------------------------------------------------

    [Fact]
    public void TextOverflow_ReportedWhenTextNeedsMoreRoom()
    {
        var page = WithRoot();
        page.Add("Caption", Button, 10, 10, 60, 40, text: Text("A much too long caption", 150, 60));
        var f = Assert.Single(Of(page.Analyze(), HmiLayoutAnalyzer.TextOverflow));
        Assert.Equal(["Caption"], f.ControlIds);
        Assert.Equal(HmiIssueSeverity.Warning, f.Severity);
        Assert.Contains("150 px of width but has 60", f.Message);
    }

    [Fact]
    public void TextOverflow_VerticalWrapReported()
    {
        var page = WithRoot();
        page.Add("Label", Textblock, 10, 10, 80, 20, text: Text("Wrapped text on three lines", 78, 80, needH: 42, haveH: 20));
        var f = Assert.Single(Of(page.Analyze(), HmiLayoutAnalyzer.TextOverflow));
        Assert.Contains("42 px of height but has 20", f.Message);
    }

    [Fact]
    public void TextOverflow_NotReportedWhenFittingOrWithinTolerance()
    {
        var page = WithRoot();
        page.Add("Fits", Button, 10, 10, 100, 40, text: Text("OK", 20, 100));
        page.Add("Rounding", Button, 10, 60, 100, 40, text: Text("Almost", 101.5, 100));
        page.Add("Hidden", Button, 10, 110, 30, 40, visible: false, text: Text("Hidden long caption", 150, 30));
        page.Add("Empty", Button, 10, 160, 30, 40, text: Text("", 150, 30));
        Assert.Empty(Of(page.Analyze(), HmiLayoutAnalyzer.TextOverflow));
    }

    // --- OVERLAP ---------------------------------------------------------------------------------------------------

    [Fact]
    public void Overlap_PartialOverlapOfSiblingsReported()
    {
        var page = WithRoot();
        page.Add("Back", Rectangle, 650, 100, 200, 100);
        page.Add("Cross", Button, 820, 150, 100, 40);
        var f = Assert.Single(Of(page.Analyze(), HmiLayoutAnalyzer.Overlap));
        Assert.Equal(["Back", "Cross"], f.ControlIds);
        Assert.Equal(new HmiRect(820, 150, 30, 40), f.Bounds);
        Assert.Contains("Cross (TcHmiButton) covers part of Back", f.Message);
    }

    [Fact]
    public void Overlap_StackedAtTheSamePlaceReported()
    {
        var page = WithRoot();
        page.Add("Start", Button, 10, 10, 100, 40);
        page.Add("StartCopy", Button, 11, 10, 100, 41);
        var f = Assert.Single(Of(page.Analyze(), HmiLayoutAnalyzer.Overlap));
        Assert.Contains("stacked at the same place", f.Message);
        Assert.Contains("Start (TcHmiButton) is hidden under StartCopy", f.Message);
    }

    [Fact]
    public void Overlap_ZIndexDecidesWhichIsOnTop()
    {
        var page = WithRoot();
        page.Add("Front", Button, 10, 10, 100, 40, zIndex: 5);
        page.Add("Behind", Button, 10, 10, 100, 40);
        Assert.Contains("Behind (TcHmiButton) is hidden under Front", Assert.Single(page.Analyze()).Message);
    }

    [Fact]
    public void Overlap_NotReportedForLayersHiddenSiblingsCousinsOrSlivers()
    {
        var page = WithRoot();
        page.Add("Panel", Rectangle, 0, 0, 400, 300);
        page.Add("Label", Textblock, 10, 10, 100, 20);          // on the panel: a deliberate layer
        page.Add("Twin", Button, 200, 10, 100, 40);
        page.Add("TwinAlt", Button, 200, 10, 100, 40, visible: false); // toggled by visibility
        page.Add("Edge", Button, 397, 10, 100, 40);              // 3 px sliver
        page.Add("Group", Container, 500, 0, 200, 200);
        page.Add("InGroup", Button, 0, 0, 600, 40, parent: "Group"); // overlaps Panel, but is not its sibling
        Assert.Empty(Of(page.Analyze(), HmiLayoutAnalyzer.Overlap));
    }

    // --- OUTSIDE_PARENT --------------------------------------------------------------------------------------------

    [Fact]
    public void OutsideParent_ReportedWithCutNote()
    {
        var page = WithRoot();
        page.Add("Host", Host, 200, 100, 100, 50);
        page.Add("Inner", Textblock, 260, 110, 80, 20, parent: "Host", visibleRect: new HmiRect(260, 110, 40, 20), clippedBy: "Host");
        var f = Assert.Single(Of(page.Analyze(), HmiLayoutAnalyzer.OutsideParent));
        Assert.Equal("Inner", f.ControlId);
        Assert.Contains("by 40 px and the part outside is cut off", f.Message);
        Assert.Empty(Of(page.Analyze(), HmiLayoutAnalyzer.HiddenByClip));
    }

    [Fact]
    public void OutsideParent_NotReportedForScrollingParentsOrWithinTolerance()
    {
        var page = WithRoot();
        page.Add("Region", Region, 400, 100, 200, 100, scrolls: true);
        page.Add("Content", Content, 400, 100, 200, 400, parent: "Region");
        page.Add("Group", Container, 10, 10, 100, 100);
        page.Add("Snug", Button, 8, 10, 104, 40, parent: "Group");   // 2 px each side: borders and rounding
        Assert.Empty(Of(page.Analyze(), HmiLayoutAnalyzer.OutsideParent));
    }

    // --- OUTSIDE_VIEWPORT ------------------------------------------------------------------------------------------

    [Fact]
    public void OutsideViewport_ReportedForOutermostControlOnly()
    {
        var page = WithRoot(width: 1200);
        page.Viewport = new HmiViewport(1024, 768);
        page.Add("Far", Container, 950, 400, 100, 40);
        page.Add("FarChild", Button, 960, 400, 80, 40, parent: "Far");
        var findings = Of(page.Analyze(), HmiLayoutAnalyzer.OutsideViewport);
        Assert.Equal(["Root"], findings.Select(f => f.ControlId));   // the view is wider than the browser
        Assert.Equal(HmiIssueSeverity.Warning, findings[0].Severity);

        var fitting = WithRoot();
        fitting.Add("Far", Container, 950, 400, 100, 40);
        fitting.Add("FarChild", Button, 960, 400, 80, 40, parent: "Far");
        Assert.Equal(["Far"], Of(fitting.Analyze(), HmiLayoutAnalyzer.OutsideViewport).Select(f => f.ControlId));
    }

    [Fact]
    public void OutsideViewport_NotReportedInsideScrollingRegion()
    {
        var page = WithRoot();
        page.Add("Region", Region, 0, 600, 300, 100, scrolls: true);
        page.Add("Content", Content, 0, 600, 300, 600, parent: "Region");
        page.Add("Low", Button, 10, 1100, 100, 40, parent: "Content");
        Assert.Empty(Of(page.Analyze(), HmiLayoutAnalyzer.OutsideViewport));
    }

    [Fact]
    public void OutsideViewport_PartialRootIsOnlyANote()
    {
        var page = WithRoot(Content, 1024, 1900);
        var f = Assert.Single(Of(page.Analyze(), HmiLayoutAnalyzer.OutsideViewport));
        Assert.Equal(HmiIssueSeverity.Info, f.Severity);
        Assert.Contains("region that shows it scrolls", f.Message);
    }

    // --- ZERO_SIZE -------------------------------------------------------------------------------------------------

    [Fact]
    public void ZeroSize_ReportedOnlyForVisibleControls()
    {
        var page = WithRoot();
        page.Add("Flat", ImageType, 10, 300, 0, 40);
        page.Add("HiddenFlat", ImageType, 10, 350, 0, 0, visible: false);
        page.Add("Normal", ImageType, 10, 400, 10, 10);
        var f = Assert.Single(Of(page.Analyze(), HmiLayoutAnalyzer.ZeroSize));
        Assert.Equal("Flat", f.ControlId);
        Assert.Equal(HmiIssueSeverity.Info, f.Severity);
    }

    [Fact]
    public void ZeroSize_ParentDoesNotMakeChildrenOutsideParent()
    {
        var page = WithRoot();
        page.Add("Anchor", Container, 100, 100, 0, 0);
        page.Add("Child", Button, 100, 100, 80, 40, parent: "Anchor");
        var findings = page.Analyze();
        Assert.Single(Of(findings, HmiLayoutAnalyzer.ZeroSize));
        Assert.Empty(Of(findings, HmiLayoutAnalyzer.OutsideParent));
    }

    // --- SMALL_TOUCH_TARGET ----------------------------------------------------------------------------------------

    [Fact]
    public void SmallTouchTarget_ReportedForOperableControls()
    {
        var page = WithRoot();
        page.Add("Tiny", Button, 10, 10, 60, 30);
        page.Add("Box", Textbox, 10, 50, 90, 26);
        page.Add("Big", Button, 10, 90, 32, 32);
        page.Add("Label", Textblock, 10, 130, 20, 12);
        var findings = Of(page.Analyze(), HmiLayoutAnalyzer.SmallTouchTarget);
        Assert.Equal(["Tiny", "Box"], findings.Select(f => f.ControlId));
        Assert.All(findings, f => Assert.Equal(HmiIssueSeverity.Info, f.Severity));
    }

    [Fact]
    public void SmallTouchTarget_RepeatedSizeBecomesOneFinding()
    {
        var page = WithRoot();
        for (var i = 0; i < 5; i++)
            page.Add("Set" + i, Button, 10, 10 + i * 40, 60, 30);
        page.Add("Other", Button, 200, 10, 50, 20);
        var findings = Of(page.Analyze(), HmiLayoutAnalyzer.SmallTouchTarget);
        Assert.Equal(2, findings.Count);
        var group = findings[0];
        Assert.Equal(5, group.ControlIds.Count);
        Assert.StartsWith("5 TcHmiButton controls of 60x30 px (Set0, Set1, Set2, …)", group.Message);
    }

    // --- HIDDEN_BY_CLIP --------------------------------------------------------------------------------------------

    [Fact]
    public void HiddenByClip_EntirelyCutOffReportedOnceForTheSubtree()
    {
        var page = WithRoot();
        page.Add("Host", Host, 200, 100, 100, 50);
        page.Add("Panel", Container, 200, 100, 100, 50, parent: "Host");
        page.Add("Deep", Container, 210, 220, 60, 40, parent: "Panel", visibleRect: new HmiRect(210, 150, 60, 0), clippedBy: "Host");
        page.Add("DeepChild", Button, 210, 220, 60, 40, parent: "Deep", visibleRect: new HmiRect(210, 150, 60, 0), clippedBy: "Host");
        var findings = page.Analyze();
        var f = Assert.Single(Of(findings, HmiLayoutAnalyzer.HiddenByClip));
        Assert.Equal("Deep", f.ControlId);
        Assert.Contains("entirely cut off: Host (TcHmiUserControlHost)", f.Message);
        Assert.Empty(Of(findings, HmiLayoutAnalyzer.OutsideParent));
    }

    [Fact]
    public void HiddenByClip_PartlyCutByGrandparent()
    {
        var page = WithRoot();
        page.Add("Grid", Container, 0, 0, 300, 100);
        page.Add("Cell", Region, 0, 0, 300, 100, parent: "Grid", scrolls: true);
        page.Add("Row", Button, 10, 80, 100, 40, parent: "Cell", visibleRect: new HmiRect(10, 80, 100, 20), clippedBy: "Grid");
        var f = Assert.Single(Of(page.Analyze(), HmiLayoutAnalyzer.HiddenByClip));
        Assert.Equal("Row", f.ControlId);
        Assert.Contains("shows only 100x20 of its 100x40 px", f.Message);
    }

    [Fact]
    public void HiddenByClip_NotReportedForScrollClipsOrSmallCuts()
    {
        var page = WithRoot();
        page.Add("Region", Region, 400, 100, 200, 100, scrolls: true);
        page.Add("Content", Content, 400, 100, 200, 400, parent: "Region");
        page.Add("Low", Button, 410, 400, 100, 40, parent: "Content", visibleRect: new HmiRect(410, 200, 100, 0), clippedBy: "Region");
        page.Add("Host", Host, 10, 10, 100, 50);
        page.Add("Shadow", Container, 10, 10, 100, 50, parent: "Host");
        page.Add("Edge", Button, 10, 10, 100, 51, parent: "Shadow", visibleRect: new HmiRect(10, 10, 100, 50), clippedBy: "Host");
        Assert.Empty(Of(page.Analyze(), HmiLayoutAnalyzer.HiddenByClip));
    }

    // --- general ---------------------------------------------------------------------------------------------------

    [Fact]
    public void Analyze_CapsEachCodeAndSaysSo()
    {
        var page = WithRoot();
        for (var i = 0; i < 8; i++)
            page.Add("Caption" + i, Button, 10, 10 + i * 50, 60, 40, text: Text("Long caption " + i, 150, 60));
        var findings = page.Analyze(new HmiLayoutOptions(MaxFindingsPerCode: 3));
        Assert.Equal(3, Of(findings, HmiLayoutAnalyzer.TextOverflow).Count);
        Assert.Contains("5 more TEXT_OVERFLOW findings", Assert.Single(Of(findings, HmiLayoutAnalyzer.FindingsCapped)).Message);
    }

    [Fact]
    public void Analyze_CleanPageHasNoFindings()
    {
        var page = WithRoot();
        page.Add("Header", Container, 0, 0, 1024, 80);
        page.Add("Logo", ImageType, 10, 10, 160, 60, parent: "Header");
        page.Add("Title", Textblock, 200, 20, 300, 30, parent: "Header", text: Text("Line 1", 50, 300));
        page.Add("Start", Button, 10, 100, 120, 50, text: Text("Start", 30, 120));
        page.Add("Stop", Button, 140, 100, 120, 50, text: Text("Stop", 30, 120));
        Assert.Empty(page.Analyze());
    }
}
