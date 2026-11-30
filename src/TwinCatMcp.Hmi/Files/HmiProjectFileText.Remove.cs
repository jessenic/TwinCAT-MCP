using System.Net;
using System.Text.RegularExpressions;

namespace TwinCatMcp.Hmi.Files;

public sealed partial class HmiProjectFileText
{
    /// <summary>
    /// The text without the item elements <paramref name="remove"/> selects, each removed with its line (indentation
    /// and line break) as the project system removes an item. Item groups left empty stay (MSBuild keeps them).
    /// </summary>
    public string RemoveItems(Func<HmiProjectItemElement, bool> remove)
    {
        var text = Text;
        foreach (var element in Items.Where(remove).OrderByDescending(e => e.Start))
        {
            var start = element.Start;
            var end = element.End;
            if (element.Indent.Length > 0 || (start > 0 && text[start - 1] == '\n'))
            {
                // The whole line: from the line start to after the line break that ends the element.
                start -= element.Indent.Length;
                if (end < text.Length && text[end] == '\r')
                    end++;
                if (end < text.Length && text[end] == '\n')
                    end++;
            }
            text = text.Remove(start, end - start);
        }
        return text;
    }

    /// <summary>
    /// The text with items renamed where they are, as MSBuild renames an item (the IDE's in-place rename): the
    /// Include of every item <paramref name="map"/> maps (old Include to new Include, or null to keep), and any
    /// DependentUpon that names a mapped item. The elements keep their position.
    /// </summary>
    public string RenameItemsInPlace(Func<string, string?> map)
    {
        var text = Text;
        foreach (var element in Items.OrderByDescending(e => e.Start))
        {
            var raw = text[element.Start..element.End];
            var renamed = IncludeAttribute().Replace(raw, m => map(WebUtility.HtmlDecode(m.Groups["v"].Value)) is { } to
                ? m.Value[..(m.Groups["v"].Index - m.Index)] + Escape(to) + m.Value[(m.Groups["v"].Index - m.Index + m.Groups["v"].Length)..]
                : m.Value, 1);
            renamed = MetadataElement().Replace(renamed, m => m.Groups["name"].Value == "DependentUpon" && map(WebUtility.HtmlDecode(m.Groups["value"].Value)) is { } to
                ? $"<DependentUpon>{Escape(to)}</DependentUpon>"
                : m.Value);
            if (renamed != raw)
                text = text[..element.Start] + renamed + text[element.End..];
        }
        return text;
    }

    /// <summary>The metadata elements of an item (name, decoded value), in file order.</summary>
    public IReadOnlyList<KeyValuePair<string, string>> Metadata(HmiProjectItemElement element)
    {
        var raw = Text[element.Start..element.End];
        var open = raw.IndexOf('>');
        if (open < 0 || raw[open - 1] == '/')
            return [];
        return MetadataElement().Matches(raw, open + 1)
            .Select(m => new KeyValuePair<string, string>(m.Groups["name"].Value, WebUtility.HtmlDecode(m.Groups["value"].Value)))
            .ToList();
    }

    [GeneratedRegex(@"<(?<name>[A-Za-z_][\w.\-]*)\s*>(?<value>[^<]*)</\k<name>\s*>")]
    private static partial Regex MetadataElement();
}
