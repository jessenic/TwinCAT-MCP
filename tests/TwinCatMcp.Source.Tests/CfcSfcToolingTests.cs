using Xunit;

namespace TwinCatMcp.Source.Tests;

/// <summary>
/// The read side of the CFC and SFC edit tools: listElements returns the Ids the operations take, for the whole
/// body, and nothing for other languages.
/// </summary>
public sealed class CfcSfcToolingTests
{
    private static readonly string Folder = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Graphical", "3.1.4026.27");

    private static string Fixture(string name) => File.ReadAllText(Path.Combine(Folder, name));

    [Fact]
    public void List_elements_returns_cfc_elements_with_ids_and_pins()
    {
        var body = Fixture("cfc-elements.xml");

        var shaped = PlcCodeOutput.Shape("PRG_Cfc", "PROGRAM PRG_Cfc\r\n", body, new CodeReadOptions(ListElements: true));

        Assert.Null(shaped.Elements);
        Assert.Null(shaped.SfcElements);
        Assert.NotNull(shaped.CfcElements);
        Assert.Equal(CfcEditor.ListElements(body).Select(e => e.Id), shaped.CfcElements!.Select(e => e.Id));
        Assert.Contains(shaped.CfcElements!, e => e.Kind == "box" && e.Pins.Count > 0);
        Assert.Contains(shaped.CfcElements!, e => e.Kind == "input" && e.Order == 0);
    }

    [Fact]
    public void List_elements_returns_sfc_steps_and_transitions()
    {
        var body = Fixture("sfc-step-transition-jump.xml");

        var shaped = PlcCodeOutput.Shape("PRG_Sfc", "PROGRAM PRG_Sfc\r\n", body, new CodeReadOptions(ListElements: true));

        Assert.Null(shaped.Elements);
        Assert.Null(shaped.CfcElements);
        Assert.NotNull(shaped.SfcElements);
        Assert.Contains(shaped.SfcElements!, e => e.Kind == "Step" && e.Name == "Init (initial)");
        Assert.Contains(shaped.SfcElements!, e => e.Kind == "Transition");
        Assert.Contains(shaped.SfcElements!, e => e.Kind == "Jump");
        Assert.All(shaped.SfcElements!, e => Assert.False(string.IsNullOrEmpty(e.Id)));
    }

    /// <summary>A composer and a selector XAE stored (probe 9): the view shows the structure value and the members read from it.</summary>
    [Theory]
    [InlineData("3.1.4026.27")]
    [InlineData("3.1.4024.78")]
    public void The_view_shows_a_composer_as_a_structure_and_a_selector_as_member_reads(string build)
    {
        string Read(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Graphical", build, name));

        var composer = GraphicalCodeRenderer.Render(Read("cfc-composer.xml"))!;
        var selector = GraphicalCodeRenderer.Render(Read("cfc-selector.xml"))!;

        Assert.Contains("stOut := ST_Pair(a := bA, b := nB);", composer);
        Assert.Contains("bX := stIn.a;", selector);
        Assert.Contains("nY := stIn.b;", selector);
        Assert.DoesNotContain("unrendered", composer + selector);
        Assert.DoesNotContain("NOT RENDERED", composer + selector);
    }

    [Fact]
    public void Without_list_elements_no_cfc_or_sfc_list_is_returned()
    {
        var cfc = PlcCodeOutput.Shape("PRG_Cfc", null, Fixture("cfc-elements.xml"), new CodeReadOptions());
        var sfc = PlcCodeOutput.Shape("PRG_Sfc", null, Fixture("sfc-step-transition-jump.xml"), new CodeReadOptions());

        Assert.Null(cfc.CfcElements);
        Assert.Null(sfc.SfcElements);
    }
}
