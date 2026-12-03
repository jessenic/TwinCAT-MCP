using System.Text;
using System.Text.RegularExpressions;

namespace TwinCatMcp.Source;

/// <summary>A variable of a declaration.</summary>
/// <param name="Section">VAR_INPUT, VAR_OUTPUT, VAR_IN_OUT, VAR, VAR_GLOBAL, VAR_INST, VAR_STAT, VAR_TEMP or STRUCT.</param>
public sealed record PlcVariable(string Name, string Type, string Section);

/// <summary>What a declaration declares: its kind (FUNCTION_BLOCK, PROGRAM, FUNCTION, METHOD, ACTION, TYPE, VAR_GLOBAL, ...), name, base type and variables.</summary>
public sealed record PlcDeclarationInfo(string Kind, string? Name, string? Extends, string? ReturnType, IReadOnlyList<PlcVariable> Variables)
{
    public IEnumerable<PlcVariable> Inputs => Variables.Where(v => v.Section == "VAR_INPUT");
    public IEnumerable<PlcVariable> Outputs => Variables.Where(v => v.Section == "VAR_OUTPUT");
    public IEnumerable<PlcVariable> InOuts => Variables.Where(v => v.Section == "VAR_IN_OUT");

    /// <summary>The variable with this name (case-insensitive, as IEC 61131-3 names are), or null.</summary>
    public PlcVariable? Find(string name) => Variables.FirstOrDefault(v => string.Equals(v.Name, name, StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// A small reader for IEC 61131-3 declarations: the header line and the variables of each VAR section or STRUCT.
/// It is enough to find the pins of a function block and the type of a variable; it does not check syntax.
/// Comments, pragmas and initial values are skipped.
/// </summary>
public static class PlcDeclarationParser
{
    private static readonly Regex Header = new(
        @"^\s*(FUNCTION_BLOCK|PROGRAM|FUNCTION|METHOD|ACTION|PROPERTY|INTERFACE|TYPE|VAR_GLOBAL)\b(?:\s+(?:(?:PUBLIC|PRIVATE|PROTECTED|INTERNAL|ABSTRACT|FINAL)\s+)*([A-Za-z_][A-Za-z0-9_]*))?",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex Extends = new(@"\bEXTENDS\s+([A-Za-z_][A-Za-z0-9_.]*)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex Section = new(
        @"\b(VAR_INPUT|VAR_OUTPUT|VAR_IN_OUT|VAR_GLOBAL|VAR_INST|VAR_STAT|VAR_TEMP|VAR_EXTERNAL|VAR|STRUCT)\b(.*?)\b(END_VAR|END_STRUCT)\b",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant);

    private static readonly Regex Qualifiers = new(@"^\s*((CONSTANT|RETAIN|PERSISTENT|NON_RETAIN)\b\s*)+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static PlcDeclarationInfo Parse(string? declaration)
    {
        var text = StripComments(declaration ?? "");
        var header = Header.Match(text);
        var kind = header.Success ? header.Groups[1].Value.ToUpperInvariant() : "";
        var name = header.Success && header.Groups[2].Success ? header.Groups[2].Value : null;
        // TYPE X : STRUCT ... and FUNCTION F : INT keep the colon after the name.
        string? returnType = null;
        if (kind == "FUNCTION" || kind == "METHOD")
        {
            var firstLine = text[header.Index..].Split('\n')[0];
            var colon = firstLine.IndexOf(':');
            if (colon >= 0)
                returnType = firstLine[(colon + 1)..].Trim().TrimEnd(';').Trim();
        }
        var extends = Extends.Match(text) is { Success: true } e ? e.Groups[1].Value : null;

        var variables = new List<PlcVariable>();
        foreach (Match block in Section.Matches(text))
        {
            var section = block.Groups[1].Value.ToUpperInvariant();
            var body = Qualifiers.Replace(block.Groups[2].Value, "");
            foreach (var statement in SplitStatements(body))
            {
                var colon = TypeColon(statement);
                if (colon < 0)
                    continue;
                var names = statement[..colon];
                var type = statement[(colon + 1)..];
                var init = IndexOfTopLevel(type, ":=");
                if (init >= 0)
                    type = type[..init];
                type = CleanType(type);
                foreach (var raw in names.Split(','))
                {
                    var n = Regex.Replace(raw, @"\bAT\s+%\S*", "", RegexOptions.IgnoreCase).Trim();
                    if (Regex.IsMatch(n, "^[A-Za-z_][A-Za-z0-9_]*$"))
                        variables.Add(new PlcVariable(n, type, section));
                }
            }
        }
        return new PlcDeclarationInfo(kind, name, extends, returnType, variables);
    }

    /// <summary>The element type of an array type, the referenced type of a pointer or reference, or the type itself.</summary>
    public static string BaseType(string type)
    {
        var t = type.Trim();
        var of = Regex.Match(t, @"^ARRAY\s*\[.*\]\s*OF\s+(.+)$", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        if (of.Success)
            return BaseType(of.Groups[1].Value);
        var to = Regex.Match(t, @"^(POINTER|REFERENCE)\s+TO\s+(.+)$", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        return to.Success ? BaseType(to.Groups[2].Value) : t;
    }

    private static string CleanType(string type)
    {
        var t = Regex.Replace(type, @"\s+", " ").Trim();
        // An instance with initial values, FB_X(a := 1), is of type FB_X; STRING(80) keeps its length.
        var paren = t.IndexOf('(');
        if (paren > 0 && !Regex.IsMatch(t, @"^W?STRING\s*\(", RegexOptions.IgnoreCase))
            t = t[..paren].Trim();
        return t;
    }

    /// <summary>The colon between names and type: the first ':' that is not part of ':='.</summary>
    private static int TypeColon(string statement)
    {
        for (var i = 0; i < statement.Length; i++)
        {
            if (statement[i] == ':' && (i + 1 >= statement.Length || statement[i + 1] != '='))
                return i;
        }
        return -1;
    }

    private static int IndexOfTopLevel(string text, string token)
    {
        var depth = 0;
        for (var i = 0; i < text.Length; i++)
        {
            switch (text[i])
            {
                case '(' or '[': depth++; break;
                case ')' or ']': depth--; break;
                case '\'' or '"':
                    var quote = text[i];
                    i++;
                    while (i < text.Length && text[i] != quote) i++;
                    break;
            }
            if (depth == 0 && string.CompareOrdinal(text, i, token, 0, token.Length) == 0)
                return i;
        }
        return -1;
    }

    private static IEnumerable<string> SplitStatements(string body)
    {
        var current = new StringBuilder();
        var depth = 0;
        for (var i = 0; i < body.Length; i++)
        {
            var c = body[i];
            if (c is '\'' or '"')
            {
                var quote = c;
                current.Append(c);
                i++;
                while (i < body.Length && body[i] != quote) current.Append(body[i++]);
                if (i < body.Length) current.Append(body[i]);
                continue;
            }
            if (c is '(' or '[') depth++;
            if (c is ')' or ']') depth--;
            if (c == ';' && depth <= 0)
            {
                if (current.ToString().Trim() is { Length: > 0 } s)
                    yield return s;
                current.Clear();
                continue;
            }
            current.Append(c);
        }
        if (current.ToString().Trim() is { Length: > 0 } last)
            yield return last;
    }

    /// <summary>Removes (* *) and /* */ comments (nested), // line comments and {pragmas}, keeping strings.</summary>
    internal static string StripComments(string text)
    {
        var result = new StringBuilder(text.Length);
        var depth = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            var next = i + 1 < text.Length ? text[i + 1] : '\0';
            if (depth == 0 && c is '\'' or '"')
            {
                var quote = c;
                result.Append(c);
                i++;
                while (i < text.Length && text[i] != quote) result.Append(text[i++]);
                if (i < text.Length) result.Append(text[i]);
                continue;
            }
            if ((c == '(' && next == '*') || (c == '/' && next == '*'))
            {
                depth++;
                i++;
                continue;
            }
            if (depth > 0 && ((c == '*' && next == ')') || (c == '*' && next == '/')))
            {
                depth--;
                i++;
                if (depth == 0) result.Append(' ');
                continue;
            }
            if (depth > 0)
                continue;
            if (c == '/' && next == '/')
            {
                while (i < text.Length && text[i] != '\n') i++;
                result.Append('\n');
                continue;
            }
            if (c == '{')
            {
                while (i < text.Length && text[i] != '}') i++;
                result.Append(' ');
                continue;
            }
            result.Append(c);
        }
        return result.ToString();
    }
}
