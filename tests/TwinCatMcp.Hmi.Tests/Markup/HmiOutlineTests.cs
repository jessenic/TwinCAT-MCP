using TwinCatMcp.Hmi.Markup;

namespace TwinCatMcp.Hmi.Tests.Markup;

public class HmiOutlineTests
{
    private static HmiMarkupDocument Sample() => HmiMarkupDocument.Parse(MarkupFixtures.Read("Sample.view"), "Sample.view");

    [Fact]
    public void RendersOneLinePerControl()
    {
        Assert.Equal(
            """
            Desktop TcHmiView L0 T0 WContent HContent minW100% minH100%
              MainGrid TcHmiGrid L0 T0 W100% H100% rows=[70,1factor]
                StartButton TcHmiButton L204 T5 W100 H60 [0,0] text=Démarrer is-enabled=%f%!%s%PLC1.MAIN.bFault%/s%%/f% background-color={"color":"rgba(55, 55, 55, 1)"} onPressed→WriteToSymbol(PLC1.MAIN.bStart=true) onReleased→WriteToSymbol(PLC1.MAIN.bStart=false)
                PageRegion TcHmiRegion L0 T0 W100% H100% [1,0] target-content=Pages/Main.content
                SpeedHost TcHmiUserControlHost L10 T20 W200 H40 [1,0] target-user-control=Controls/Value.usercontrol value=%s%PLC1.MAIN.rSpeed|BindingMode=TwoWay%/s% unit-text=m/min

            """.Replace("\r\n", "\n"),
            HmiOutline.Render(Sample()));
    }

    [Fact]
    public void MaxDepthCountsHiddenControls()
    {
        var outline = HmiOutline.Render(Sample(), new HmiOutlineOptions { MaxDepth = 1 });
        Assert.Equal(["Desktop TcHmiView L0 T0 WContent HContent minW100% minH100%", "  MainGrid TcHmiGrid L0 T0 W100% H100% rows=[70,1factor] (+3)"], outline.TrimEnd('\n').Split('\n'));
    }

    [Fact]
    public void ControlIdStartsTheOutlineThere()
    {
        var document = Sample();
        var outline = HmiOutline.Render(document, new HmiOutlineOptions { ControlId = "PageRegion" });
        Assert.Equal("PageRegion TcHmiRegion L0 T0 W100% H100% [1,0] target-content=Pages/Main.content\n", outline);

        var error = Assert.Throws<ArgumentException>(() => HmiOutline.Render(document, new HmiOutlineOptions { ControlId = "Nope" }));
        Assert.Contains("StartButton", error.Message);
    }

    [Fact]
    public void IsDefaultHidesAttributesAndLongValuesAreCut()
    {
        var options = new HmiOutlineOptions
        {
            IsDefault = (type, name, value) => type.EndsWith("TcHmiButton", StringComparison.Ordinal) && name == "data-tchmi-background-color",
            MaxValueLength = 12,
        };
        var line = HmiOutline.RenderLine(Sample().FindById("StartButton")!, options);
        Assert.DoesNotContain("background-color", line);
        Assert.Contains("is-enabled=%f%!%s%PLC1…", line); // a function expression is text and gets cut
        Assert.Contains("onPressed→WriteToSymbol…", line); // an event gets twice the value length

        var host = HmiOutline.RenderLine(Sample().FindById("SpeedHost")!, options);
        Assert.Contains("value=%s%PLC1.MAIN.rSpeed|BindingMode=TwoWay%/s%", host); // a whole binding is never cut
        Assert.Contains("target-user-control=Controls/Va…", host);
    }

    [Fact]
    public void ActionsAreSummarized()
    {
        var triggers = HmiTriggers.Parse(MarkupFixtures.Read("Triggers.json"));
        var summaries = triggers.Events.SelectMany(e => e.Actions).Select(a => HmiOutline.SummarizeAction(a, 200)).ToList();
        Assert.Equal(
        [
            "",
            "WriteToSymbol(PLC1.MAIN.bStart=true)",
            "Condition(PLC1.MAIN.bAuto==true AND !%pp%Locked%/pp%==true ? WriteToSymbol(StatusText::Text=PLC1.MAIN.sStatus) : PLC1.MAIN.nMode>2 ? Function(SetLocale) : SwitchCase(i:SelectedSlot: 1 cases))",
            "Condition(PLC1.MAIN.bAlarm==true ? ControlApiFunction(NavMenu.closeMenu) : ActionTemplate(Open view))",
            "WriteToSymbol(pp:Value=%pp%Value%/pp% + %i%Step%/i%)",
        ], summaries);
    }

    [Fact]
    public void PlainElementsAndNonPixelUnitsAreShown()
    {
        var document = HmiMarkupDocument.Parse(MarkupFixtures.Read("Syntax.content"));
        var outline = HmiOutline.Render(document).Split('\n');
        Assert.Contains("  Expression TcHmiCombobox L1.5% W50%", outline[3]);
        Assert.Equal("  (no id) <div>", outline[4]);
        Assert.Equal("    Inner TcHmiImage src=Images/a.png", outline[5]);
    }

    private static HmiControlNode Button(string trigger, string extra = "")
        => HmiMarkupDocument.Parse($"<div id=\"B\" data-tchmi-type=\"TcHmi.Controls.Beckhoff.TcHmiButton\"{extra}>"
                                   + $"<script data-tchmi-target-attribute=\"data-tchmi-trigger\" type=\"application/json\">{trigger}</script></div>").Root;

    [Fact]
    public void ClearedEventsAndEmptyTriggersAreNotShown()
    {
        // The designer leaves { "event": "", "actions": [] } behind; it used to render as a lone "→".
        Assert.Equal("B TcHmiButton onPressed→Function(X)",
            HmiOutline.RenderLine(Button("""[ { "event": "", "actions": [] }, { "event": "B.onPressed", "actions": [ { "objectType": "Function", "fn": "X" } ] } ]""")));
        Assert.Equal("B TcHmiButton", HmiOutline.RenderLine(Button("\n")));
    }

    [Fact]
    public void ANavigationTargetIsShownWhole()
    {
        // The written value is what a navigation button is about; it used to be cut at half the value length.
        var line = HmiOutline.RenderLine(Button("""
            [ { "event": "B.onPressed", "actions": [ { "objectType": "WriteToSymbol", "symbolExpression": "%ctrl%ContentRegion::TargetContent%/ctrl%",
              "value": { "objectType": "StaticValue", "value": "Pages/Process/Motors.content" } } ] } ]
            """));
        Assert.Equal("B TcHmiButton onPressed→WriteToSymbol(ContentRegion::TargetContent=\"Pages/Process/Motors.content\")", line);
    }

    [Fact]
    public void TruncationDoesNotSplitASurrogatePair()
    {
        var line = HmiOutline.RenderLine(HmiMarkupDocument.Parse("<div id=\"T\" data-tchmi-type=\"X\" data-tchmi-text=\"abc\U0001F600def\"></div>").Root,
            new HmiOutlineOptions { MaxValueLength = 5 });
        Assert.EndsWith("text=abc…", line);
    }

    [Fact]
    public void ScriptBlockValuesAreMinifiedWithoutEscaping()
    {
        // Minified with Utf8JsonWriter (JsonSerializer.Serialize failed in hosts with reflection-based serialization
        // disabled, e.g. a file-based app); non-ASCII and HTML characters stay readable.
        var line = HmiOutline.RenderLine(HmiMarkupDocument.Parse(
            "<div id=\"C\" data-tchmi-type=\"X\"><script data-tchmi-target-attribute=\"data-tchmi-fill-color\" type=\"application/json\">\n{\n  \"color\": \"rgba(1, 2, 3, 1)\",\n  \"text\": \"é<b>\"\n}\n</script></div>").Root);
        Assert.Equal("C X fill-color={\"color\":\"rgba(1, 2, 3, 1)\",\"text\":\"é<b>\"}", line);
    }

    private static HmiControlNode Parse(string markup, string id) => HmiMarkupDocument.Parse(markup).FindById(id)!;

    [Fact]
    public void AnchoredControlsShowTheirRightAndBottomEdges()
    {
        // A start page: the event grid fills from y 438 to the bottom; the outline used to say "0,438 100%x-".
        Assert.Equal("Events TcHmiEventGrid L0 T438 R0 B0 W100%", HmiOutline.RenderLine(Parse(
            """<div id="Events" data-tchmi-type="TcHmi.Controls.Beckhoff.TcHmiEventGrid" data-tchmi-left="0" data-tchmi-top="438" data-tchmi-width="100" data-tchmi-width-unit="%" data-tchmi-bottom="0" data-tchmi-right="0"></div>""", "Events")));
        // An AxisErrorFrame control: placed only by its four edges, no width or height; it used to be "20,20".
        Assert.Equal("Img TcHmiImage L20 T20 R20 B20", HmiOutline.RenderLine(Parse(
            """<div id="Img" data-tchmi-type="TcHmi.Controls.Beckhoff.TcHmiImage" data-tchmi-left="20" data-tchmi-top="20" data-tchmi-right="20" data-tchmi-bottom="20"></div>""", "Img")));
        // Right-anchored with a unit and no left; tokens keep the fixed L T R B order whatever the markup order.
        Assert.Equal("Box TcHmiContainer T6 R5% W340 H1007", HmiOutline.RenderLine(Parse(
            """<div id="Box" data-tchmi-type="TcHmi.Controls.System.TcHmiContainer" data-tchmi-right="5" data-tchmi-right-unit="%" data-tchmi-top="6" data-tchmi-width="340" data-tchmi-height="1007"></div>""", "Box")));
    }

    [Fact]
    public void SizeModesAndMinMaxAreShown()
    {
        var line = HmiOutline.RenderLine(Parse(
            """<div id="C" data-tchmi-type="TcHmi.Controls.System.TcHmiContainer" data-tchmi-left="10" data-tchmi-width="999" data-tchmi-width-mode="Parent" data-tchmi-height-mode="Content" data-tchmi-min-width="100" data-tchmi-min-width-unit="%" data-tchmi-max-height="400" data-tchmi-min-height="20" data-tchmi-max-width="50"></div>""", "C"));
        // The width value is ignored with width-mode Parent, so it is not shown.
        Assert.Equal("C TcHmiContainer L10 WParent HContent minW100% maxW50 minH20 maxH400", line);

        // Mode Value is the default and shows the value.
        Assert.Equal("D X W30 H10", HmiOutline.RenderLine(Parse(
            """<div id="D" data-tchmi-type="X" data-tchmi-width="30" data-tchmi-width-mode="Value" data-tchmi-height="10"></div>""", "D")));
    }

    [Fact]
    public void GridChildrenAlwaysShowTheirCell()
    {
        // A Desktop.view: header buttons without indices are in cell [0,0] (TcHmiControl's defaultValueInternal).
        var document = HmiMarkupDocument.Parse(
            """
            <div id="G" data-tchmi-type="TcHmi.Controls.System.TcHmiGrid">
            <div id="NoIndex" data-tchmi-type="TcHmi.Controls.Beckhoff.TcHmiButton" data-tchmi-left="1229" data-tchmi-top="5"></div>
            <div id="ColumnOnly" data-tchmi-type="TcHmi.Controls.Beckhoff.TcHmiButton" data-tchmi-grid-column-index="2"></div>
            <div id="Inner" data-tchmi-type="TcHmi.Controls.System.TcHmiContainer"><div id="Nested" data-tchmi-type="TcHmi.Controls.Beckhoff.TcHmiButton"></div></div>
            </div>
            """);
        Assert.Equal("NoIndex TcHmiButton L1229 T5 [0,0]", HmiOutline.RenderLine(document.FindById("NoIndex")!));
        Assert.Equal("ColumnOnly TcHmiButton [0,2]", HmiOutline.RenderLine(document.FindById("ColumnOnly")!));
        // Only direct children of a grid sit in a cell.
        Assert.Equal("Nested TcHmiButton", HmiOutline.RenderLine(document.FindById("Nested")!));
    }

    [Fact]
    public void BoundGridIndicesAndUnitsAreKept()
    {
        // A 3PointSwitch user control: grid-row-index="%f%1%/f%" is row 1, not the default 0, and the attribute itself is hidden.
        var document = HmiMarkupDocument.Parse(
            """
            <div id="G" data-tchmi-type="TcHmi.Controls.System.TcHmiGrid">
            <div id="Bound" data-tchmi-type="TcHmi.Controls.Beckhoff.TcHmiTextblock" data-tchmi-grid-row-index="%f%1%/f%" data-tchmi-grid-column-index="0"
                 data-tchmi-width="%ctrl%Box::Width%/ctrl%" data-tchmi-width-unit="%" data-tchmi-height="%ctrl%Box::Height%/ctrl%"></div>
            </div>
            <div id="Outside" data-tchmi-type="TcHmi.Controls.Beckhoff.TcHmiTextblock" data-tchmi-grid-row-index="%s%PLC1.Row%/s%"></div>
            """);
        Assert.Equal("Bound TcHmiTextblock W%ctrl%Box::Width%/ctrl%% H%ctrl%Box::Height%/ctrl% [%f%1%/f%,0]", HmiOutline.RenderLine(document.FindById("Bound")!));
        Assert.Equal("Outside TcHmiTextblock [%s%PLC1.Row%/s%,0]", HmiOutline.RenderLine(document.FindById("Outside")!));
    }
}
