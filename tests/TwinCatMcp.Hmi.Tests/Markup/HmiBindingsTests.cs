using TwinCatMcp.Hmi.Markup;

namespace TwinCatMcp.Hmi.Tests.Markup;

public class HmiBindingsTests
{
    [Theory]
    [InlineData("%s%PLC1.MAIN.x%/s%", HmiBindingKind.ServerSymbol, "PLC1.MAIN.x")]
    [InlineData("%i%DebugMode%/i%", HmiBindingKind.InternalSymbol, "DebugMode")]
    [InlineData("%pp%Value%/pp%", HmiBindingKind.Parameter, "Value")]
    [InlineData("%ctrl%Region::TargetContent%/ctrl%", HmiBindingKind.Control, "Region::TargetContent")]
    [InlineData("%ctx%owner::Id|EventRegistrationMode=Resolve%/ctx%", HmiBindingKind.Context, "owner::Id")]
    [InlineData("%f%1 + 2%/f%", HmiBindingKind.Function, "1 + 2")]
    [InlineData("%tr%Control::TcHmi.Controls.Beckhoff.TcHmiTrendLineChart::YAxisLabelFontColor%/tr%", HmiBindingKind.ThemedResource, "Control::TcHmi.Controls.Beckhoff.TcHmiTrendLineChart::YAxisLabelFontColor")]
    [InlineData("%l%Service.Title%/l%", HmiBindingKind.Localization, "Service.Title")]
    [InlineData("%xyz%Something%/xyz%", HmiBindingKind.Unknown, "Something")]
    public void EachMarkerHasItsKind(string value, HmiBindingKind kind, string path)
    {
        var binding = Assert.Single(HmiBindings.Extract(value));
        Assert.Equal(kind, binding.Kind);
        Assert.Equal(path, binding.Path);
        Assert.Equal(value, binding.Text);
        Assert.Equal(new HmiTextSpan(0, value.Length), binding.Span);
        Assert.True(HmiBindings.IsSingleBinding(value, out _));
    }

    [Fact]
    public void OptionsAreSplitFromThePath()
    {
        var binding = Assert.Single(HmiBindings.Extract("%s%PLC1.MAIN.rSpeed|BindingMode=TwoWay|BindingEvent=onValueChanged%/s%"));
        Assert.Equal("PLC1.MAIN.rSpeed|BindingMode=TwoWay|BindingEvent=onValueChanged", binding.Expression);
        Assert.Equal("PLC1.MAIN.rSpeed", binding.Path);
        Assert.Equal("TwoWay", binding.Options["BindingMode"]);
        Assert.Equal("onValueChanged", binding.Options["bindingevent"]);
    }

    [Fact]
    public void ControlBindingsNameTheControlAndMember()
    {
        var property = Assert.Single(HmiBindings.Extract("%ctrl%Region::TargetContent%/ctrl%"));
        Assert.Equal("Region", property.ControlId);
        Assert.Equal("TargetContent", property.Member);

        var control = Assert.Single(HmiBindings.Extract("%ctrl%Popup_1%/ctrl%"));
        Assert.Equal("Popup_1", control.ControlId);
        Assert.Null(control.Member);

        var owner = Assert.Single(HmiBindings.Extract("%ctx%owner::Id|EventRegistrationMode=Resolve%/ctx%"));
        Assert.Equal("owner", owner.ControlId);
        Assert.Equal("Id", owner.Member);
        Assert.Null(Assert.Single(HmiBindings.Extract("%s%A%/s%")).ControlId);
    }

    [Fact]
    public void NestedBindingsAreChildrenAndFlattenedInOrder()
    {
        const string value = "%f%!%s%PLC1.GVL.Fault%/s% && %i%Mode%/i% == 1%/f%";
        var top = Assert.Single(HmiBindings.ExtractTopLevel(value));
        Assert.Equal(HmiBindingKind.Function, top.Kind);
        Assert.Equal("!%s%PLC1.GVL.Fault%/s% && %i%Mode%/i% == 1", top.Path); // '|' and '&' are JavaScript here
        Assert.Equal(2, top.Children.Count);

        var all = HmiBindings.Extract(value);
        Assert.Equal([HmiBindingKind.Function, HmiBindingKind.ServerSymbol, HmiBindingKind.InternalSymbol], all.Select(b => b.Kind));
        Assert.Equal([0, 1, 1], all.Select(b => b.Depth));
        Assert.Equal("%s%PLC1.GVL.Fault%/s%", all[1].Span.Slice(value));
        Assert.Equal("%i%Mode%/i%", all[2].Span.Slice(value));
    }

    [Fact]
    public void FunctionInFunctionMatchesClosingMarkersByDepth()
    {
        const string value = "%f%Outer(%f%Inner(%s%X%/s%)%/f%, 1)%/f% and %s%Y%/s%";
        var top = HmiBindings.ExtractTopLevel(value);
        Assert.Equal(["%f%Outer(%f%Inner(%s%X%/s%)%/f%, 1)%/f%", "%s%Y%/s%"], top.Select(b => b.Text));
        Assert.Equal("%f%Inner(%s%X%/s%)%/f%", Assert.Single(top[0].Children).Text);
        Assert.Equal(4, HmiBindings.Extract(value).Count);
    }

    [Fact]
    public void BindingsInsideTextAreFoundWithSpans()
    {
        const string value = "Speed: %s%PLC1.rSpeed%/s% m/min (%l%Unit%/l%)";
        var bindings = HmiBindings.Extract(value);
        Assert.Equal(2, bindings.Count);
        Assert.Equal(7, bindings[0].Span.Start);
        Assert.Equal("%l%Unit%/l%", bindings[1].Span.Slice(value));
        Assert.False(HmiBindings.IsSingleBinding(value, out _));
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("100%")]
    [InlineData("50% of 100%")]
    [InlineData("tchmi:general#/definitions/STRING%2880%29")]
    [InlineData("%s%Never closed")]
    [InlineData("%s%Wrong close%/i%")]
    [InlineData("%%")]
    [InlineData("%/s%")]
    public void TextWithoutClosedMarkersHasNoBindings(string? value)
        => Assert.Empty(HmiBindings.Extract(value));

    [Fact]
    public void AnUnclosedMarkerDoesNotHideALaterBinding()
    {
        var binding = Assert.Single(HmiBindings.Extract("%s%open and %i%Closed%/i%"));
        Assert.Equal(HmiBindingKind.InternalSymbol, binding.Kind);
    }

    [Fact]
    public void ManyUnclosedMarkersStayFast()
    {
        // Each unclosed "%a%" used to search to the end of the text: quadratic, minutes for a long script.
        var text = string.Concat(Enumerable.Repeat("%a%", 100_000)) + "%s%X%/s%";
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var binding = Assert.Single(HmiBindings.Extract(text));
        Assert.Equal("%s%X%/s%", binding.Text);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"took {watch.Elapsed}");
    }

    [Fact]
    public void AnEarlierFailedOpenDoesNotHideALaterPairOfTheSameMarker()
        => Assert.Equal("%s%B%/s%", Assert.Single(HmiBindings.Extract("%s%%s%B%/s%")).Text);
}
