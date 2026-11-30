using System.Text.RegularExpressions;
using TwinCatMcp.Hmi.Authoring;
using TwinCatMcp.Hmi.Markup;

namespace TwinCatMcp.Hmi.Lifecycle;

/// <summary>The result of rewriting one page's references.</summary>
/// <param name="Rewritten">How many references were changed.</param>
/// <param name="Places">"&lt;control id&gt; &lt;attribute&gt;" per changed reference, for the report.</param>
public sealed record HmiReferenceRewrite(string Text, int Rewritten, IReadOnlyList<string> Places);

/// <summary>
/// Rewrites the places a page names another page or user control by its URL when that page moves: region and
/// container target content (<c>data-tchmi-target-content="Pages/A.content"</c>), user control hosts
/// (<c>data-tchmi-target-user-control</c>), URLs inside script-block JSON and triggers (navigation actions, menu data,
/// function parameters) and string literals in <c>%f%</c> expressions (<c>Navigate('Pages/A.content')</c>).
/// <para>
/// Only whole URLs are rewritten: the URL as written, optionally with a leading "/" or "./", standing alone in the
/// value or delimited by quotes, whitespace, parentheses or commas. A longer path that merely ends in the URL
/// ("Other/Pages/A.content") is a different file and is left alone; the caller re-checks with
/// <see cref="Analysis.HmiReferences"/> and reports what is still left. The edits are span edits on the attribute
/// values, so the rest of the file stays byte for byte as it was.
/// </para>
/// </summary>
public static class HmiReferenceRewriter
{
    /// <summary>Rewrites the references to <paramref name="oldUrl"/> in <paramref name="text"/> (one page) to <paramref name="newUrl"/>.</summary>
    public static HmiReferenceRewrite Rewrite(string text, string oldUrl, string newUrl)
    {
        var from = HmiPaths.ToUrl(oldUrl.Trim());
        var to = HmiPaths.ToUrl(newUrl.Trim());
        if (from.Length == 0 || to.Length == 0)
            throw new ArgumentException("Both URLs must be non-empty.");
        if (!text.Contains(from, StringComparison.OrdinalIgnoreCase))
            return new HmiReferenceRewrite(text, 0, []);

        var document = HmiMarkupDocument.Parse(text);
        var pattern = UrlPattern(from);
        var edits = new List<HmiTextEdit>();
        var places = new List<string>();
        foreach (var control in document.Controls)
        {
            foreach (var attribute in control.Attributes)
            {
                if (!attribute.HasValue || attribute.Name is "id" || attribute.Name.Equals(HmiAttributeNames.Type, StringComparison.OrdinalIgnoreCase))
                    continue;
                var raw = attribute.RawValue;
                var found = 0;
                foreach (Match match in pattern.Matches(raw))
                {
                    var url = match.Groups["url"];
                    edits.Add(new HmiTextEdit(new HmiTextSpan(attribute.ValueSpan.Start + url.Index, url.Length), to));
                    found++;
                }
                if (found > 0)
                    places.Add($"{control.Id ?? control.TagName} {attribute.Name}{(found > 1 ? $" ({found}x)" : "")}");
            }
        }
        if (edits.Count == 0)
            return new HmiReferenceRewrite(text, 0, []);
        return new HmiReferenceRewrite(HmiTextEdit.Apply(text, edits), edits.Count, places);
    }

    /// <summary>
    /// The URL as a whole token: not preceded by a path character (so "Other/Pages/A.content" is not taken), an
    /// optional "/" or "./" kept as written, and not followed by more path characters.
    /// </summary>
    internal static Regex UrlPattern(string url)
        => new($@"(?<![^\s""'(,=\[{{])(?:\./|/)?(?<url>{Regex.Escape(url)})(?![^\s""'),?#\]}}])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// Characters a new page path may not contain because they would need escaping in an HTML attribute, a JSON
    /// string or a JavaScript literal, or would read as a binding.
    /// </summary>
    public static string? UnsafeUrlReason(string url)
    {
        var bad = url.FirstOrDefault(c => c is '&' or '\'' or '"' or '%' or '#' or '<' or '>' or '\\' or '(' or ')' or ',' || char.IsWhiteSpace(c));
        return bad == default ? null : $"'{url}' contains '{(char.IsWhiteSpace(bad) ? "a space" : bad.ToString())}', which page references cannot carry unescaped; choose a path of letters, digits, '_', '-', '.' and '/'.";
    }
}
