using System.Text.Json;
using TwinCatMcp.Hmi.Authoring;
using TwinCatMcp.Hmi.Catalog;
using TwinCatMcp.Hmi.Markup;
using TwinCatMcp.Hmi.Tests.Catalog;

namespace TwinCatMcp.Hmi.Tests.Authoring;

/// <summary>
/// Golden tests of edit_hmi_page operations: each compares the whole result with the expected text, so they prove
/// that only the intended lines change and every other character of the page stays as the designer wrote it.
/// </summary>
public sealed class HmiPageEditorTests : IDisposable
{
    internal const string Button = "TcHmi.Controls.Beckhoff.TcHmiButton";

    /// <summary>A small content page in the designer's format (CRLF, blank lines between siblings).</summary>
    internal static readonly string Page = string.Join("\r\n",
        "<div id=\"Motors\" data-tchmi-type=\"TcHmi.Controls.System.TcHmiContent\" data-tchmi-top=\"0\" data-tchmi-left=\"0\" data-tchmi-width=\"100\" data-tchmi-height=\"100\" data-tchmi-width-unit=\"%\" data-tchmi-height-unit=\"%\">",
        "",
        "<div id=\"btnStart\" data-tchmi-type=\"" + Button + "\" data-tchmi-height=\"40\" data-tchmi-height-unit=\"px\" data-tchmi-left=\"10\" data-tchmi-left-unit=\"px\" data-tchmi-text=\"Start\" data-tchmi-top=\"10\" data-tchmi-top-unit=\"px\" data-tchmi-width=\"120\" data-tchmi-width-unit=\"px\">",
        "<script data-tchmi-target-attribute=\"data-tchmi-background-color\" type=\"application/json\">",
        "{",
        "  \"color\": \"rgba(55, 55, 55, 1)\"",
        "}",
        "</script>",
        "<script data-tchmi-target-attribute=\"data-tchmi-trigger\" type=\"application/json\">[",
        "  {",
        "    \"event\": \"btnStart.onPressed\",",
        "    \"actions\": [",
        "      {",
        "        \"objectType\": \"WriteToSymbol\",",
        "        \"active\": true,",
        "        \"symbolExpression\": \"%s%PLC1.MAIN.bStart%/s%\",",
        "        \"value\": {",
        "          \"objectType\": \"StaticValue\",",
        "          \"valueType\": \"tchmi:general#/definitions/BOOL\",",
        "          \"value\": true",
        "        },",
        "        \"asyncWait\": true",
        "      }",
        "    ]",
        "  }",
        "]</script>",
        "",
        "</div>",
        "",
        "<div id=\"btnStop\" data-tchmi-type=\"" + Button + "\" data-tchmi-height=\"40\" data-tchmi-height-unit=\"px\" data-tchmi-left=\"140\" data-tchmi-left-unit=\"px\" data-tchmi-text=\"Stop\" data-tchmi-top=\"10\" data-tchmi-top-unit=\"px\" data-tchmi-width=\"120\" data-tchmi-width-unit=\"px\" data-tchmi-partner=\"%ctrl%btnStart%/ctrl%\">",
        "",
        "</div>",
        "",
        "</div>",
        "");

    private readonly CatalogFixture _fixture = new();
    private readonly HmiControlCatalog _catalog;

    public HmiPageEditorTests()
    {
        _catalog = HmiControlCatalog.Load(_fixture.ProjectDirectory);
    }

    public void Dispose() => _fixture.Dispose();

    private HmiPageEditContext Context(bool strict = true, HmiIdStyle style = HmiIdStyle.Generated, ISet<string>? otherIds = null,
        Dictionary<string, string>? otherPages = null) => new()
    {
        Describe = t => _catalog.Describe(t),
        EnumValues = r => _catalog.ResolveType(r).EnumValues,
        StrictAttributes = strict,
        IdStyle = style,
        OtherIds = new HashSet<string>(otherIds ?? new HashSet<string>(), StringComparer.OrdinalIgnoreCase),
        OtherPages = otherPages ?? [],
    };

    private HmiPageEditResult Apply(string json, HmiPageEditContext? context = null, string? text = null)
    {
        using var document = JsonDocument.Parse(json);
        var ops = document.RootElement.EnumerateArray().Select(e => e.Clone()).ToList();
        return new HmiPageEditor(context ?? Context()).Apply(text ?? Page, ops);
    }

    private static string Replace(string text, string from, string to)
    {
        Assert.Equal(1, CountOf(text, from));
        return text.Replace(from, to, StringComparison.Ordinal);
    }

    private static int CountOf(string text, string part)
    {
        var count = 0;
        for (var i = text.IndexOf(part, StringComparison.Ordinal); i >= 0; i = text.IndexOf(part, i + part.Length, StringComparison.Ordinal))
            count++;
        return count;
    }

    [Fact]
    public void Fixture_type_is_in_the_catalog()
    {
        Assert.NotNull(_catalog.Describe(Button));
        Assert.Equal(Page, HmiMarkupDocument.Parse(Page).Serialize());
    }

    [Fact]
    public void Set_existing_inline_value_changes_only_that_value()
    {
        var result = Apply("""[{"op":"set","id":"btnStart","attributes":{"Text":"Run"}}]""");
        Assert.Equal(Replace(Page, "data-tchmi-text=\"Start\"", "data-tchmi-text=\"Run\""), result.Text);
        Assert.Equal(2, HmiUnifiedDiff.ChangedLines(HmiUnifiedDiff.Create(Page, result.Text, "p")));
    }

    [Fact]
    public void Set_accepts_kebab_and_full_attribute_names_and_escapes_quotes()
    {
        var a = Apply("""[{"op":"set","id":"btnStart","attributes":{"text":"Say \"hi\" & go"}}]""").Text;
        var b = Apply("""[{"op":"set","id":"btnStart","attributes":{"data-tchmi-text":"Say \"hi\" & go"}}]""").Text;
        Assert.Equal(a, b);
        Assert.Contains("data-tchmi-text=\"Say &quot;hi&quot; &amp; go\"", a);
        Assert.Equal("Say \"hi\" & go", HmiMarkupDocument.Parse(a).FindById("btnStart")!.GetValue("Text"));
    }

    [Fact]
    public void Set_new_inline_attribute_is_appended_to_the_start_tag()
    {
        var result = Apply("""[{"op":"set","id":"btnStop","attributes":{"TextHorizontalAlignment":"Center"}}]""");
        Assert.Equal(Replace(Page, "data-tchmi-partner=\"%ctrl%btnStart%/ctrl%\">", "data-tchmi-partner=\"%ctrl%btnStart%/ctrl%\" data-tchmi-text-horizontal-alignment=\"Center\">"), result.Text);
    }

    [Fact]
    public void Set_script_block_value_rewrites_only_its_json()
    {
        var result = Apply("""[{"op":"set","id":"btnStart","attributes":{"BackgroundColor":{"color":"rgba(0, 128, 0, 1)"}}}]""");
        Assert.Equal(Replace(Page, "\"color\": \"rgba(55, 55, 55, 1)\"", "\"color\": \"rgba(0, 128, 0, 1)\""), result.Text);
    }

    [Fact]
    public void Set_object_on_control_without_block_adds_a_script_block_after_the_start_tag()
    {
        var result = Apply("""[{"op":"set","id":"btnStop","attributes":{"BackgroundColor":{"color":"red"}}}]""");
        var expected = Replace(Page, "data-tchmi-partner=\"%ctrl%btnStart%/ctrl%\">\r\n",
            "data-tchmi-partner=\"%ctrl%btnStart%/ctrl%\">\r\n<script data-tchmi-target-attribute=\"data-tchmi-background-color\" type=\"application/json\">\r\n{\r\n  \"color\": \"red\"\r\n}\r\n</script>\r\n");
        Assert.Equal(expected, result.Text);
    }

    [Fact]
    public void Set_null_removes_an_attribute_and_a_script_block()
    {
        var result = Apply("""[{"op":"set","id":"btnStart","attributes":{"Text":null,"BackgroundColor":null}}]""");
        var expected = Replace(Page, " data-tchmi-text=\"Start\"", "");
        expected = Replace(expected, "\r\n<script data-tchmi-target-attribute=\"data-tchmi-background-color\" type=\"application/json\">\r\n{\r\n  \"color\": \"rgba(55, 55, 55, 1)\"\r\n}\r\n</script>", "");
        Assert.Equal(expected, result.Text);
    }

    [Fact]
    public void Move_and_resize_change_only_the_geometry_values()
    {
        var result = Apply("""[{"op":"move","id":"btnStop","left":300,"top":"20px"},{"op":"resize","id":"btnStop","width":"50%","height":44}]""");
        var line = Page.Split("\r\n").Single(l => l.StartsWith("<div id=\"btnStop\"", StringComparison.Ordinal));
        var changed = line.Replace("data-tchmi-height=\"40\"", "data-tchmi-height=\"44\"", StringComparison.Ordinal)
            .Replace("data-tchmi-left=\"140\"", "data-tchmi-left=\"300\"", StringComparison.Ordinal)
            .Replace("data-tchmi-top=\"10\"", "data-tchmi-top=\"20\"", StringComparison.Ordinal)
            .Replace("data-tchmi-width=\"120\" data-tchmi-width-unit=\"px\"", "data-tchmi-width=\"50\" data-tchmi-width-unit=\"%\"", StringComparison.Ordinal);
        var expected = Replace(Page, line, changed);
        Assert.Equal(expected, result.Text);
        Assert.Equal(2, HmiUnifiedDiff.ChangedLines(HmiUnifiedDiff.Create(Page, result.Text, "p")));
    }

    [Fact]
    public void Add_appends_a_designer_formatted_control_after_the_last_child()
    {
        var result = Apply("""[{"op":"add","type":"TcHmiButton","id":"btnReset","left":10,"top":60,"width":120,"height":40,"attributes":{"Text":"Reset","BackgroundColor":{"color":"rgba(200, 0, 0, 1)"}}}]""");
        var control = string.Join("\r\n",
            "<div id=\"btnReset\" data-tchmi-type=\"" + Button + "\" data-tchmi-height=\"40\" data-tchmi-height-unit=\"px\" data-tchmi-left=\"10\" data-tchmi-left-unit=\"px\" data-tchmi-text=\"Reset\" data-tchmi-top=\"60\" data-tchmi-top-unit=\"px\" data-tchmi-width=\"120\" data-tchmi-width-unit=\"px\">",
            "<script data-tchmi-target-attribute=\"data-tchmi-background-color\" type=\"application/json\">",
            "{",
            "  \"color\": \"rgba(200, 0, 0, 1)\"",
            "}",
            "</script>",
            "",
            "</div>");
        var anchor = "data-tchmi-partner=\"%ctrl%btnStart%/ctrl%\">\r\n\r\n</div>";
        Assert.Equal(Replace(Page, anchor, anchor + "\r\n\r\n" + control), result.Text);
        var diff = HmiUnifiedDiff.Create(Page, result.Text, "p");
        Assert.DoesNotContain("\n-", diff.Replace("\n---", "", StringComparison.Ordinal));
        Assert.Contains("add TcHmiButton 'btnReset' to 'Motors'", result.Changes);
    }

    [Fact]
    public void Add_before_a_sibling_and_into_an_empty_parent()
    {
        var before = Apply("""[{"op":"add","type":"TcHmiButton","id":"btnFirst","before":"btnStart"}]""").Text;
        var doc = HmiMarkupDocument.Parse(before);
        Assert.Equal(["btnFirst", "btnStart", "btnStop"], doc.Root.Children.Select(c => c.Id!).ToArray());
        Assert.Contains("data-tchmi-width-unit=\"px\">\r\n\r\n</div>\r\n\r\n<div id=\"btnStart\"", before);

        var empty = "<div id=\"Empty\" data-tchmi-type=\"TcHmi.Controls.System.TcHmiContent\">\r\n\r\n</div>";
        var added = Apply("""[{"op":"add","type":"TcHmiButton","id":"b1"}]""", text: empty).Text;
        Assert.StartsWith("<div id=\"Empty\" data-tchmi-type=\"TcHmi.Controls.System.TcHmiContent\">\r\n\r\n<div id=\"b1\"", added);
        Assert.EndsWith("\r\n\r\n</div>\r\n\r\n</div>", added);
    }

    [Fact]
    public void Add_generates_ids_in_the_project_style()
    {
        var generated = Apply("""[{"op":"add","type":"TcHmiButton"},{"op":"add","type":"TcHmiButton"}]""",
            Context(otherIds: new HashSet<string> { "TcHmi_Controls_Beckhoff_TcHmiButton_7" }));
        var ids = HmiMarkupDocument.Parse(generated.Text).Controls.Select(c => c.Id).ToList();
        Assert.Contains("TcHmi_Controls_Beckhoff_TcHmiButton_8", ids);
        Assert.Contains("TcHmi_Controls_Beckhoff_TcHmiButton_9", ids);

        var named = Apply("""[{"op":"add","type":"TcHmiButton"}]""", Context(style: HmiIdStyle.Short));
        Assert.Contains("id=\"TcHmiButton_1\"", named.Text);
    }

    [Fact]
    public void Add_refuses_an_id_used_on_this_or_another_page()
    {
        Assert.Contains("already used on this page", Assert.Throws<HmiEditException>(() => Apply("""[{"op":"add","type":"TcHmiButton","id":"btnStop"}]""")).Message);
        Assert.Contains("another page", Assert.Throws<HmiEditException>(() => Apply("""[{"op":"add","type":"TcHmiButton","id":"lamp1"}]""",
            Context(otherIds: new HashSet<string> { "lamp1" }))).Message);
    }

    [Fact]
    public void Remove_deletes_the_element_and_its_separator_and_warns_about_references()
    {
        var result = Apply("""[{"op":"remove","id":"btnStart"}]""");
        var start = Page.IndexOf("\r\n\r\n<div id=\"btnStart\"", StringComparison.Ordinal);
        var end = Page.IndexOf("<div id=\"btnStop\"", StringComparison.Ordinal) - 4;
        Assert.Equal(Page[..start] + Page[end..], result.Text);
        Assert.Contains(result.Warnings, w => w.Contains("still references it", StringComparison.Ordinal));
    }

    [Fact]
    public void Rename_updates_the_id_and_every_reference_on_the_page()
    {
        var result = Apply("""[{"op":"rename","id":"btnStart","newId":"btnRun"}]""",
            Context(otherPages: new() { ["Pages/Other.content"] = "<div data-tchmi-x=\"%ctrl%btnStart::Text%/ctrl%\"></div>" }));
        var expected = Replace(Page, "id=\"btnStart\"", "id=\"btnRun\"");
        expected = Replace(expected, "\"event\": \"btnStart.onPressed\"", "\"event\": \"btnRun.onPressed\"");
        expected = Replace(expected, "%ctrl%btnStart%/ctrl%", "%ctrl%btnRun%/ctrl%");
        Assert.Equal(expected, result.Text);
        Assert.Contains(result.Warnings, w => w.Contains("Pages/Other.content", StringComparison.Ordinal));
    }

    [Fact]
    public void Duplicate_inserts_a_copy_with_a_new_id_after_the_source()
    {
        var result = Apply("""[{"op":"duplicate","id":"btnStop","top":60}]""");
        var stopStart = Page.IndexOf("<div id=\"btnStop\"", StringComparison.Ordinal);
        var stopEnd = Page.IndexOf("</div>", stopStart, StringComparison.Ordinal) + "</div>".Length;
        var copy = Page[stopStart..stopEnd].Replace("id=\"btnStop\"", "id=\"btnStop_1\"", StringComparison.Ordinal)
            .Replace("data-tchmi-top=\"10\"", "data-tchmi-top=\"60\"", StringComparison.Ordinal);
        Assert.Equal(Page[..stopEnd] + "\r\n\r\n" + copy + Page[stopEnd..], result.Text);
    }

    [Fact]
    public void Set_trigger_adds_an_event_without_touching_the_existing_one()
    {
        var result = Apply("""
            [{"op":"set_trigger","id":"btnStart","event":"onReleased","actions":[{"objectType":"WriteToSymbol","active":true,"symbolExpression":"%s%PLC1.MAIN.bStart%/s%","value":{"objectType":"StaticValue","valueType":"tchmi:general#/definitions/BOOL","value":false},"asyncWait":true}]}]
            """);
        var diff = HmiUnifiedDiff.Create(Page, result.Text, "p");
        // The old event block is untouched: at most its closing "}" is re-cut by the line diff (it gains a comma).
        var removed = diff.Split('\n').Where(l => l.StartsWith('-') && !l.StartsWith("---", StringComparison.Ordinal)).ToList();
        Assert.True(removed.All(l => l == "-  }") && removed.Count <= 1, diff);
        var eventStart = Page.IndexOf("  {\r\n    \"event\": \"btnStart.onPressed\"", StringComparison.Ordinal);
        var eventEnd = Page.IndexOf("    ]\r\n  }", eventStart, StringComparison.Ordinal);
        Assert.Contains(Page[eventStart..eventEnd], result.Text);
        Assert.Contains("\"event\": \"%ctx%owner::Id|EventRegistrationMode=Resolve%/ctx%.onReleased\"", result.Text);
        var triggers = HmiTriggers.Parse(HmiMarkupDocument.Parse(result.Text).FindById("btnStart")!.GetValue("trigger")!);
        Assert.Equal(["btnStart.onPressed", "%ctx%owner::Id|EventRegistrationMode=Resolve%/ctx%.onReleased"], triggers.Events.Select(e => e.Event).ToArray());
    }

    [Fact]
    public void Set_trigger_null_removes_the_event_and_the_empty_block()
    {
        var result = Apply("""[{"op":"set_trigger","id":"btnStart","event":"btnStart.onPressed","actions":null}]""");
        var start = Page.IndexOf("\r\n<script data-tchmi-target-attribute=\"data-tchmi-trigger\"", StringComparison.Ordinal);
        var end = Page.IndexOf("]</script>", StringComparison.Ordinal) + "]</script>".Length;
        Assert.Equal(Page[..start] + Page[end..], result.Text);
    }

    [Fact]
    public void Set_trigger_on_a_control_without_triggers_adds_the_block_in_designer_format()
    {
        var result = Apply("""[{"op":"set_trigger","id":"btnStop","event":"onPressed","actions":[{"objectType":"Comment","active":true,"comment":"x"}]}]""");
        Assert.Contains("data-tchmi-partner=\"%ctrl%btnStart%/ctrl%\">\r\n<script data-tchmi-target-attribute=\"data-tchmi-trigger\" type=\"application/json\">[\r\n  {\r\n    \"event\": \"%ctx%owner::Id|EventRegistrationMode=Resolve%/ctx%.onPressed\",", result.Text);
        Assert.Contains("]</script>\r\n\r\n</div>", result.Text);
    }

    [Fact]
    public void Replace_markup_swaps_exactly_one_element()
    {
        var markup = "<div id=\"btnStop\" data-tchmi-type=\"" + Button + "\" data-tchmi-text=\"Halt\">\n\n</div>";
        var result = Apply(JsonSerializer.Serialize(new[] { new { op = "replace_markup", id = "btnStop", markup } }));
        var stopStart = Page.IndexOf("<div id=\"btnStop\"", StringComparison.Ordinal);
        var stopEnd = Page.IndexOf("</div>", stopStart, StringComparison.Ordinal) + "</div>".Length;
        Assert.Equal(Page[..stopStart] + markup.Replace("\n", "\r\n", StringComparison.Ordinal) + Page[stopEnd..], result.Text);

        Assert.Throws<HmiEditException>(() => Apply(JsonSerializer.Serialize(new[] { new { op = "replace_markup", id = "btnStop", markup = markup + "<div></div>" } })));
        Assert.Throws<HmiEditException>(() => Apply(JsonSerializer.Serialize(new[] { new { op = "replace_markup", id = "btnStop", markup = markup.Replace("btnStop", "btnStart", StringComparison.Ordinal) } })));
    }

    [Fact]
    public void Move_to_another_parent_and_refuse_a_move_into_itself()
    {
        var withBox = Apply("""[{"op":"add","type":"TcHmiButton","id":"box"}]""").Text;
        var moved = Apply("""[{"op":"move","id":"btnStop","parent":"box"}]""", text: withBox).Text;
        var doc = HmiMarkupDocument.Parse(moved);
        Assert.Equal("box", doc.FindById("btnStop")!.Parent!.Id);
        Assert.Equal(["btnStart", "box"], doc.Root.Children.Select(c => c.Id!).ToArray());
        Assert.Contains("into itself", Assert.Throws<HmiEditException>(() => Apply("""[{"op":"move","id":"box","parent":"btnStop"}]""", text: moved)).Message);
    }

    [Fact]
    public void Batch_is_all_or_nothing_and_names_the_failing_operation()
    {
        var ex = Assert.Throws<HmiEditException>(() => Apply("""[{"op":"set","id":"btnStart","attributes":{"Text":"Run"}},{"op":"set","id":"nope","attributes":{"Text":"x"}}]"""));
        Assert.StartsWith("ops[1] (set): no control 'nope'", ex.Message);
    }

    [Fact]
    public void Values_are_checked_against_the_catalog()
    {
        Assert.Contains("did you mean", Assert.Throws<HmiEditException>(() => Apply("""[{"op":"set","id":"btnStart","attributes":{"Txt":"x"}}]""")).Message);
        Assert.Contains("single binding", Assert.Throws<HmiEditException>(() => Apply("""[{"op":"set","id":"btnStart","attributes":{"StateSymbol":"PLC1.MAIN.bRun"}}]""")).Message);
        Assert.Contains("boolean", Assert.Throws<HmiEditException>(() => Apply("""[{"op":"add","type":"TcHmiControl","id":"c1","attributes":{"BaseOnly":"maybe"}}]""")).Message);

        // A binding fits any bindable attribute; booleans are written the way the designer writes them.
        var ok = Apply("""[{"op":"set","id":"btnStart","attributes":{"StateSymbol":"%s%PLC1.MAIN.bRun%/s%"}},{"op":"add","type":"TcHmiControl","id":"c1","attributes":{"BaseOnly":true}}]""").Text;
        Assert.Contains("data-tchmi-state-symbol=\"%s%PLC1.MAIN.bRun%/s%\"", ok);
        Assert.Contains("data-tchmi-base-only=\"True\"", ok);

        // With validate='warn' an unknown attribute is written and reported.
        var warned = Apply("""[{"op":"set","id":"btnStart","attributes":{"data-tchmi-custom":"1"}}]""", Context(strict: false));
        Assert.Contains("data-tchmi-custom=\"1\"", warned.Text);
        Assert.NotEmpty(warned.Warnings);
    }

    [Fact]
    public void Add_usercontrol_is_a_named_hook_for_the_next_phase()
    {
        var ex = Assert.Throws<HmiEditException>(() => Apply("""[{"op":"add_usercontrol","userControl":"Controls/Motor.usercontrol"}]"""));
        Assert.Contains("add_usercontrol", ex.Message);
    }

    [Fact]
    public void Lf_pages_get_lf_edits()
    {
        var lf = Page.Replace("\r\n", "\n", StringComparison.Ordinal);
        var result = Apply("""[{"op":"add","type":"TcHmiButton","id":"b2"},{"op":"set","id":"btnStop","attributes":{"BackgroundColor":{"color":"red"}}}]""", text: lf);
        Assert.DoesNotContain("\r", result.Text);
    }

    /// <summary>TE2000's item templates write one attribute per line and an empty element.</summary>
    private const string Template =
        "<div\r\n  id=\"Pumps\"\r\n  data-tchmi-type=\"TcHmi.Controls.System.TcHmiContent\"\r\n  data-tchmi-top=\"0\"\r\n  data-tchmi-left=\"0\"\r\n  data-tchmi-width=\"800\"\r\n  data-tchmi-height=\"640\"\r\n></div>\r\n";

    [Fact]
    public void New_attributes_follow_a_one_per_line_start_tag_and_children_go_into_an_empty_element()
    {
        var context = new HmiPageEditContext { CatalogUnavailable = true, StrictAttributes = false };
        using var ops = JsonDocument.Parse("""
            [{"op":"set","id":"Pumps","attributes":{"data-tchmi-height":600,"data-tchmi-creator-viewport-width":1024}},
             {"op":"add","type":"TcHmi.Controls.Beckhoff.TcHmiButton","id":"b1","left":0,"top":0,"width":100,"height":40}]
            """);
        var result = new HmiPageEditor(context).Apply(Template, [.. ops.RootElement.EnumerateArray()]);
        Assert.StartsWith(
            "<div\r\n  id=\"Pumps\"\r\n  data-tchmi-type=\"TcHmi.Controls.System.TcHmiContent\"\r\n  data-tchmi-top=\"0\"\r\n  data-tchmi-left=\"0\"\r\n  data-tchmi-width=\"800\"\r\n" +
            "  data-tchmi-height=\"600\"\r\n  data-tchmi-creator-viewport-width=\"1024\"\r\n>\r\n\r\n<div id=\"b1\"", result.Text);
        Assert.EndsWith("data-tchmi-width-unit=\"px\">\r\n\r\n</div>\r\n\r\n</div>\r\n", result.Text);
    }

    [Fact]
    public void Copy_children_gives_every_copied_control_a_new_id_and_rewires_their_references()
    {
        var result = new HmiPageEditor(Context(otherIds: new HashSet<string> { "btnStart", "btnStop" })).CopyChildren(Template, Page, "Pages/Motors.content");
        var doc = HmiMarkupDocument.Parse(result.Text);
        Assert.Equal(["btnStart_1", "btnStop_1"], doc.Root.Children.Select(c => c.Id!).ToArray());
        Assert.Equal("%ctrl%btnStart_1%/ctrl%", doc.FindById("btnStop_1")!.GetValue("partner"));
        Assert.Contains("\"event\": \"btnStart_1.onPressed\"", result.Text);
        Assert.StartsWith(Template[..Template.IndexOf("></div>", StringComparison.Ordinal)], result.Text);
    }
}
