using System.Xml.Linq;
using TwinCatMcp.Source;
using Xunit;
using static TwinCatMcp.Source.Tests.NwlFixtures;

namespace TwinCatMcp.Source.Tests;

/// <summary>The parsed body model: detection, canonical form, semantic fingerprint, strict comparison, type catalog, minify.</summary>
public sealed class GraphicalBodyModelTests
{
    private static string TwoNetworks() => Nwl(
        Network(Assign("bOut", Box("AND", Operand("bA") + Operand("bB"), [0, 1], id: "4L")), title: "first"),
        Network(Assign("bLamp", Operand("bC")), title: "second"));

    private static string WithTypeList(string nwl, params (string Name, string Guid)[] types)
        => nwl.Replace("</XmlArchive>", "<TypeList>" + string.Concat(types.Select(t => $"<Type n=\"{t.Name}\">{t.Guid}</Type>")) + "</TypeList></XmlArchive>");

    // ---- detection ----

    [Fact]
    public void Language_and_root_come_from_the_parsed_tree()
    {
        var ld = TwoNetworks().Replace("\"Fbd\"", "\"Ld\"");
        Assert.Equal("LD", GraphicalBody.Parse(ld).Language);
        Assert.Equal("FBD", GraphicalBody.Parse(TwoNetworks()).Language);
        Assert.Equal("NWL", GraphicalBody.Parse(TwoNetworks()).RootTag);
    }

    [Fact]
    public void Single_quoted_ld_body_is_detected_as_ld()
    {
        var body = "<?xml version='1.0' encoding='utf-8'?>\r\n<!-- exported -->\r\n<NWL><XmlArchive><Data><o xml:space='preserve' t='NWLImplementationObject'>" +
                   "<v n='DefaultViewMode'>\"Ld\"</v></o></Data></XmlArchive></NWL>";

        Assert.Equal("NWL", GraphicalCodeRenderer.RootTag(body));
        Assert.Equal("LD", GraphicalCodeRenderer.LanguageOf(body));
    }

    [Fact]
    public void Not_xml_and_wrong_root_are_distinct_errors()
    {
        Assert.Equal(GraphicalBodyError.NotXml, Assert.Throws<GraphicalBodyException>(() => GraphicalBody.Parse("x := 1;")).Error);
        Assert.Equal(GraphicalBodyError.NotXml, Assert.Throws<GraphicalBodyException>(() => GraphicalBody.Parse("<NWL><XmlArchive>")).Error);
        Assert.Equal(GraphicalBodyError.WrongRoot, Assert.Throws<GraphicalBodyException>(() => GraphicalBody.Parse("<Data><o /></Data>")).Error);
        Assert.Equal(GraphicalBodyError.WrongRoot, Assert.Throws<GraphicalBodyException>(() => GraphicalBody.Parse(TwoNetworks(), expectedRoot: "CFC")).Error);
    }

    [Fact]
    public void Lower_case_root_is_refused()
    {
        var lower = TwoNetworks().Replace("<NWL>", "<nwl>").Replace("</NWL>", "</nwl>");

        var ex = Assert.Throws<GraphicalBodyException>(() => GraphicalBody.Parse(lower));
        Assert.Equal(GraphicalBodyError.WrongRoot, ex.Error);
        Assert.Contains("<NWL>", ex.Message);
        Assert.Equal("nwl", GraphicalCodeRenderer.RootTag(lower));    // reported as written, so it does not match "NWL"
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("IF a < b THEN x := 1; END_IF", null)]
    [InlineData("﻿  <CFC><XmlArchive/></CFC>", "CFC")]
    [InlineData("<NWL><XmlArchive>", "NWL")]                  // not well-formed further on: still named
    [InlineData("<?xml version=\"1.0\"?><SFC/>", "SFC")]
    public void Root_tag_is_read_with_an_xml_reader(string? text, string? expected)
        => Assert.Equal(expected, GraphicalBody.RootTagOf(text));

    // ---- canonical form ----

    [Fact]
    public void Canonical_form_ignores_field_order_list_typing_indentation_and_crlf()
    {
        var body = TwoNetworks();
        // The same model with: another field order in a network, items typed by t instead of the list's cet,
        // indentation with CRLF, a CRLF in a value, attributes in another order, and the TypeList reordered.
        var other = body
            .Replace("""<v n="Comment">""</v><v n="Title">"first"</v>""", """<v n="Title">"first"</v><v n="Comment">""</v>""")
            .Replace("""<l2 n="InputFlags" cet="Flags"><o><v n="Flags">0</v></o><o><v n="Flags">1</v></o></l2>""",
                     """<l2 n="InputFlags"><o t="Flags"><v n="Flags">0</v></o><o t="Flags"><v n="Flags">1</v></o></l2>""")
            .Replace("""<o xml:space="preserve" t="NWLImplementationObject">""", """<o t="NWLImplementationObject" xml:space="preserve">""");
        var withComment = body.Replace("""<v n="Comment">""</v><v n="Title">"second"</v>""", """<v n="Comment">"a&#xD;&#xA;b"</v><v n="Title">"second"</v>""");
        var withCommentLf = other.Replace("""<v n="Comment">""</v><v n="Title">"second"</v>""", "<v n=\"Comment\">\"a\nb\"</v><v n=\"Title\">\"second\"</v>");

        var a = WithTypeList(withComment, ("Boolean", "System.Boolean"), ("Network", "{d9a99d73-b633-47db-b876-a752acb25871}"));
        var b = Indent(WithTypeList(withCommentLf, ("Network", "{d9a99d73-b633-47db-b876-a752acb25871}"), ("Boolean", "System.Boolean")));

        Assert.Equal(GraphicalXml.Canonical(a), GraphicalXml.Canonical(b));
        Assert.True(GraphicalXml.SameModel(a, b));
        Assert.NotEmpty(GraphicalBody.StrictDifferences(a, b));       // but the strict comparison sees each change
    }

    [Fact]
    public void Canonical_form_keeps_list_order_and_values()
    {
        var body = TwoNetworks();
        var swapped = Nwl(
            Network(Assign("bLamp", Operand("bC")), title: "second"),
            Network(Assign("bOut", Box("AND", Operand("bA") + Operand("bB"), [0, 1], id: "4L")), title: "first"));

        Assert.False(GraphicalXml.SameModel(body, swapped));
        Assert.False(GraphicalXml.SameModel(body, body.Replace("\"bC\"", "\"bD\"")));
        Assert.False(GraphicalXml.SameModel(body, body.Replace("<v n=\"Flags\">1</v>", "<v n=\"Flags\">0</v>")));
        Assert.False(GraphicalXml.SameModel("<NWL><a><v></v></a></NWL>", "<NWL><a><v> </v></a></NWL>"));
    }

    [Fact]
    public void Whitespace_text_is_layout_only_beside_child_elements()
    {
        // A whitespace-only pin name has no element children: it is a value and stays.
        var body = """<NWL><o><l2 n="Names"><v>   </v><v></v></l2></o></NWL>""";
        Assert.Contains("<v>   </v>", GraphicalXml.Canonical(body));
        Assert.Equal(GraphicalXml.Canonical(body), GraphicalXml.Canonical(Indent(body)));
    }

    // ---- semantic fingerprint ----

    [Fact]
    public void Fingerprint_ignores_ids_and_layout_but_not_logic()
    {
        var body = GraphicalBody.Parse(TwoNetworks());
        var renumbered = GraphicalBody.Parse(TwoNetworks().Replace("<v n=\"Id\">4L</v>", "<v n=\"Id\">77L</v>"));
        var moved = GraphicalBody.Parse(TwoNetworks().Replace("""<v n="OutCommented">false</v>""", """<v n="OutCommented">false</v><v n="Bounds">"1, 2, 3, 4"</v>"""));
        var changed = GraphicalBody.Parse(TwoNetworks().Replace("\"bA\"", "\"bZ\""));

        Assert.Equal(body.SemanticFingerprint(), renumbered.SemanticFingerprint());
        Assert.NotEqual(body.Canonical(), renumbered.Canonical());   // the canonical form keeps Ids
        Assert.Equal(body.SemanticFingerprint(), moved.SemanticFingerprint());
        Assert.NotEqual(body.SemanticFingerprint(), changed.SemanticFingerprint());
    }

    [Fact]
    public void Fingerprint_keeps_which_pins_are_connected()
    {
        static string Cfc(string connections) =>
            "<CFC><XmlArchive><Data><o xml:space=\"preserve\" t=\"CFCImplementationObject\"><o n=\"Items\" t=\"CFCItemList\"><l2 n=\"InnerList\">" +
            "<o t=\"CFCInputElement\"><o n=\"Output\" t=\"CFCOutputPin\"><v n=\"Id\">2L</v></o><v n=\"Bounds\">\"0, 0, 10, 10\"</v><v n=\"Id\">1L</v></o>" +
            "<o t=\"CFCInputElement\"><o n=\"Output\" t=\"CFCOutputPin\"><v n=\"Id\">4L</v></o><v n=\"Bounds\">\"0, 20, 10, 10\"</v><v n=\"Id\">3L</v></o>" +
            "<o t=\"CFCOutputElement\"><o n=\"Input\" t=\"CFCInputPin\"><v n=\"Id\">6L</v></o><v n=\"Id\">5L</v></o>" +
            connections + "</l2></o></o></Data></XmlArchive></CFC>";
        var first = GraphicalBody.Parse(Cfc("<o t=\"CFCConnection\"><v n=\"SourcePinId\">2L</v><v n=\"DestPinId\">6L</v></o>"));
        var second = GraphicalBody.Parse(Cfc("<o t=\"CFCConnection\"><v n=\"SourcePinId\">4L</v><v n=\"DestPinId\">6L</v></o>"));
        var movedFirst = GraphicalBody.Parse(Cfc("<o t=\"CFCConnection\"><v n=\"SourcePinId\">2L</v><v n=\"DestPinId\">6L</v></o>").Replace("\"0, 20, 10, 10\"", "\"40, 80, 10, 10\""));

        Assert.Equal("CFC", first.Language);
        Assert.NotEqual(first.SemanticFingerprint(), second.SemanticFingerprint());
        Assert.Equal(first.SemanticFingerprint(), movedFirst.SemanticFingerprint());
    }

    // ---- strict comparison ----

    [Fact]
    public void Strict_comparison_reports_field_order_typing_ids_and_raw_values_with_a_path()
    {
        var body = TwoNetworks();
        Assert.Empty(GraphicalBody.StrictDifferences(body, Indent(body)));

        var reordered = body.Replace("""<v n="Comment">""</v><v n="Title">"first"</v>""", """<v n="Title">"first"</v><v n="Comment">""</v>""");
        Assert.Contains(GraphicalBody.StrictDifferences(body, reordered), d => d.Contains("l2[NetworkList]/o[#1]/v[Comment]") && d.Contains("attributes differ"));

        var renumbered = body.Replace("<v n=\"Id\">4L</v>", "<v n=\"Id\">5L</v>");
        var difference = Assert.Single(GraphicalBody.StrictDifferences(body, renumbered));
        Assert.Contains("v[Id]: value '4L' against '5L'", difference);

        var crlf = body.Replace("""<v n="Title">"first"</v>""", """<v n="Title">"a&#xD;&#xA;b"</v>""");
        var lf = body.Replace("""<v n="Title">"first"</v>""", "<v n=\"Title\">\"a\nb\"</v>");
        Assert.True(GraphicalXml.SameModel(crlf, lf));
        Assert.Contains("\\r\\n", Assert.Single(GraphicalBody.StrictDifferences(crlf, lf)));

        var typed = body.Replace("""<l2 n="InputFlags" cet="Flags"><o>""", """<l2 n="InputFlags"><o t="Flags">""");
        Assert.Contains(GraphicalBody.StrictDifferences(body, typed), d => d.Contains("attributes differ"));
    }

    // ---- type catalog ----

    [Fact]
    public void Type_list_is_checked_against_the_catalog()
    {
        Assert.True(ArchiveTypeCatalog.TryGetGuid("BoxTreeBox", out var guid));
        Assert.Equal("{acfc6f68-8e3a-4af5-bf81-3dd512095a46}", guid);

        var good = GraphicalBody.Parse(WithTypeList(TwoNetworks(), ("Boolean", "System.Boolean"), ("Network", "{d9a99d73-b633-47db-b876-a752acb25871}")));
        Assert.Empty(good.TypeListIssues());

        var bad = GraphicalBody.Parse(WithTypeList(TwoNetworks(), ("Network", "{00000000-0000-0000-0000-000000000000}"), ("BoxTreeMystery", "{11111111-1111-1111-1111-111111111111}")));
        var issues = bad.TypeListIssues();
        Assert.Equal(2, issues.Count);
        Assert.Contains(issues, i => i.Contains("Network") && i.Contains("{d9a99d73-b633-47db-b876-a752acb25871}"));
        Assert.Contains(issues, i => i.Contains("BoxTreeMystery") && i.Contains("not in the type catalog"));
    }

    /// <summary>The CFC types found in the installed assemblies and proven in XAE (docs/GRAPHICAL_PROBES.md, section 11).</summary>
    [Theory]
    [InlineData("CFCComposerElement", "{a4751422-6e5b-4ae2-a4e0-8fff1adc15a8}")]
    [InlineData("CFCSelectorElement", "{f7f87748-4e00-446f-a611-911d09ba7bcc}")]
    [InlineData("CFCSourceConnectionMark", "{cfa51168-a508-4d4f-a62d-d65bd44a895b}")]
    [InlineData("CFCSinkConnectionMark", "{9e94943e-4951-4da7-a4e2-1f1bb71a6228}")]
    [InlineData("CFCInOutPin", "{1570565e-4cd5-490e-9211-f9985790d5db}")]
    public void Catalog_has_the_cfc_composer_selector_and_connection_marks(string name, string guid)
    {
        Assert.True(ArchiveTypeCatalog.TryGetGuid(name, out var found));
        Assert.Equal(guid, found);
        Assert.Empty(ArchiveTypeCatalog.Check([new(name, guid.ToUpperInvariant())]));
    }

    [Fact]
    public void Catalog_has_one_guid_per_name_and_no_guid_twice()
    {
        var guids = ArchiveTypeCatalog.Names.Select(n => ArchiveTypeCatalog.TryGetGuid(n, out var g) ? g : "").ToList();
        Assert.Equal(guids.Count, guids.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    // ---- minify ----

    public static TheoryData<string> MinifyBodies() => new()
    {
        Indent(TwoNetworks()),
        "<NWL>\r\n  <a>\r\n    <v>   </v>\r\n    <v></v>\r\n    <v>\r\n      </v>\r\n  </a>\r\n</NWL>",
        "<NWL>\n\t<a>\n\t\t<v n=\"Comment\">\"line one\r\n\tline two\"</v>\n\t\t<v n=\"Title\">\"a&#xD;b\"</v>\n\t</a>\n</NWL>",
        "<NWL><o xml:space=\"preserve\">\r\n  <l2 n=\"Names\">\r\n    <v>  </v>\r\n    <v>\"x\"</v>\r\n  </l2>\r\n</o></NWL>",
    };

    [Theory]
    [MemberData(nameof(MinifyBodies))]
    public void Minify_keeps_the_canonical_form_and_every_value_in_order(string body)
    {
        var minified = GraphicalXml.Minify(body);

        Assert.Equal(GraphicalXml.Canonical(body), GraphicalXml.Canonical(minified));
        Assert.Equal(GraphicalXml.Values(GraphicalXml.Parse(body)), GraphicalXml.Values(GraphicalXml.Parse(minified)));
        Assert.True(GraphicalXml.IsMinified(GraphicalXml.Parse(minified)));
    }

    [Fact]
    public void Minify_shrinks_an_indented_body_below_60_percent()
    {
        var indented = Indent(TwoNetworks());
        Assert.True(GraphicalXml.Minify(indented).Length < indented.Length * 0.6);
    }
}
