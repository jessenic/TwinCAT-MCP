using System.Text;
using TwinCatMcp.Hmi.Markup;

namespace TwinCatMcp.Hmi.Tests.Markup;

public class HmiMarkupDocumentTests
{
    public static TheoryData<string, string, bool> Variants()
    {
        var data = new TheoryData<string, string, bool>();
        foreach (var fixture in new[] { "Sample.view", "Syntax.content" })
        foreach (var newline in new[] { "\n", "\r\n" })
        foreach (var bom in new[] { false, true })
            data.Add(fixture, newline, bom);
        return data;
    }

    [Theory]
    [MemberData(nameof(Variants))]
    public void LoadAndSaveReproduceTheFileByteForByte(string fixture, string newline, bool bom)
    {
        var text = MarkupFixtures.Read(fixture).Replace("\n", newline);
        var bytes = new UTF8Encoding(bom).GetPreamble().Concat(Encoding.UTF8.GetBytes(text)).ToArray();
        var path = Path.Combine(Path.GetTempPath(), $"hmi-markup-{Guid.NewGuid():N}{Path.GetExtension(fixture)}");
        File.WriteAllBytes(path, bytes);
        try
        {
            var document = HmiMarkupDocument.Load(path);
            Assert.Equal(bom, document.HasBom);
            Assert.Equal(newline == "\r\n", document.UsesCrLf);
            Assert.Equal(text, document.Text);
            Assert.Equal(text, document.Serialize());
            Assert.Equal(bytes, document.ToBytes());
            AssertSegmentsCoverText(document);
            AssertSpansMatchValues(document);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ParseKeepsALeadingBomCharacterAsText()
    {
        var text = "﻿<div id=\"A\" data-tchmi-type=\"T\"></div>";
        var document = HmiMarkupDocument.Parse(text);
        Assert.Equal(text, document.Serialize());
        Assert.Equal("A", document.Root.Id);
    }

    [Fact]
    public void SampleHasTheControlTree()
    {
        var document = HmiMarkupDocument.Parse(MarkupFixtures.Read("Sample.view"), "Sample.view");

        Assert.Equal("Desktop", document.Root.Id);
        Assert.Equal("TcHmi.Controls.System.TcHmiView", document.Root.Type);
        Assert.Equal("TcHmiView", document.Root.ShortType);
        Assert.Equal(["Desktop", "MainGrid", "StartButton", "PageRegion", "SpeedHost"], document.Controls.Select(c => c.Id));
        Assert.Equal([0, 1, 2, 2, 2], document.Controls.Select(c => c.Depth));

        var grid = document.FindById("MainGrid")!;
        Assert.Same(document.Root, grid.Parent);
        Assert.Equal(["StartButton", "PageRegion", "SpeedHost"], grid.Children.Select(c => c.Id));
        Assert.Equal(3, grid.Line);

        var button = document.FindById("startbutton")!; // falls back to ignoring case
        Assert.Equal("StartButton", button.Id);
        Assert.Same(grid, button.Parent);
        Assert.Equal(19, button.Line);
        Assert.Null(document.FindById("Missing"));
        Assert.StartsWith("<div data-tchmi-grid-row-index=\"0\"", button.Span.Slice(document.Text));
        Assert.EndsWith("</div>", button.Span.Slice(document.Text));
        Assert.Equal("</div>", button.EndTagSpan!.Value.Slice(document.Text));
    }

    [Fact]
    public void AttributesIncludeScriptBlocksAfterInlineOnes()
    {
        var document = HmiMarkupDocument.Parse(MarkupFixtures.Read("Sample.view"));
        var button = document.FindById("StartButton")!;

        var names = button.Attributes.Select(a => a.Name).ToList();
        Assert.Equal("data-tchmi-grid-row-index", names[0]);
        Assert.Equal(["data-tchmi-background-color", "data-tchmi-trigger"], names[^2..]);
        Assert.All(button.Attributes.Take(names.Count - 2), a => Assert.False(a.IsScriptBlock));

        var trigger = button.GetAttribute("Trigger")!;
        Assert.True(trigger.IsScriptBlock);
        Assert.StartsWith("[\n  {\n    \"event\"", trigger.Value);
        Assert.EndsWith("]", trigger.Value);
        Assert.StartsWith("<script", trigger.Span.Slice(document.Text));
        Assert.EndsWith("</script>", trigger.Span.Slice(document.Text));
        Assert.Equal("data-tchmi-trigger", trigger.NameSpan.Slice(document.Text));

        var color = button.GetAttribute("BackgroundColor")!;
        Assert.Equal("\n{\n  \"color\": \"rgba(55, 55, 55, 1)\"\n}\n", color.Value); // everything between the tags
        Assert.Equal(20, color.Line);
    }

    [Theory]
    [InlineData("text")]
    [InlineData("Text")]
    [InlineData("data-tchmi-text")]
    [InlineData("DATA-TCHMI-TEXT")]
    public void GetAttributeAcceptsEverySpelling(string name)
    {
        var button = HmiMarkupDocument.Parse(MarkupFixtures.Read("Sample.view")).FindById("StartButton")!;
        Assert.Equal("Démarrer", button.GetValue(name));
    }

    [Theory]
    [InlineData("TextFontSize", "%pp%Size%/pp%")]
    [InlineData("text-font-size", "%pp%Size%/pp%")]
    [InlineData("textfontsize", "%pp%Size%/pp%")]
    [InlineData("ZIndex", "3")]
    [InlineData("Name", "M1-FC1")]
    public void GetAttributeFindsNamesWrittenWithoutDashes(string name, string expected)
    {
        // A user control host writes parameter "TextFontSize" as data-tchmi-textfontsize (lower case, no kebab).
        var host = HmiMarkupDocument.Parse(
            "<div id=\"Motor_39\" data-tchmi-type=\"TcHmi.Controls.System.TcHmiUserControlHost\" data-tchmi-zindex=\"3\" "
            + "data-tchmi-textfontsize=\"%pp%Size%/pp%\" data-tchmi-name=\"M1-FC1\"></div>").Root;
        Assert.Equal(expected, host.GetValue(name));
        Assert.Null(host.GetValue("TextFont"));
    }

    [Fact]
    public void LoadKeepsUtf16AndInvalidUtf8Bytes()
    {
        const string text = "<div id=\"É\" data-tchmi-type=\"T\" data-tchmi-text=\"Übersicht\"></div>\r\n";
        var invalidUtf8 = Encoding.Latin1.GetBytes(text); // "É" as a single 0xC9 byte
        foreach (var bytes in new[] { new UnicodeEncoding(false, true).GetPreamble().Concat(Encoding.Unicode.GetBytes(text)).ToArray(), invalidUtf8 })
        {
            var path = Path.Combine(Path.GetTempPath(), $"hmi-markup-{Guid.NewGuid():N} Übersicht.content");
            File.WriteAllBytes(path, bytes);
            try
            {
                var document = HmiMarkupDocument.Load(path);
                Assert.Equal(bytes, document.ToBytes());
                Assert.Equal("Übersicht", document.Root.GetValue("Text"));
            }
            finally
            {
                File.Delete(path);
            }
        }
    }

    [Fact]
    public void GeometryReadsValuesAndUnits()
    {
        var document = HmiMarkupDocument.Parse(MarkupFixtures.Read("Sample.view"));
        var grid = document.FindById("MainGrid")!;
        Assert.Equal(100, grid.Width!.Value);
        Assert.Equal("%", grid.Width.Unit);
        Assert.Equal("100%", grid.Width.ToString());
        Assert.Equal("0", grid.Left!.ToString());
        Assert.Null(grid.GridRow);

        var host = document.FindById("SpeedHost")!;
        Assert.Equal("px", host.Width!.Unit); // no unit attribute: the framework default
        Assert.Equal(1, host.GridRow);
        Assert.Equal(0, host.GridColumn);
        Assert.Equal("Content", document.Root.WidthMode);
        Assert.Null(document.Root.Width);
    }

    [Fact]
    public void SyntaxVariantsAreReadAndKept()
    {
        var text = MarkupFixtures.Read("Syntax.content");
        var document = HmiMarkupDocument.Parse(text);
        Assert.Equal(text, document.Serialize());

        Assert.Equal("Syntax", document.Root.Id); // the leading comment is not an element
        Assert.Equal(["Syntax", "Quoted", "Entities", "Expression", "Inner", "LateScript"], document.Controls.Select(c => c.Id));

        var quoted = document.FindById("Quoted")!;
        Assert.Equal("He said \"hi\"", quoted.GetValue("text"));
        Assert.Equal('\'', quoted.GetAttribute("text")!.Quote);
        Assert.Equal("10", quoted.GetValue("left"));
        Assert.Equal('\0', quoted.GetAttribute("left")!.Quote);
        Assert.Equal("20", quoted.GetValue("top"));
        Assert.Equal("data-tchmi-top = \"20\"", quoted.GetAttribute("top")!.Span.Slice(text));
        var bare = quoted.Attributes.Single(a => a.Name == "hidden");
        Assert.False(bare.HasValue);
        Assert.Equal("", bare.Value);

        var entities = document.FindById("Entities")!;
        Assert.Equal("\"A\" & B < C é", entities.GetValue("text"));
        Assert.Equal("&quot;A&quot; &amp; B &lt; C &#233;", entities.GetAttribute("text")!.RawValue);
        Assert.Equal("%f%%s%PLC1.X%/s% > 5 && %i%Mode%/i% == 1%/f%", entities.GetValue("IsEnabled"));

        var expression = document.FindById("Expression")!;
        Assert.Contains("a.length>0", expression.GetValue("SrcData")); // '>' inside a quoted value does not end the tag
        Assert.Equal("1.5%", expression.Left!.ToString());

        var plain = document.Nodes.Single(n => n.GetValue("class") == "plain");
        Assert.False(plain.IsControl);
        Assert.Same(document.Root, plain.Parent);
        var inner = document.FindById("Inner")!;
        Assert.Same(plain, inner.Parent);
        Assert.Null(inner.EndTagSpan); // self-closing
        Assert.Equal(["div", "br"], plain.Children.Select(c => c.TagName));
        Assert.Contains("</div>", plain.Span.Slice(text)[..^6]); // the "</div>" in the script did not close it
        Assert.DoesNotContain(plain.Attributes, a => a.IsScriptBlock); // a plain script is not an attribute

        var late = document.FindById("LateScript")!;
        Assert.Equal("{ \"color\": \"red\" }", late.GetValue("FillColor"));
        Assert.True(late.GetAttribute("fill-color")!.IsScriptBlock);

        Assert.Null(document.FindById("NotAControl"));
        AssertSegmentsCoverText(document);
        AssertSpansMatchValues(document);
    }

    [Theory]
    [InlineData("<div id=\"A\" data-tchmi-type=\"T\">")]
    [InlineData("<div id=\"A\" data-tchmi-type=\"T\"><div id=\"B\"></div>")]
    [InlineData("<div id=\"A\"></div></div></span>")]
    [InlineData("<div id=\"A\"></div><div id=\"B")]
    [InlineData("<div id=\"A\"> a < b <</div>")]
    [InlineData("<div id=\"A\"><!-- never closed")]
    [InlineData("<div id=\"A\"><script data-tchmi-target-attribute=\"data-tchmi-x\">{ \"never\": 1")]
    [InlineData("<div id=\"A\"><script data-tchmi-target-attribute=\"data-tchmi-x\">[]</script")]
    [InlineData("<!DOCTYPE html><div id=\"A\"/>< /div>")]
    [InlineData("<div id=\"A\"><span>x</div>")]
    public void MalformedMarkupNeverThrowsAndRoundTrips(string text)
    {
        var document = HmiMarkupDocument.Parse(text);
        Assert.Equal(text, document.Serialize());
        Assert.Equal("A", document.Root.Id);
        AssertSegmentsCoverText(document);
    }

    [Fact]
    public void UnclosedScriptBlockRunsToTheEnd()
    {
        var document = HmiMarkupDocument.Parse("<div id=\"A\"><script data-tchmi-target-attribute=\"data-tchmi-x\">{ \"a\": 1 }");
        Assert.Equal("{ \"a\": 1 }", document.Root.GetValue("x"));
    }

    [Fact]
    public void TextWithoutElementsIsRejected()
        => Assert.Throws<InvalidDataException>(() => HmiMarkupDocument.Parse("just text <!-- and a comment -->"));

    [Theory]
    [InlineData("Text", "data-tchmi-text")]
    [InlineData("text", "data-tchmi-text")]
    [InlineData("BackgroundColor", "data-tchmi-background-color")]
    [InlineData("TextFontSize", "data-tchmi-text-font-size")]
    [InlineData("background-color", "data-tchmi-background-color")]
    [InlineData("data-tchmi-Text", "data-tchmi-text")]
    [InlineData("HTMLContent", "data-tchmi-html-content")]
    [InlineData("Color1", "data-tchmi-color1")]
    [InlineData("isEnabled", "data-tchmi-is-enabled")]
    [InlineData("ID", "id")]
    public void AttributeNamesConvert(string input, string expected)
        => Assert.Equal(expected, HmiAttributeNames.ToAttributeName(input));

    [Theory]
    [InlineData("data-tchmi-text-font-size", "TextFontSize")]
    [InlineData("background-color", "BackgroundColor")]
    [InlineData("data-tchmi-text", "Text")]
    public void PropertyNamesConvert(string input, string expected)
        => Assert.Equal(expected, HmiAttributeNames.ToPropertyName(input));

    internal static void AssertSegmentsCoverText(HmiMarkupDocument document)
    {
        var position = 0;
        foreach (var segment in document.Segments)
        {
            Assert.Equal(position, segment.Span.Start);
            Assert.True(segment.Span.Length > 0);
            position = segment.Span.End;
        }
        Assert.Equal(document.Text.Length, position);
    }

    internal static void AssertSpansMatchValues(HmiMarkupDocument document)
    {
        foreach (var node in document.Nodes)
        {
            Assert.Equal('<', document.Text[node.Span.Start]);
            Assert.Equal(document.GetLine(node.Span.Start), node.Line);
            foreach (var attribute in node.Attributes)
            {
                Assert.Equal(attribute.RawValue, attribute.ValueSpan.Slice(document.Text));
                Assert.True(node.Span.Start <= attribute.Span.Start && attribute.Span.End <= node.Span.End);
                if (!attribute.IsScriptBlock)
                    Assert.Equal(attribute.Name, attribute.NameSpan.Slice(document.Text));
            }
        }
    }
}
