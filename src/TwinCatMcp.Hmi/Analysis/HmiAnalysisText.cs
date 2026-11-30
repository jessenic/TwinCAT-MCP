using System.Text.Json;
using System.Text.RegularExpressions;
using TwinCatMcp.Hmi.Markup;

namespace TwinCatMcp.Hmi.Analysis;

/// <summary>
/// Text rules that <see cref="HmiPageValidator"/> and <see cref="HmiReferences"/> must apply the same way, so that
/// "validate says it is fine" and "find says nothing uses it" never disagree about what a binding refers to.
/// </summary>
internal static partial class HmiAnalysisText
{
    /// <summary>
    /// The name a parameter or symbol path starts with: "MotorNames" for "MotorNames[0]", "Axis" for "Axis::Status",
    /// "Recipe" for "Recipe.fSpeeds[0]", "PLC1" for "PLC1.MAIN.x". A %pp% binding may index or drill into the
    /// parameter, and all of those use the parameter itself.
    /// </summary>
    public static string RootName(string path)
    {
        var text = path.Split('|')[0];
        var end = text.Length;
        foreach (var separator in new[] { "::", "[", "." })
        {
            var at = text.IndexOf(separator, StringComparison.Ordinal);
            if (at >= 0 && at < end)
                end = at;
        }
        return text[..end].Trim();
    }

    /// <summary>
    /// Every string value in a JSON document, at any depth, with the name of the property that holds it (null for an
    /// array item). A trigger keeps symbols, control ids, page URLs and function expressions in many places (fnParams,
    /// conditions, SwitchCase compare and cases, JavaScript sourceLines, functionExpression operands, nested actions),
    /// and walking all strings is the only way not to miss one that a newer action shape adds. Invalid JSON gives nothing.
    /// </summary>
    public static IReadOnlyList<(string? Property, string Value)> JsonStrings(string json)
    {
        var result = new List<(string?, string)>();
        if (string.IsNullOrWhiteSpace(json))
            return result;
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            Walk(document.RootElement, null, result);
        }
        catch (JsonException) { }
        return result;
    }

    /// <summary>As <see cref="JsonStrings(string)"/> for an already parsed element.</summary>
    public static IReadOnlyList<(string? Property, string Value)> JsonStrings(JsonElement element)
    {
        var result = new List<(string?, string)>();
        Walk(element, null, result);
        return result;
    }

    private static void Walk(JsonElement element, string? property, List<(string?, string)> result)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                result.Add((property, element.GetString() ?? ""));
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                    Walk(item, null, result);
                break;
            case JsonValueKind.Object:
                foreach (var child in element.EnumerateObject())
                    Walk(child.Value, child.Name, result);
                break;
        }
    }

    // A dotted identifier followed by '(' : "TcHmi.Functions.Beckhoff.ToString(" or "Number(".
    [GeneratedRegex(@"(?<![\w$.])(?<name>[A-Za-z_$][\w$]*(?:\s*\.\s*[A-Za-z_$][\w$]*)*)\s*\(")]
    private static partial Regex CallPattern();

    // Quoted JavaScript string literals, so that text such as 'Press here (now)' is not read as a call.
    [GeneratedRegex(@"'(?:[^'\\]|\\.)*'|""(?:[^""\\]|\\.)*""")]
    private static partial Regex StringLiteral();

    /// <summary>
    /// Names called in a function expression: "TcHmi.Functions.Beckhoff.ToString" and "Number" for
    /// <c>TcHmi.Functions.Beckhoff.ToString(Number(%s%X%/s%))</c>. Nested bindings and string literals are blanked
    /// first so that symbol paths and texts are not taken for calls.
    /// </summary>
    public static IReadOnlyList<string> CallNames(string expression)
    {
        var text = expression;
        foreach (var binding in HmiBindings.ExtractTopLevel(text).Reverse())
            text = text[..binding.Span.Start] + new string(' ', binding.Span.Length) + text[binding.Span.End..];
        text = StringLiteral().Replace(text, m => new string(' ', m.Length));
        return CallPattern().Matches(text).Select(m => Regex.Replace(m.Groups["name"].Value, @"\s+", "")).Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>The quoted string literals of a function expression, unquoted ("Pages/A.content" from <c>Navigate('Pages/A.content')</c>).</summary>
    public static IEnumerable<string> StringLiterals(string expression)
        => StringLiteral().Matches(expression).Select(m => m.Value[1..^1]);

    /// <summary>
    /// The functions a page names in <c>%f%</c> expressions that must be in the catalog: TcHmi.Functions.* calls.
    /// Other calls (Number, Math.max, a value's toFixed) are plain JavaScript, which nothing here can check.
    /// </summary>
    public static IEnumerable<string> CatalogCalls(string expression)
        => CallNames(expression).Where(n => n.StartsWith("TcHmi.Functions.", StringComparison.Ordinal) && n.Length > "TcHmi.Functions.".Length);

    /// <summary>
    /// True when <paramref name="function"/> (a full or short function name) is <paramref name="target"/> as a whole
    /// name token, ignoring case: "TcHmi.Functions.Beckhoff.ToString" matches "ToString" and "Beckhoff.ToString" but
    /// not "String" or "Beckhoff".
    /// </summary>
    public static bool FunctionMatches(string function, string target)
    {
        var name = function.Trim();
        var key = target.Trim();
        return key.Length > 0
               && (name.Equals(key, StringComparison.OrdinalIgnoreCase) || name.EndsWith("." + key, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// True when <paramref name="value"/> names the page <paramref name="targetUrl"/>: the same URL with or without a
    /// leading slash or "./", or a longer path ending in it at a '/' boundary (so "Pages/A.content" is found from
    /// "A.content", but "BigMotor.usercontrol" is not taken for "Motor.usercontrol").
    /// </summary>
    public static bool UrlMatches(string value, string targetUrl)
    {
        var candidate = HmiPaths.ToUrl(value.Trim());
        while (candidate.StartsWith("./", StringComparison.Ordinal))
            candidate = candidate[2..];
        var target = HmiPaths.ToUrl(targetUrl.Trim());
        if (target.Length == 0 || candidate.Length < target.Length)
            return false;
        return candidate.Equals(target, StringComparison.OrdinalIgnoreCase)
               || (candidate.EndsWith(target, StringComparison.OrdinalIgnoreCase) && candidate[candidate.Length - target.Length - 1] == '/');
    }
}
