using System.Globalization;
using System.Text;

namespace TwinCatMcp.Hmi.Files;

/// <summary>A JSON value in a text, with the span it occupies (start inclusive, end exclusive).</summary>
public abstract class HmiJsonNode
{
    public int Start { get; internal set; }
    public int End { get; internal set; }

    /// <summary>Nesting depth: 0 for the root value, 1 for its members, and so on.</summary>
    public int Depth { get; internal set; }
}

/// <summary>A string, number, true, false or null, kept as its raw text.</summary>
public sealed class HmiJsonScalar : HmiJsonNode
{
    public required string Raw { get; init; }

    /// <summary>The decoded string for a JSON string, else null.</summary>
    public string? StringValue { get; init; }
}

/// <summary>One "name": value pair of an object.</summary>
public sealed record HmiJsonMember(string Name, int NameStart, HmiJsonNode Value);

public sealed class HmiJsonObject : HmiJsonNode
{
    public List<HmiJsonMember> Members { get; } = [];

    public HmiJsonNode? this[string name] => Members.FirstOrDefault(m => m.Name == name)?.Value;
}

public sealed class HmiJsonArray : HmiJsonNode
{
    public List<HmiJsonNode> Items { get; } = [];
}

/// <summary>
/// A JSON document parsed with the position of every value, so it can be changed by span edits that leave every
/// other byte as it was: property order, indentation, line breaks and the missing final newline TE2000 writes.
/// Used in Files mode for tchmiconfig.json and the server extension configs of a scratch copy. Comments (// and
/// /* */) and trailing commas are tolerated as TE2000 tolerates them. Text values are never logged or returned
/// by this class.
/// </summary>
public sealed class HmiJsonText
{
    private HmiJsonText(string text, HmiJsonNode root)
    {
        Text = text;
        Root = root;
    }

    public string Text { get; }
    public HmiJsonNode Root { get; }

    /// <summary>The file's line break: CRLF when the text has one, else LF.</summary>
    public string NewLine => Text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : Text.Contains('\n') ? "\n" : "\r\n";

    /// <summary>
    /// The indentation unit: the leading whitespace of the first indented line inside the root (two spaces for
    /// TE2000 files, which the IDE writes with Newtonsoft's indented format).
    /// </summary>
    public string IndentUnit
    {
        get
        {
            foreach (var line in Text.Split('\n').Skip(1))
            {
                var trimmed = line.TrimEnd('\r');
                var width = trimmed.Length - trimmed.TrimStart(' ', '\t').Length;
                if (width > 0 && trimmed.Trim().Length > 0)
                    return trimmed[..width];
            }
            return "  ";
        }
    }

    /// <exception cref="FormatException">The text is not JSON.</exception>
    public static HmiJsonText Parse(string text)
    {
        var parser = new Parser(text);
        parser.SkipTrivia();
        var root = parser.ParseValue(0);
        parser.SkipTrivia();
        if (parser.Position < text.Length)
            throw new FormatException($"Unexpected text after the JSON value at offset {parser.Position}.");
        return new HmiJsonText(text, root);
    }

    /// <summary>The value at a path of property names (objects) and indexes (arrays), or null.</summary>
    public HmiJsonNode? Find(params object[] path)
    {
        HmiJsonNode? node = Root;
        foreach (var step in path)
        {
            node = (node, step) switch
            {
                (HmiJsonObject o, string name) => o[name],
                (HmiJsonArray a, int index) when index >= 0 && index < a.Items.Count => a.Items[index],
                _ => null,
            };
            if (node is null)
                return null;
        }
        return node;
    }

    /// <summary>Applies non-overlapping edits (any order) and returns the new text.</summary>
    public static string Apply(string text, IEnumerable<(int Start, int Length, string NewText)> edits)
    {
        var builder = new StringBuilder(text);
        var last = int.MaxValue;
        foreach (var edit in edits.OrderByDescending(e => e.Start).ThenByDescending(e => e.Length))
        {
            if (edit.Start + edit.Length > last)
                throw new InvalidOperationException("Overlapping JSON edits.");
            builder.Remove(edit.Start, edit.Length).Insert(edit.Start, edit.NewText);
            last = edit.Start;
        }
        return builder.ToString();
    }

    /// <summary>The edit that replaces a value's text.</summary>
    public static (int, int, string) Replace(HmiJsonNode node, string newRaw) => (node.Start, node.End - node.Start, newRaw);

    /// <summary>
    /// The edit that inserts <paramref name="value"/> (a JSON value, rendered in this file's style) into an array
    /// at <paramref name="index"/>, as Newtonsoft's indented writer lays out a multi-line array: one element per
    /// line at one indent deeper than the array's own line.
    /// </summary>
    public (int, int, string) InsertIntoArray(HmiJsonArray array, int index, object? value)
        => InsertRawIntoArray(array, index, Render(value, array.Depth + 1, IndentUnit, NewLine));

    /// <summary>
    /// Like <see cref="InsertIntoArray"/>, with the element's text given as it is (for an element moved within the
    /// same array, whose text already has this array's indentation).
    /// </summary>
    public (int, int, string) InsertRawIntoArray(HmiJsonArray array, int index, string rendered)
    {
        var nl = NewLine;
        var unit = IndentUnit;
        var inner = string.Concat(Enumerable.Repeat(unit, array.Depth + 1));
        if (array.Items.Count == 0)
        {
            var outer = string.Concat(Enumerable.Repeat(unit, array.Depth));
            return (array.Start, array.End - array.Start, "[" + nl + inner + rendered + nl + outer + "]");
        }
        if (index < array.Items.Count)
            return (array.Items[index].Start, 0, rendered + "," + nl + inner);
        var lastItem = array.Items[^1];
        return (lastItem.End, 0, "," + nl + inner + rendered);
    }

    /// <summary>
    /// The edit that removes the element at <paramref name="index"/> from an array, as Newtonsoft writes the array
    /// without it: the element and the separator before it (after it, for the first element) go, and an array left
    /// empty becomes <c>[]</c>.
    /// </summary>
    public static (int, int, string) RemoveFromArray(HmiJsonArray array, int index)
    {
        if (index < 0 || index >= array.Items.Count)
            throw new ArgumentOutOfRangeException(nameof(index));
        if (array.Items.Count == 1)
            return (array.Start, array.End - array.Start, "[]");
        if (index == 0)
            return (array.Items[0].Start, array.Items[1].Start - array.Items[0].Start, "");
        var previous = array.Items[index - 1];
        return (previous.End, array.Items[index].End - previous.End, "");
    }

    /// <summary>
    /// Renders a value as Newtonsoft's indented JSON at <paramref name="depth"/>: objects as ordered
    /// (name, value) lists (an <see cref="IEnumerable{T}"/> of <see cref="KeyValuePair{TKey,TValue}"/>), strings,
    /// booleans, numbers and null.
    /// </summary>
    public static string Render(object? value, int depth, string unit, string newLine)
    {
        switch (value)
        {
            case null: return "null";
            case bool b: return b ? "true" : "false";
            case string s: return Quote(s);
            case int or long or double or decimal:
                return Convert.ToString(value, CultureInfo.InvariantCulture)!;
            case IEnumerable<KeyValuePair<string, object?>> members:
            {
                var list = members.ToList();
                if (list.Count == 0)
                    return "{}";
                var inner = string.Concat(Enumerable.Repeat(unit, depth + 1));
                var outer = string.Concat(Enumerable.Repeat(unit, depth));
                return "{" + newLine + string.Join("," + newLine, list.Select(m => inner + Quote(m.Key) + ": " + Render(m.Value, depth + 1, unit, newLine)))
                       + newLine + outer + "}";
            }
            case System.Collections.IEnumerable items:
            {
                var list = items.Cast<object?>().ToList();
                if (list.Count == 0)
                    return "[]";
                var inner = string.Concat(Enumerable.Repeat(unit, depth + 1));
                var outer = string.Concat(Enumerable.Repeat(unit, depth));
                return "[" + newLine + string.Join("," + newLine, list.Select(i => inner + Render(i, depth + 1, unit, newLine))) + newLine + outer + "]";
            }
            default:
                throw new ArgumentException($"Cannot render a {value.GetType().Name} as JSON.");
        }
    }

    /// <summary>A JSON string literal as Newtonsoft writes it by default (only the required escapes, non-ASCII kept).</summary>
    public static string Quote(string value)
    {
        var builder = new StringBuilder(value.Length + 2).Append('"');
        foreach (var c in value)
        {
            switch (c)
            {
                case '"': builder.Append("\\\""); break;
                case '\\': builder.Append("\\\\"); break;
                case '\n': builder.Append("\\n"); break;
                case '\r': builder.Append("\\r"); break;
                case '\t': builder.Append("\\t"); break;
                case '\b': builder.Append("\\b"); break;
                case '\f': builder.Append("\\f"); break;
                default:
                    if (c < 0x20)
                        builder.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    else
                        builder.Append(c);
                    break;
            }
        }
        return builder.Append('"').ToString();
    }

    private sealed class Parser(string text)
    {
        public int Position;

        public void SkipTrivia()
        {
            while (Position < text.Length)
            {
                var c = text[Position];
                if (char.IsWhiteSpace(c) || c == '﻿')
                {
                    Position++;
                }
                else if (c == '/' && Position + 1 < text.Length && text[Position + 1] == '/')
                {
                    while (Position < text.Length && text[Position] != '\n')
                        Position++;
                }
                else if (c == '/' && Position + 1 < text.Length && text[Position + 1] == '*')
                {
                    var end = text.IndexOf("*/", Position + 2, StringComparison.Ordinal);
                    Position = end < 0 ? throw new FormatException("Unterminated comment.") : end + 2;
                }
                else
                {
                    return;
                }
            }
        }

        public HmiJsonNode ParseValue(int depth)
        {
            if (depth > 256)
                throw new FormatException("JSON nested too deeply.");
            if (Position >= text.Length)
                throw new FormatException("Unexpected end of JSON.");
            var start = Position;
            switch (text[Position])
            {
                case '{':
                {
                    var node = new HmiJsonObject { Start = start, Depth = depth };
                    Position++;
                    SkipTrivia();
                    while (true)
                    {
                        if (Expect('}'))
                            break;
                        var nameStart = Position;
                        var name = ParseString();
                        SkipTrivia();
                        if (!Expect(':'))
                            throw new FormatException($"Expected ':' at offset {Position}.");
                        SkipTrivia();
                        var value = ParseValue(depth + 1);
                        node.Members.Add(new HmiJsonMember(name, nameStart, value));
                        SkipTrivia();
                        if (Expect(','))
                        {
                            SkipTrivia();
                            continue;
                        }
                        if (Expect('}'))
                            break;
                        throw new FormatException($"Expected ',' or '}}' at offset {Position}.");
                    }
                    node.End = Position;
                    return node;
                }
                case '[':
                {
                    var node = new HmiJsonArray { Start = start, Depth = depth };
                    Position++;
                    SkipTrivia();
                    while (true)
                    {
                        if (Expect(']'))
                            break;
                        node.Items.Add(ParseValue(depth + 1));
                        SkipTrivia();
                        if (Expect(','))
                        {
                            SkipTrivia();
                            continue;
                        }
                        if (Expect(']'))
                            break;
                        throw new FormatException($"Expected ',' or ']' at offset {Position}.");
                    }
                    node.End = Position;
                    return node;
                }
                case '"':
                {
                    var value = ParseString();
                    return new HmiJsonScalar { Start = start, End = Position, Depth = depth, Raw = text[start..Position], StringValue = value };
                }
                default:
                {
                    while (Position < text.Length && (char.IsLetterOrDigit(text[Position]) || text[Position] is '-' or '+' or '.'))
                        Position++;
                    if (Position == start)
                        throw new FormatException($"Unexpected character at offset {start}.");
                    var raw = text[start..Position];
                    if (raw is not ("true" or "false" or "null") && !double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
                        throw new FormatException($"Unexpected token at offset {start}.");
                    return new HmiJsonScalar { Start = start, End = Position, Depth = depth, Raw = raw };
                }
            }
        }

        private bool Expect(char c)
        {
            if (Position < text.Length && text[Position] == c)
            {
                Position++;
                return true;
            }
            return false;
        }

        private string ParseString()
        {
            if (!Expect('"'))
                throw new FormatException($"Expected a string at offset {Position}.");
            var builder = new StringBuilder();
            while (true)
            {
                if (Position >= text.Length)
                    throw new FormatException("Unterminated string.");
                var c = text[Position++];
                if (c == '"')
                    return builder.ToString();
                if (c != '\\')
                {
                    builder.Append(c);
                    continue;
                }
                if (Position >= text.Length)
                    throw new FormatException("Unterminated escape.");
                var e = text[Position++];
                switch (e)
                {
                    case 'n': builder.Append('\n'); break;
                    case 'r': builder.Append('\r'); break;
                    case 't': builder.Append('\t'); break;
                    case 'b': builder.Append('\b'); break;
                    case 'f': builder.Append('\f'); break;
                    case 'u':
                        if (Position + 4 > text.Length || !int.TryParse(text.AsSpan(Position, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var code))
                            throw new FormatException("Bad \\u escape.");
                        builder.Append((char)code);
                        Position += 4;
                        break;
                    default: builder.Append(e); break;
                }
            }
        }
    }
}
