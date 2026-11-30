using System.Text.Json;
using TwinCatMcp.Hmi.Authoring;
using TwinCatMcp.Hmi.Catalog;
using TwinCatMcp.Hmi.Markup;
using TwinCatMcp.Hmi.Tests.Catalog;

namespace TwinCatMcp.Hmi.Tests.Authoring;

/// <summary>Page editor edge cases: attribute spellings, copied references, template roots, triggers and containers.</summary>
public sealed class HmiPageEditorEdgeTests : IDisposable
{
    private const string Button = HmiPageEditorTests.Button;
    private readonly CatalogFixture _fixture = new();
    private readonly HmiControlCatalog _catalog;

    public HmiPageEditorEdgeTests() => _catalog = HmiControlCatalog.Load(_fixture.ProjectDirectory);

    public void Dispose() => _fixture.Dispose();

    private HmiPageEditContext Context(bool strict = true) => new()
    {
        Describe = t => _catalog.Describe(t),
        EnumValues = r => _catalog.ResolveType(r).EnumValues,
        StrictAttributes = strict,
        OtherIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase),
    };

    private HmiPageEditResult Apply(string json, string text, HmiPageEditContext? context = null)
    {
        using var document = JsonDocument.Parse(json);
        return new HmiPageEditor(context ?? Context()).Apply(text, [.. document.RootElement.EnumerateArray().Select(e => e.Clone())]);
    }

    private static string HostPage(string extra = "") => string.Join("\r\n",
        "<div id=\"P\" data-tchmi-type=\"TcHmi.Controls.System.TcHmiContent\">",
        "",
        $"<div id=\"Lamp1\" data-tchmi-type=\"TcHmi.Controls.System.TcHmiUserControlHost\" data-tchmi-target-user-control=\"Controls/Lamp.usercontrol\"{extra}>",
        "",
        "</div>",
        "",
        "</div>");

    [Fact]
    public void Add_with_full_attribute_names_keeps_the_geometry()
    {
        var result = Apply("""[{"op":"add","type":"TcHmiButton","id":"b1","attributes":{"data-tchmi-left":50,"data-tchmi-top":20,"data-tchmi-width":140}}]""", HmiPageEditorTests.Page);
        var node = HmiMarkupDocument.Parse(result.Text).FindById("b1")!;
        Assert.Equal("50", node.GetValue("data-tchmi-left"));
        Assert.Equal("20", node.GetValue("data-tchmi-top"));
        Assert.Equal("140", node.GetValue("data-tchmi-width"));
        Assert.Single(node.Attributes, a => a.Name == "data-tchmi-left");
    }

    [Fact]
    public void Two_spellings_of_one_attribute_are_refused()
    {
        var error = Assert.Throws<HmiEditException>(() =>
            Apply("""[{"op":"add","type":"TcHmiButton","id":"b1","left":10,"attributes":{"data-tchmi-left":50}}]""", HmiPageEditorTests.Page));
        Assert.Contains("data-tchmi-left", error.Message);
    }

    [Fact]
    public void Copied_controls_keep_references_to_each_others_copies()
    {
        var source = string.Join("\r\n",
            "<div id=\"Src\" data-tchmi-type=\"TcHmi.Controls.System.TcHmiContent\">",
            "",
            "<div id=\"Lamp\" data-tchmi-type=\"" + Button + "\" data-tchmi-text=\"A\">",
            "",
            "</div>",
            "",
            "<div id=\"Lamp_1\" data-tchmi-type=\"" + Button + "\" data-tchmi-partner=\"%ctrl%Lamp%/ctrl%\">",
            "",
            "</div>",
            "",
            "</div>");
        const string target = "<div\r\n  id=\"Motor\"\r\n  data-tchmi-type=\"TcHmi.Controls.System.TcHmiUserControl\"\r\n></div>\r\n";
        var result = new HmiPageEditor(Context()).CopyChildren(target, source, "Pages/Src.content");
        var doc = HmiMarkupDocument.Parse(result.Text);
        var ids = doc.Root.Children.Select(c => c.Id!).ToArray();
        Assert.Equal($"%ctrl%{ids[0]}%/ctrl%", doc.FindById(ids[1])!.GetValue("partner"));
    }

    [Fact]
    public void A_script_block_on_a_template_root_keeps_the_end_tag_on_its_own_line()
    {
        const string template = "<div\r\n  id=\"Pumps\"\r\n  data-tchmi-type=\"TcHmi.Controls.System.TcHmiContent\"\r\n  data-tchmi-top=\"0\"\r\n  data-tchmi-left=\"0\"\r\n  data-tchmi-width=\"800\"\r\n  data-tchmi-height=\"640\"\r\n></div>\r\n";
        var context = new HmiPageEditContext { CatalogUnavailable = true, StrictAttributes = false };
        var color = Apply("""[{"op":"set","id":"Pumps","attributes":{"data-tchmi-background-color":{"color":"rgba(0, 0, 0, 1)"}}}]""", template, context);
        Assert.EndsWith("</script>\r\n</div>\r\n", color.Text);
        var trigger = Apply("""[{"op":"set_trigger","id":"Pumps","event":"onAttached","actions":[{"objectType":"Comment","active":true,"comment":"x"}]}]""", template, context);
        Assert.EndsWith("</script>\r\n</div>\r\n", trigger.Text);
        Assert.Equal("Pumps", HmiMarkupDocument.Parse(trigger.Text).Root.Id);
    }

    [Fact]
    public void A_new_trigger_on_the_control_itself_uses_the_designers_owner_form()
    {
        var result = Apply("""[{"op":"set_trigger","id":"btnStop","event":"onPressed","actions":[{"objectType":"Comment","active":true,"comment":"x"}]}]""", HmiPageEditorTests.Page);
        Assert.Contains("\"event\": \"%ctx%owner::Id|EventRegistrationMode=Resolve%/ctx%.onPressed\"", result.Text);

        // The owner form is found again for a replace and a remove.
        var replaced = Apply("""[{"op":"set_trigger","id":"btnStop","event":"onPressed","actions":[{"objectType":"Comment","active":true,"comment":"y"}]}]""", result.Text);
        Assert.Contains("\"comment\": \"y\"", replaced.Text);
        Assert.DoesNotContain("\"comment\": \"x\"", replaced.Text);
        var removed = Apply("""[{"op":"set_trigger","id":"btnStop","event":"onPressed","actions":null}]""", replaced.Text);
        Assert.DoesNotContain("owner::Id", removed.Text);
    }

    [Fact]
    public void Untouched_trigger_events_keep_their_exact_text()
    {
        var page = HmiPageEditorTests.Page.Replace("\"asyncWait\": true\r\n      }\r\n    ]", "\"asyncWait\": true\r\n      },\r\n      {\r\n        \"objectType\": \"Comment\",\r\n        \"active\": true,\r\n        \"comment\": \"Start <M1> & 'x' + y \\u00e4 \\/ € \U0001F600\"\r\n      }\r\n    ]", StringComparison.Ordinal);
        Assert.NotEqual(HmiPageEditorTests.Page, page);
        var start = page.IndexOf("\"comment\": ", StringComparison.Ordinal);
        var line = page[start..page.IndexOf('\r', start)];
        var result = Apply("""[{"op":"set_trigger","id":"btnStart","event":"onReleased","actions":[{"objectType":"Comment","active":true,"comment":"y"}]}]""", page);
        var got = result.Text[result.Text.IndexOf("\"comment\": \"Start", StringComparison.Ordinal)..];
        got = got[..got.IndexOf('\r')];
        Assert.Equal(line, got);
        Assert.Contains("onReleased", result.Text);
    }

    [Fact]
    public void A_user_control_hosts_parameter_is_set_by_its_property_name()
    {
        var result = Apply("""[{"op":"set","id":"Lamp1","attributes":{"Label":"L2"}}]""", HostPage(" data-tchmi-label=\"L1\""), Context(strict: false));
        Assert.Contains("data-tchmi-label=\"L2\"", result.Text);
    }

    [Fact]
    public void Controls_are_not_placed_inside_a_user_control_host()
    {
        Assert.Throws<HmiEditException>(() => Apply("""[{"op":"add","type":"TcHmiButton","id":"b1","parent":"Lamp1"}]""", HostPage()));
    }

    [Fact]
    public void A_control_placed_inside_a_non_container_gets_a_warning()
    {
        var result = Apply("""[{"op":"add","type":"TcHmiButton","id":"b1","parent":"btnStop"}]""", HmiPageEditorTests.Page);
        Assert.Contains(result.Warnings, w => w.Contains("not a known container", StringComparison.Ordinal));
    }
}
