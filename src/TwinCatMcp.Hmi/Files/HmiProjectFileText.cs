using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace TwinCatMcp.Hmi.Files;

/// <summary>One item element of an &lt;ItemGroup&gt; in a .hmiproj, with its span in the file text.</summary>
/// <param name="Include">The Include attribute, XML entities decoded ("Pages\Motors.content").</param>
/// <param name="Start">Offset of the '&lt;' of the element.</param>
/// <param name="End">Offset just after the element's end ("/&gt;" or the end tag).</param>
/// <param name="Indent">The whitespace before the element on its line.</param>
public sealed record HmiProjectItemElement(string ItemType, string Include, int Start, int End, string Indent);

/// <summary>An &lt;ItemGroup&gt; and the item elements in it, in file order.</summary>
public sealed record HmiProjectItemGroup(int Start, int End, bool HasCondition, IReadOnlyList<HmiProjectItemElement> Items);

/// <summary>A new item: type, Include (backslashes) and metadata elements in order.</summary>
public sealed record HmiNewProjectItem(string ItemType, string Include, IReadOnlyList<KeyValuePair<string, string>> Metadata);

/// <summary>
/// A .hmiproj as text, edited the way the IDE's project system edits it: MSBuild's
/// <c>ProjectRootElement.AddItem</c> picks the last unconditioned &lt;ItemGroup&gt; that already holds items of the type and
/// inserts the new element before the first item of that type whose Include sorts after it (ordinal, ignoring case),
/// else after the last item of that type; the element copies its neighbour's indentation, metadata go one level
/// deeper, and the file keeps its line breaks. Nothing else is touched (no <c>XDocument.Save</c>, which would
/// rewrite the whole file).
/// </summary>
public sealed partial class HmiProjectFileText
{
    private HmiProjectFileText(string text, IReadOnlyList<HmiProjectItemGroup> groups)
    {
        Text = text;
        Groups = groups;
    }

    public string Text { get; }
    public IReadOnlyList<HmiProjectItemGroup> Groups { get; }

    public IEnumerable<HmiProjectItemElement> Items => Groups.SelectMany(g => g.Items);

    public string NewLine => Text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";

    /// <exception cref="FormatException">The text has no Project element or an item group that does not close.</exception>
    public static HmiProjectFileText Parse(string text)
    {
        if (!ProjectStart().IsMatch(text))
            throw new FormatException("The file has no <Project> element.");
        var masked = MaskComments(text);
        var groups = new List<HmiProjectItemGroup>();
        foreach (Match open in ItemGroupOpen().Matches(masked))
        {
            if (open.Value.EndsWith("/>", StringComparison.Ordinal))
            {
                groups.Add(new HmiProjectItemGroup(open.Index, open.Index + open.Length, open.Groups["attrs"].Value.Contains("Condition", StringComparison.Ordinal), []));
                continue;
            }
            var close = masked.IndexOf("</ItemGroup>", open.Index + open.Length, StringComparison.Ordinal);
            if (close < 0)
                throw new FormatException("An <ItemGroup> is not closed.");
            var items = new List<HmiProjectItemElement>();
            var position = open.Index + open.Length;
            while (position < close)
            {
                var lt = masked.IndexOf('<', position, close - position);
                if (lt < 0)
                    break;
                var element = ElementStart().Match(masked, lt);
                if (!element.Success || element.Index != lt)
                    throw new FormatException($"Unexpected markup in an <ItemGroup> at offset {lt}.");
                var name = element.Groups["name"].Value;
                int end;
                if (element.Value.EndsWith("/>", StringComparison.Ordinal))
                {
                    end = element.Index + element.Length;
                }
                else
                {
                    var endTag = masked.IndexOf("</" + name + ">", element.Index + element.Length, StringComparison.Ordinal);
                    if (endTag < 0 || endTag > close)
                        throw new FormatException($"<{name}> at offset {lt} is not closed.");
                    end = endTag + name.Length + 3;
                }
                var include = IncludeAttribute().Match(element.Groups["attrs"].Value);
                var lineStart = text.LastIndexOf('\n', lt) + 1;
                var indent = text[lineStart..lt];
                if (indent.Trim().Length > 0)
                    indent = "";
                items.Add(new HmiProjectItemElement(name, include.Success ? WebUtility.HtmlDecode(include.Groups["v"].Value) : "", lt, end, indent));
                position = end;
            }
            groups.Add(new HmiProjectItemGroup(open.Index, close + "</ItemGroup>".Length, open.Groups["attrs"].Value.Contains("Condition", StringComparison.Ordinal), items));
        }
        return new HmiProjectFileText(text, groups);
    }

    /// <summary>The item of any type whose Include equals <paramref name="include"/> (case and trailing '\' ignored).</summary>
    public HmiProjectItemElement? Find(string include, string? itemType = null)
        => Items.FirstOrDefault(i => (itemType is null || i.ItemType.Equals(itemType, StringComparison.OrdinalIgnoreCase))
                                     && SameInclude(i.Include, include));

    /// <summary>True when the project has a Folder item for the folder or any item inside it (so the IDE tree shows it).</summary>
    public bool HasFolder(string folderInclude)
    {
        var folder = folderInclude.TrimEnd('\\');
        return Items.Any(i => SameInclude(i.Include, folder)
                              || i.Include.StartsWith(folder + "\\", StringComparison.OrdinalIgnoreCase));
    }

    internal static bool SameInclude(string a, string b)
        => string.Equals(a.TrimEnd('\\'), b.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The text with <paramref name="items"/> added one after the other, each where MSBuild's AddItem puts it.
    /// Items whose Include already exists for that type are skipped.
    /// </summary>
    public string AddItems(IEnumerable<HmiNewProjectItem> items)
    {
        var current = this;
        foreach (var item in items)
        {
            if (current.Find(item.Include, item.ItemType) is not null)
                continue;
            current = Parse(current.InsertItem(item));
        }
        return current.Text;
    }

    private string InsertItem(HmiNewProjectItem item)
    {
        var nl = NewLine;
        // ProjectRootElement.AddItem: the first unconditioned group that has items of this type, else the first empty
        // unconditioned group, else a new group.
        var group = Groups.FirstOrDefault(g => !g.HasCondition && g.Items.Any(i => i.ItemType.Equals(item.ItemType, StringComparison.OrdinalIgnoreCase)));
        if (group is null && Groups.FirstOrDefault(g => !g.HasCondition && g.Items.Count == 0) is { } empty)
        {
            var itemIndent = IndentAt(empty.Start) + "  ";
            var closeTag = Text.IndexOf("</ItemGroup>", empty.Start, StringComparison.Ordinal);
            if (closeTag < 0 || closeTag > empty.End)
            {
                // <ItemGroup /> : open it up.
                var groupIndent = IndentAt(empty.Start);
                return Text[..empty.Start] + "<ItemGroup>" + nl + Render(item, itemIndent, nl) + nl + groupIndent + "</ItemGroup>" + Text[empty.End..];
            }
            var closeLine = Text.LastIndexOf('\n', closeTag) + 1;
            return Text.Insert(closeLine, Render(item, itemIndent, nl) + nl);
        }
        if (group is null)
        {
            // No such group yet: MSBuild adds a new <ItemGroup> after the last one (or before </Project>).
            var anchor = Groups.LastOrDefault();
            var groupIndent = anchor is null ? "  " : IndentAt(anchor.Start);
            var itemIndent = groupIndent + "  ";
            var block = groupIndent + "<ItemGroup>" + nl + Render(item, itemIndent, nl) + nl + groupIndent + "</ItemGroup>";
            if (anchor is not null)
                return Text.Insert(anchor.End, nl + block);
            var close = Text.LastIndexOf("</Project>", StringComparison.Ordinal);
            if (close < 0)
                throw new FormatException("The file has no </Project>.");
            var lineStart = Text.LastIndexOf('\n', close) + 1;
            return Text.Insert(lineStart, block + nl);
        }

        HmiProjectItemElement? reference = null;
        foreach (var element in group.Items)
        {
            if (!element.ItemType.Equals(item.ItemType, StringComparison.OrdinalIgnoreCase))
                continue;
            reference = element;
            if (string.Compare(item.Include, element.Include, StringComparison.OrdinalIgnoreCase) < 0)
            {
                // Before this element: the new element, a line break, then this element's indentation.
                return Text.Insert(element.Start, Render(item, element.Indent, nl).TrimStart(' ', '\t') + nl + element.Indent);
            }
        }
        var last = reference!;
        return Text.Insert(last.End, nl + Render(item, last.Indent, nl));
    }

    private string IndentAt(int offset)
    {
        var lineStart = Text.LastIndexOf('\n', Math.Max(0, offset - 1)) + 1;
        var indent = Text[lineStart..offset];
        return indent.Trim().Length == 0 ? indent : "  ";
    }

    /// <summary>The element as the project system writes it: self-closing without metadata, else one metadata element per line.</summary>
    public static string Render(HmiNewProjectItem item, string indent, string newLine)
    {
        var include = Escape(item.Include);
        if (item.Metadata.Count == 0)
            return $"{indent}<{item.ItemType} Include=\"{include}\" />";
        var builder = new StringBuilder();
        builder.Append(indent).Append('<').Append(item.ItemType).Append(" Include=\"").Append(include).Append("\">");
        foreach (var (name, value) in item.Metadata)
            builder.Append(newLine).Append(indent).Append("  <").Append(name).Append('>').Append(Escape(value)).Append("</").Append(name).Append('>');
        builder.Append(newLine).Append(indent).Append("</").Append(item.ItemType).Append('>');
        return builder.ToString();
    }

    /// <summary>XML attribute/text escaping as MSBuild writes it (only &amp;, &lt;, &gt; and the quote).</summary>
    private static string Escape(string value)
        => value.Replace("&", "&amp;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal).Replace("\"", "&quot;", StringComparison.Ordinal);

    /// <summary>Comments replaced by spaces of the same length, so offsets stay valid and commented items are not seen.</summary>
    private static string MaskComments(string text)
    {
        var builder = new StringBuilder(text);
        var position = 0;
        while ((position = text.IndexOf("<!--", position, StringComparison.Ordinal)) >= 0)
        {
            var end = text.IndexOf("-->", position + 4, StringComparison.Ordinal);
            end = end < 0 ? text.Length : end + 3;
            for (var i = position; i < end; i++)
                if (builder[i] is not ('\r' or '\n'))
                    builder[i] = ' ';
            position = end;
        }
        return builder.ToString();
    }

    [GeneratedRegex(@"<Project[\s>]")]
    private static partial Regex ProjectStart();

    [GeneratedRegex(@"<ItemGroup(?<attrs>(?:\s+[^>]*?)?)\s*/?>")]
    private static partial Regex ItemGroupOpen();

    [GeneratedRegex(@"<(?<name>[A-Za-z_][\w.\-]*)(?<attrs>(?:\s+[^>]*?)?)\s*/?>")]
    private static partial Regex ElementStart();

    [GeneratedRegex("""\bInclude\s*=\s*(?:"(?<v>[^"]*)"|'(?<v>[^']*)')""")]
    private static partial Regex IncludeAttribute();
}
