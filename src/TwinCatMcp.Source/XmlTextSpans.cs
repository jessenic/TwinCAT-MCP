namespace TwinCatMcp.Source;

/// <summary>Where one element sits in the raw text of an XML file.</summary>
/// <param name="Name">The element name as written (with prefix, if any).</param>
/// <param name="Start">Index of the '&lt;' of the start tag.</param>
/// <param name="StartTagEnd">Index just after the '&gt;' of the start tag.</param>
/// <param name="ContentEnd">Index of the '&lt;' of the end tag; equals <paramref name="End"/> for an empty-element tag.</param>
/// <param name="End">Index just after the '&gt;' of the end tag.</param>
/// <param name="SelfClosing">Written as <c>&lt;x /&gt;</c>.</param>
public sealed record XmlElementSpan(string Name, int Start, int StartTagEnd, int ContentEnd, int End, bool SelfClosing);

/// <summary>
/// Finds the text span of every element of a well-formed XML document, in document order (the order of
/// <c>XDocument.Descendants()</c>). Used to change one element's content in the original text, so every byte
/// outside it stays as it was: character references, attribute quoting, line ends and indentation.
/// </summary>
public static class XmlTextSpans
{
    public static IReadOnlyList<XmlElementSpan> Scan(string text)
    {
        var result = new List<XmlElementSpan?>();
        var open = new Stack<(int Index, string Name, int Start, int StartTagEnd)>();
        var i = 0;
        while (true)
        {
            i = text.IndexOf('<', i);
            if (i < 0)
                break;

            if (Starts(text, i, "<!--"))
                i = After(text, i + 4, "-->");
            else if (Starts(text, i, "<![CDATA["))
                i = After(text, i + 9, "]]>");
            else if (Starts(text, i, "<?"))
                i = After(text, i + 2, "?>");
            else if (Starts(text, i, "<!"))
                i = AfterDeclaration(text, i + 2);
            else if (Starts(text, i, "</"))
            {
                var close = text.IndexOf('>', i);
                if (close < 0)
                    throw new FormatException($"Unclosed end tag at character {i}.");
                var name = text[(i + 2)..close].Trim();
                if (open.Count == 0 || open.Peek().Name != name)
                    throw new FormatException($"End tag </{name}> at character {i} does not match the open element.");
                var (index, openName, start, startTagEnd) = open.Pop();
                result[index] = new XmlElementSpan(openName, start, startTagEnd, i, close + 1, SelfClosing: false);
                i = close + 1;
            }
            else
            {
                var j = i + 1;
                while (j < text.Length && !char.IsWhiteSpace(text[j]) && text[j] is not ('/' or '>'))
                    j++;
                var name = text[(i + 1)..j];
                while (j < text.Length && text[j] != '>')
                {
                    if (text[j] is '"' or '\'')
                    {
                        var quoteEnd = text.IndexOf(text[j], j + 1);
                        if (quoteEnd < 0)
                            throw new FormatException($"Unclosed attribute value in <{name}> at character {i}.");
                        j = quoteEnd + 1;
                    }
                    else
                    {
                        j++;
                    }
                }
                if (j >= text.Length)
                    throw new FormatException($"Unclosed start tag <{name}> at character {i}.");
                var selfClosing = text[j - 1] == '/';
                if (selfClosing)
                {
                    result.Add(new XmlElementSpan(name, i, j + 1, j + 1, j + 1, SelfClosing: true));
                }
                else
                {
                    open.Push((result.Count, name, i, j + 1));
                    result.Add(null);
                }
                i = j + 1;
            }
        }

        if (open.Count > 0)
            throw new FormatException($"Element <{open.Peek().Name}> is not closed.");
        return result.Select(s => s!).ToList();
    }

    private static bool Starts(string text, int at, string token) => string.CompareOrdinal(text, at, token, 0, token.Length) == 0;

    private static int After(string text, int from, string terminator)
    {
        var end = text.IndexOf(terminator, from, StringComparison.Ordinal);
        if (end < 0)
            throw new FormatException($"'{terminator}' expected after character {from}.");
        return end + terminator.Length;
    }

    // <!DOCTYPE ...> with an optional internal subset in brackets.
    private static int AfterDeclaration(string text, int from)
    {
        var depth = 0;
        for (var j = from; j < text.Length; j++)
        {
            switch (text[j])
            {
                case '"' or '\'':
                    var quoteEnd = text.IndexOf(text[j], j + 1);
                    if (quoteEnd < 0)
                        throw new FormatException("Unclosed quote in a declaration.");
                    j = quoteEnd;
                    break;
                case '[': depth++; break;
                case ']': depth--; break;
                case '>' when depth <= 0: return j + 1;
            }
        }
        throw new FormatException("Unclosed declaration.");
    }
}
