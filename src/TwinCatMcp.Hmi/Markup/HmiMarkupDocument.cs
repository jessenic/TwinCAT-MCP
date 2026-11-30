using System.Net;
using System.Text;

namespace TwinCatMcp.Hmi.Markup;

/// <summary>
/// A TwinCAT HMI page (.view, .content or .usercontrol) read losslessly.
///
/// Pages are HTML fragments: nested <c>&lt;div id=".." data-tchmi-type=".."&gt;</c> controls whose attributes are
/// kebab-case <c>data-tchmi-*</c> attributes, and whose object or array values live in child
/// <c>&lt;script data-tchmi-target-attribute=".." type="application/json"&gt;</c> blocks. The designer is picky about
/// formatting (attribute order, CRLF, blank lines between siblings, the JSON indentation of script blocks), and a
/// diff that reformats a whole page is unreviewable, so this is a hand-written tokenizer rather than an HTML parser:
/// the text is cut into contiguous segments (text, comment, start tag, end tag, script element) and every node and
/// attribute remembers its span. <see cref="Serialize"/> re-joins the segments, so <c>Parse(t).Serialize() == t</c>
/// for any input, and edits (a later phase) are span replacements that touch only the characters they change.
/// Malformed input never throws: whatever cannot be read as a tag stays a text segment.
/// </summary>
public sealed class HmiMarkupDocument
{
    private static readonly HashSet<string> VoidElements = new(StringComparer.OrdinalIgnoreCase)
    {
        "area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "source", "track", "wbr",
    };

    private readonly List<Segment> _segments = [];
    private readonly List<HmiControlNode> _topLevel = [];
    private readonly List<HmiControlNode> _nodes = [];
    private readonly int[] _lineStarts;

    private HmiMarkupDocument(string text, string? path, Encoding encoding, bool hasBom)
    {
        Text = text;
        Path = path;
        Encoding = encoding;
        HasBom = hasBom;
        _lineStarts = ComputeLineStarts(text);
        Tokenize();
        Root = _topLevel.FirstOrDefault(n => n.IsControl) ?? _topLevel.FirstOrDefault()
            ?? throw new InvalidDataException($"'{path ?? "markup"}' has no HTML element; a TwinCAT HMI page is a <div data-tchmi-type=...> element.");
        Controls = _nodes.Where(n => n.IsControl).ToList();
    }

    /// <summary>The file the document was loaded from, or the path given to <see cref="Parse"/>.</summary>
    public string? Path { get; }

    /// <summary>The source text; a file's byte order mark is not part of it (see <see cref="HasBom"/>).</summary>
    public string Text { get; }

    /// <summary>The encoding the file was read with: UTF-8 for every page the designer writes.</summary>
    public Encoding Encoding { get; }

    /// <summary>True when the file starts with a byte order mark; written back by <see cref="ToBytes"/>.</summary>
    public bool HasBom { get; }

    /// <summary>True when the file uses CRLF line endings (the designer's default); new markup should follow suit.</summary>
    public bool UsesCrLf => Text.Contains("\r\n", StringComparison.Ordinal);

    /// <summary>The page's own control (TcHmiView, TcHmiContent or TcHmiUserControl): the first top-level control.</summary>
    public HmiControlNode Root { get; }

    /// <summary>Top-level elements; a well-formed page has exactly one.</summary>
    public IReadOnlyList<HmiControlNode> TopLevel => _topLevel;

    /// <summary>All elements, typed or not, in document order.</summary>
    public IReadOnlyList<HmiControlNode> Nodes => _nodes;

    /// <summary>All controls (elements with data-tchmi-type) in document order, the root included.</summary>
    public IReadOnlyList<HmiControlNode> Controls { get; }

    /// <summary>
    /// Parses markup text. The text is kept exactly, so a U+FEFF left at its start by a caller's decoder stays part
    /// of the text (and of <see cref="Serialize"/>); <see cref="Load"/> is the way to keep a file's BOM separately.
    /// </summary>
    public static HmiMarkupDocument Parse(string text, string? path = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        return new(text, path, new UTF8Encoding(false), hasBom: false);
    }

    /// <summary>
    /// Reads a page keeping its exact bytes: the BOM is remembered, UTF-16 BOMs are honoured, and a file that is not
    /// valid UTF-8 (never seen from the designer) falls back to Latin-1 so that <see cref="ToBytes"/> still
    /// reproduces it exactly.
    /// </summary>
    public static HmiMarkupDocument Load(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var (encoding, bomLength) = DetectEncoding(bytes);
        string text;
        try
        {
            text = encoding.GetString(bytes, bomLength, bytes.Length - bomLength);
        }
        catch (DecoderFallbackException)
        {
            encoding = Encoding.Latin1;
            bomLength = 0;
            text = encoding.GetString(bytes);
        }
        return new HmiMarkupDocument(text, path, encoding, bomLength > 0);
    }

    /// <summary>The markup text; equal to <see cref="Text"/> for an unedited document, character for character.</summary>
    public string Serialize()
    {
        var builder = new StringBuilder(Text.Length);
        foreach (var segment in _segments)
            builder.Append(Text, segment.Span.Start, segment.Span.Length);
        return builder.ToString();
    }

    /// <summary>The file bytes: BOM (if the source had one) plus <see cref="Serialize"/> in <see cref="Encoding"/>.</summary>
    public byte[] ToBytes()
    {
        var body = Encoding.GetBytes(Serialize());
        if (!HasBom)
            return body;
        var preamble = Encoding.GetPreamble();
        if (preamble.Length == 0)
            preamble = Encoding.UTF8.GetPreamble();
        return [.. preamble, .. body];
    }

    public void Save(string path) => File.WriteAllBytes(path, ToBytes());

    /// <summary>The first element whose id matches (ordinal, then ignoring case), or null.</summary>
    public HmiControlNode? FindById(string id)
        => _nodes.FirstOrDefault(n => string.Equals(n.Id, id, StringComparison.Ordinal))
           ?? _nodes.FirstOrDefault(n => string.Equals(n.Id, id, StringComparison.OrdinalIgnoreCase));

    /// <summary>1-based line number of a character offset in <see cref="Text"/>.</summary>
    public int GetLine(int offset)
    {
        var index = Array.BinarySearch(_lineStarts, offset);
        return (index >= 0 ? index : ~index - 1) + 1;
    }

    /// <summary>The segments in order; exposed for tests that check the tokenizer covers every character.</summary>
    internal IReadOnlyList<Segment> Segments => _segments;

    internal enum SegmentKind { Text, Comment, StartTag, EndTag, Script, Other }

    internal readonly record struct Segment(SegmentKind Kind, HmiTextSpan Span);

    private void Tokenize()
    {
        var text = Text;
        var stack = new Stack<HmiControlNode>();
        var position = 0;
        var textStart = 0;

        void FlushText(int end)
        {
            if (end > textStart)
                _segments.Add(new Segment(SegmentKind.Text, HmiTextSpan.FromBounds(textStart, end)));
        }

        while (position < text.Length)
        {
            var lt = text.IndexOf('<', position);
            if (lt < 0)
                break;

            if (string.CompareOrdinal(text, lt, "<!--", 0, 4) == 0)
            {
                var close = text.IndexOf("-->", lt + 4, StringComparison.Ordinal);
                var end = close < 0 ? text.Length : close + 3;
                FlushText(lt);
                _segments.Add(new Segment(SegmentKind.Comment, HmiTextSpan.FromBounds(lt, end)));
                position = textStart = end;
                continue;
            }

            if (lt + 1 < text.Length && (text[lt + 1] == '!' || text[lt + 1] == '?'))
            {
                var close = text.IndexOf('>', lt + 2);
                var end = close < 0 ? text.Length : close + 1;
                FlushText(lt);
                _segments.Add(new Segment(SegmentKind.Other, HmiTextSpan.FromBounds(lt, end)));
                position = textStart = end;
                continue;
            }

            if (lt + 2 < text.Length && text[lt + 1] == '/' && char.IsAsciiLetter(text[lt + 2]))
            {
                var close = text.IndexOf('>', lt + 2);
                if (close < 0)
                    break; // an unterminated end tag stays text
                var name = ReadName(text, lt + 2);
                FlushText(lt);
                var span = HmiTextSpan.FromBounds(lt, close + 1);
                _segments.Add(new Segment(SegmentKind.EndTag, span));
                CloseElement(stack, name, span);
                position = textStart = close + 1;
                continue;
            }

            if (lt + 1 < text.Length && char.IsAsciiLetter(text[lt + 1]) && TryReadStartTag(lt, out var tag))
            {
                FlushText(lt);
                if (tag.Name.Equals("script", StringComparison.OrdinalIgnoreCase) && !tag.SelfClosing)
                {
                    position = textStart = ReadScript(stack, tag);
                    continue;
                }

                _segments.Add(new Segment(SegmentKind.StartTag, tag.Span));
                var parent = stack.Count > 0 ? stack.Peek() : null;
                var node = new HmiControlNode(tag.Name, parent, tag.Span, GetLine(lt)) { Span = tag.Span };
                foreach (var attribute in tag.Attributes)
                    node.AddAttribute(attribute);
                if (parent is null)
                    _topLevel.Add(node);
                else
                    parent.AddChild(node);
                _nodes.Add(node);
                if (!tag.SelfClosing && !VoidElements.Contains(tag.Name))
                    stack.Push(node);
                position = textStart = tag.Span.End;
                continue;
            }

            position = lt + 1; // a lone '<' is text
        }

        FlushText(text.Length);

        // Unclosed elements run to the end of the file.
        while (stack.Count > 0)
        {
            var node = stack.Pop();
            node.Span = HmiTextSpan.FromBounds(node.StartTagSpan.Start, text.Length);
        }
        foreach (var node in _nodes)
            node.SortAttributes();
    }

    /// <summary>Closes the nearest open element with this name; elements left open inside it close with it.</summary>
    private static void CloseElement(Stack<HmiControlNode> stack, string name, HmiTextSpan endTag)
    {
        if (!stack.Any(n => n.TagName.Equals(name, StringComparison.OrdinalIgnoreCase)))
            return; // a stray end tag is kept as a segment and otherwise ignored
        while (stack.Count > 0)
        {
            var node = stack.Pop();
            if (node.TagName.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                node.EndTagSpan = endTag;
                node.Span = HmiTextSpan.FromBounds(node.StartTagSpan.Start, endTag.End);
                return;
            }
            node.Span = HmiTextSpan.FromBounds(node.StartTagSpan.Start, endTag.Start);
        }
    }

    /// <summary>
    /// A &lt;script&gt; element is raw text up to &lt;/script&gt;. One with data-tchmi-target-attribute is an attribute
    /// value of the enclosing control; any other script is kept as an opaque segment.
    /// </summary>
    private int ReadScript(Stack<HmiControlNode> stack, StartTag tag)
    {
        var text = Text;
        var contentStart = tag.Span.End;
        var close = text.IndexOf("</script", contentStart, StringComparison.OrdinalIgnoreCase);
        int contentEnd, end;
        if (close < 0)
        {
            contentEnd = end = text.Length;
        }
        else
        {
            contentEnd = close;
            var gt = text.IndexOf('>', close);
            end = gt < 0 ? text.Length : gt + 1;
        }
        var span = HmiTextSpan.FromBounds(tag.Span.Start, end);
        _segments.Add(new Segment(SegmentKind.Script, span));

        var target = tag.Attributes.FirstOrDefault(a => a.Name.Equals(HmiAttributeNames.TargetAttribute, StringComparison.OrdinalIgnoreCase));
        if (target is not null && stack.Count > 0 && target.Value.Length > 0)
        {
            var valueSpan = HmiTextSpan.FromBounds(contentStart, contentEnd);
            var json = valueSpan.Slice(text);
            stack.Peek().AddAttribute(new HmiAttribute(target.Value, json, json, isScriptBlock: true, hasValue: true, quote: '\0',
                span, target.ValueSpan, valueSpan, GetLine(tag.Span.Start)));
        }
        return end;
    }

    private readonly record struct StartTag(string Name, HmiTextSpan Span, List<HmiAttribute> Attributes, bool SelfClosing);

    /// <summary>
    /// Reads "&lt;name attr="v" attr='v' attr=v attr&gt;". Quoted values may contain '&gt;' (function expressions do).
    /// Returns false for an unterminated tag, which then stays text.
    /// </summary>
    private bool TryReadStartTag(int lt, out StartTag tag)
    {
        var text = Text;
        var name = ReadName(text, lt + 1);
        var attributes = new List<HmiAttribute>();
        var i = lt + 1 + name.Length;
        tag = default;
        while (true)
        {
            while (i < text.Length && char.IsWhiteSpace(text[i]))
                i++;
            if (i >= text.Length)
                return false;
            if (text[i] == '>')
            {
                tag = new StartTag(name, HmiTextSpan.FromBounds(lt, i + 1), attributes, SelfClosing: false);
                return true;
            }
            if (text[i] == '/' && i + 1 < text.Length && text[i + 1] == '>')
            {
                tag = new StartTag(name, HmiTextSpan.FromBounds(lt, i + 2), attributes, SelfClosing: true);
                return true;
            }
            if (text[i] == '/')
            {
                i++;
                continue;
            }

            var nameStart = i;
            while (i < text.Length && !char.IsWhiteSpace(text[i]) && text[i] is not ('=' or '>' or '/'))
                i++;
            var nameSpan = HmiTextSpan.FromBounds(nameStart, i);
            var afterName = i;
            while (i < text.Length && char.IsWhiteSpace(text[i]))
                i++;
            if (i >= text.Length || text[i] != '=')
            {
                // A bare attribute; whatever followed the name is the next attribute.
                attributes.Add(new HmiAttribute(nameSpan.Slice(text), "", "", false, hasValue: false, quote: '\0',
                    nameSpan, nameSpan, new HmiTextSpan(afterName, 0), GetLine(nameStart)));
                i = afterName;
                continue;
            }
            i++;
            while (i < text.Length && char.IsWhiteSpace(text[i]))
                i++;
            if (i >= text.Length)
                return false;

            HmiTextSpan valueSpan;
            char quote;
            int attributeEnd;
            if (text[i] is '"' or '\'')
            {
                quote = text[i];
                var closeQuote = text.IndexOf(quote, i + 1);
                if (closeQuote < 0)
                    return false;
                valueSpan = HmiTextSpan.FromBounds(i + 1, closeQuote);
                attributeEnd = closeQuote + 1;
            }
            else
            {
                quote = '\0';
                var start = i;
                while (i < text.Length && !char.IsWhiteSpace(text[i]) && text[i] != '>')
                    i++;
                valueSpan = HmiTextSpan.FromBounds(start, i);
                attributeEnd = i;
            }
            var raw = valueSpan.Slice(text);
            attributes.Add(new HmiAttribute(nameSpan.Slice(text), Decode(raw), raw, false, hasValue: true, quote,
                HmiTextSpan.FromBounds(nameStart, attributeEnd), nameSpan, valueSpan, GetLine(nameStart)));
            i = attributeEnd;
        }
    }

    private static string ReadName(string text, int start)
    {
        var i = start;
        while (i < text.Length && (char.IsAsciiLetterOrDigit(text[i]) || text[i] is '-' or '_' or ':' or '.'))
            i++;
        return text[start..i];
    }

    private static string Decode(string raw) => raw.Contains('&') ? WebUtility.HtmlDecode(raw) : raw;

    private static int[] ComputeLineStarts(string text)
    {
        var starts = new List<int> { 0 };
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n')
                starts.Add(i + 1);
        }
        return [.. starts];
    }

    private static (Encoding Encoding, int BomLength) DetectEncoding(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return (new UTF8Encoding(true, throwOnInvalidBytes: true), 3);
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return (new UnicodeEncoding(bigEndian: false, byteOrderMark: true, throwOnInvalidBytes: true), 2);
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            return (new UnicodeEncoding(bigEndian: true, byteOrderMark: true, throwOnInvalidBytes: true), 2);
        return (new UTF8Encoding(false, throwOnInvalidBytes: true), 0);
    }
}
