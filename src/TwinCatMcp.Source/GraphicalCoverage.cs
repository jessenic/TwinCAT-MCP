using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace TwinCatMcp.Source;

/// <summary>A rendered graphical body: the ST-like text and what the text does not show.</summary>
/// <param name="Text">The view, ending with a <c>(* NOT RENDERED: ... *)</c> footer when some stored value is not shown.</param>
/// <param name="NotRenderedCount">How many stored values with a meaning are not shown in the text.</param>
/// <param name="NotRendered">The footer entries, one per field, value and network (or CFC element).</param>
public sealed record GraphicalView(string Text, int NotRenderedCount, IReadOnlyList<string> NotRendered);

/// <summary>
/// Reads archive values for a renderer and remembers each value it read. After rendering, every value that has a
/// meaning (not layout, identity or a cached copy of the declaration) and was not read is listed, so a change
/// the view does not show is still visible in its footer.
/// </summary>
internal sealed class ArchiveReader
{
    private readonly HashSet<XElement> _read = new(ReferenceEqualityComparer.Instance);

    public void Mark(XElement? value)
    {
        if (value is not null)
            _read.Add(value);
    }

    public bool WasRead(XElement value) => _read.Contains(value);

    public static XElement? Obj(XElement? o, string name) => o?.Elements("o").FirstOrDefault(e => (string?)e.Attribute("n") == name);

    /// <summary>The list element (l2 or a) with this name, or null (also when the field is stored as null).</summary>
    public static XElement? ListElement(XElement? o, string name)
        => o?.Elements().FirstOrDefault(e => e.Name.LocalName is "l2" or "a" && (string?)e.Attribute("n") == name);

    public static IEnumerable<XElement> List(XElement? o, string name) => ListElement(o, name)?.Elements() ?? [];

    /// <summary>A field value with its outer quotes removed; marks it as read.</summary>
    public string? Val(XElement? o, string name)
    {
        var v = o?.Elements("v").FirstOrDefault(e => (string?)e.Attribute("n") == name);
        if (v is null)
            return null;
        Mark(v);
        return Unquote(v.Value);
    }

    /// <summary>A field value without marking it (for Ids and other identity fields).</summary>
    public static string? Raw(XElement? o, string name)
        => o?.Elements("v").FirstOrDefault(e => (string?)e.Attribute("n") == name) is { } v ? Unquote(v.Value) : null;

    /// <summary>The string items of a list (ParamList names and the like); marks each.</summary>
    public List<string> Items(XElement? o, string name)
    {
        var items = new List<string>();
        foreach (var item in List(o, name))
        {
            if (item.Name != "v")
            {
                items.Add("");
                continue;
            }
            Mark(item);
            items.Add(Unquote(item.Value));
        }
        return items;
    }

    /// <summary>The Flags value of a Flags object (the object itself, not its owner); marks it.</summary>
    public int FlagsValue(XElement? flagsObject)
        => int.TryParse(Val(flagsObject, "Flags"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var f) ? f : 0;

    /// <summary>The Flags value of an operand, box or assignment (its "Flags" child object).</summary>
    public int FlagsOf(XElement? o) => FlagsValue(Obj(o, "Flags"));

    /// <summary>Strips one pair of outer double quotes; inner characters are kept as stored.</summary>
    public static string Unquote(string value)
        => value.Length >= 2 && value[0] == '"' && value[^1] == '"' ? value[1..^1] : value;

    /// <summary>An element's archive type: its own t, or the cet of the list holding it, or the element name.</summary>
    public static string TypeOf(XElement e)
        => (string?)e.Attribute("t") ?? (string?)e.Parent?.Attribute("cet") ?? e.Name.LocalName;
}

/// <summary>Which stored values the views leave out on purpose, and the footer listing everything else not shown.</summary>
public static class GraphicalCoverage
{
    // Layout, identity and validity bookkeeping: never shown, never listed.
    private static readonly HashSet<string> IgnoredFieldNames = new(StringComparer.Ordinal)
    {
        "Id", "Bounds", "PageArea", "OwningPageId", "ElementGroupId", "Fixed", "Extensible", "ContainsExtensibleInputs",
        "IsExtensiblePin", "Modifiable", "AutoSizeCanvas", "CanvasWidth", "CanvasHeight", "FBDValid", "ILValid",
        "ValidIds", "BranchCounter",
        // Reported as ImplementationLanguage (FBD or LD), not in the view.
        "DefaultViewMode",
    };

    // Cached copies of the declaration (type, comment, address of a variable) and derived values.
    private static readonly HashSet<string> IgnoredFields = new(StringComparer.Ordinal)
    {
        "Operand.Type", "Operand.Comment", "Operand.SymbolComment", "Operand.Address", "Operand.LValue", "Operand.Boolean",
        "Operand.IsInstance", "ParamList.Types",
    };

    private static readonly HashSet<string> IgnoredSubtrees = new(StringComparer.Ordinal) { "RoutingPathTable", "TypeList" };

    // Values that mean "nothing set": an unread field holding one of them changes nothing.
    private static readonly HashSet<string> DefaultValues = new(StringComparer.Ordinal) { "", "\"\"", "false", "0", "None", "-1L" };

    private const int MaxEntries = 25;

    /// <summary>
    /// Whether a stored value (a &lt;v&gt; element) is layout, identity or a cached copy that no view shows. Every other
    /// value is either shown in a view or listed in its NOT RENDERED footer.
    /// </summary>
    public static bool IsIgnored(XElement value)
    {
        if (value.Ancestors("o").Any(a => IgnoredSubtrees.Contains((string?)a.Attribute("n") ?? "")))
            return true;
        var (_, field, own) = FieldOf(value);
        return IgnoredFieldNames.Contains(own) || IgnoredFields.Contains(field);
    }

    /// <summary>The name a footer uses for a stored value: owner type and field, e.g. BoxTreeAssign.Flags.</summary>
    public static string FieldName(XElement value) => FieldOf(value).Field;

    private static (XElement? Owner, string Field, string Own) FieldOf(XElement value)
    {
        var parent = value.Parent;
        string field;
        XElement? owner;
        if (parent is not null && parent.Name.LocalName is "l2" or "a")
        {
            field = (string?)parent.Attribute("n") ?? "?";
            owner = parent.Parent;
        }
        else
        {
            field = (string?)value.Attribute("n") ?? "?";
            owner = parent;
        }
        var own = (string?)value.Attribute("n") ?? field;

        // A Flags object belongs to the box, operand or pin that holds it: name it after its holder.
        if (owner is not null && OwnerType(owner) == "Flags")
        {
            var holderField = (string?)owner.Attribute("n") ?? (string?)owner.Parent?.Attribute("n") ?? "Flags";
            field = own == "Flags" ? holderField : $"{holderField}.{own}";
            owner = owner.Parent is { } p && p.Name.LocalName is "l2" or "a" ? p.Parent : owner.Parent;
        }
        return (owner, owner is null ? field : $"{OwnerType(owner)}.{field}", own);
    }

    private static string OwnerType(XElement o)
    {
        if ((string?)o.Attribute("t") is { } t) return t;
        if ((string?)o.Parent?.Attribute("cet") is { } cet) return cet;
        // Untyped list items: an operand in an output list, or named after the list.
        if (o.Elements("v").Any(v => (string?)v.Attribute("n") == "Operand")) return "Operand";
        return (string?)o.Parent?.Attribute("n") ?? o.Name.LocalName;
    }

    internal static GraphicalView Finish(string text, XElement data, ArchiveReader reader, Func<XElement, string?> locate)
    {
        var groups = new Dictionary<string, int>(StringComparer.Ordinal);
        var order = new List<string>();
        var count = 0;
        foreach (var value in data.DescendantsAndSelf("v"))
        {
            if (reader.WasRead(value) || DefaultValues.Contains(value.Value.Trim()) || IsIgnored(value))
                continue;
            count++;
            var shown = value.Value.Trim();
            if (shown.Length > 40) shown = shown[..40] + "...";
            var where = locate(value);
            var key = $"{FieldName(value)}={shown}{(where is null ? "" : " in " + where)}";
            if (groups.TryAdd(key, 1)) order.Add(key);
            else groups[key]++;
        }

        if (count == 0)
            return new GraphicalView(text, 0, []);
        var entries = order.Select(k => $"{groups[k]} x {k}").ToList();
        var footer = new StringBuilder("(* NOT RENDERED: ");
        footer.Append(string.Join("; ", entries.Take(MaxEntries)));
        if (entries.Count > MaxEntries)
            footer.Append($"; and {entries.Count - MaxEntries} more");
        footer.Append(" *)");
        return new GraphicalView(text.TrimEnd() + Environment.NewLine + footer + Environment.NewLine, count, entries);
    }
}

/// <summary>
/// Whether a piece of ST-like text needs parentheses next to an operator: identifier paths, literals, calls and
/// fully parenthesised text do not. Comments are ignored for the decision.
/// </summary>
internal static class StAtom
{
    public const string Open = "<open>";

    private static readonly Regex Comment = new(@"\(\*.*?\*\)", RegexOptions.Singleline | RegexOptions.CultureInvariant);
    private static readonly Regex Path = new(@"^[A-Za-z_]\w*(\s*(\.\s*[A-Za-z_]\w*|\[[^\[\]]*\]|\^))*$", RegexOptions.CultureInvariant);
    private static readonly Regex Literal = new(
        @"^([+-]?\d[\d_]*(\.[\d_]+)?([eE][+-]?\d+)?|TRUE|FALSE|\d+#[0-9A-Fa-f_]+|[A-Za-z_][\w.]*#[\w.:+\-]+|'(?:[^'$]|\$.)*'|""(?:[^""$]|\$.)*"")$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    public static bool Is(string text)
    {
        var t = Comment.Replace(text, "").Trim();
        if (t.Length == 0 || t == Open)
            return true;
        if (Path.IsMatch(t) || Literal.IsMatch(t))
            return true;
        if (t[^1] != ')')
            return false;
        var open = MatchingOpen(t);
        return open == 0 || (open > 0 && Path.IsMatch(t[..open].TrimEnd()));
    }

    /// <summary>The text as an operand of a binary operator: unary NOT of an atom binds tighter, so it needs no parentheses.</summary>
    public static string Operand(string text)
    {
        if (Is(text)) return text;
        if (text.StartsWith("NOT ", StringComparison.Ordinal) && Is(text[4..])) return text;
        return $"({text})";
    }

    private static int MatchingOpen(string t)
    {
        var stack = new Stack<int>();
        var last = -1;
        for (var i = 0; i < t.Length; i++)
        {
            var c = t[i];
            if (c is '\'' or '"')
            {
                var j = i + 1;
                while (j < t.Length && t[j] != c) j += t[j] == '$' ? 2 : 1;
                i = j;
                continue;
            }
            if (c == '(') stack.Push(i);
            else if (c == ')')
            {
                if (stack.Count == 0) return -1;
                last = stack.Pop();
                if (i == t.Length - 1) return last;
            }
        }
        return -1;
    }
}

/// <summary>
/// The meaning of the Flags bits of FBD/LD operands, box inputs (InputFlags), box and assignment nodes and coils.
/// Bit 1 negates; bit 2 makes a coil set (2) or reset (3); bits 16 and 32 are edge detection. Which of 16 and 32
/// is the rising edge has not been confirmed against XAE yet: <see cref="RisingEdgeBit"/> is the one constant to
/// change, and until <see cref="EdgeMeaningVerified"/> is true every edge in a view carries a marker.
/// </summary>
public static class NwlFlags
{
    public const int Negated = 1;
    public const int Storage = 2;
    /// <summary>The bit read as a rising edge. Change to 32 if the probes show the opposite.</summary>
    public const int RisingEdgeBit = 16;
    public const int FallingEdgeBit = 48 - RisingEdgeBit;
    /// <summary>Set to true once the probes confirm the edge bits; the views then drop the marker.</summary>
    public const bool EdgeMeaningVerified = false;
    public const string Unverified = " (* meaning unverified *)";

    private const int InputBits = Negated | 16 | 32;
    private const int StoreBits = InputBits | Storage;

    private static string Unknown(int flags, int known) => (flags & ~known) is var u and not 0 ? $" (* UNKNOWN FLAGS {u} *)" : "";

    private static string Edge(string value, int flags)
    {
        var marker = EdgeMeaningVerified ? "" : Unverified;
        if ((flags & RisingEdgeBit) != 0) value = $"R_EDGE({value}){marker}";
        if ((flags & FallingEdgeBit) != 0) value = $"F_EDGE({value}){marker}";
        return value;
    }

    /// <summary>
    /// A value read through flags: an operand (<paramref name="parenthesize"/> false gives <c>NOT x</c>), a box input,
    /// or the output of a box or assignment node (<c>NOT (...)</c>).
    /// </summary>
    public static string Input(string value, int flags, bool parenthesize)
    {
        if (flags == 0)
            return value;
        var v = Edge(value, flags);
        if ((flags & Negated) != 0)
            v = parenthesize || !StAtom.Is(v) ? $"NOT ({v})" : $"NOT {v}";
        return v + Unknown(flags, InputBits);
    }

    /// <summary>
    /// A value stored in a variable (a coil, a coil in the middle of a network, a box output written to a
    /// variable): <c>:=</c>, <c>:= NOT</c>, <c>S=</c> (2) or <c>R=</c> (3), checked against PLCopen exports, which show
    /// the same coils as storage="set" / storage="reset".
    /// </summary>
    public static string Store(string name, int flags, string value)
    {
        var v = Edge(value, flags);
        var line = (flags & Storage) != 0
            ? (flags & Negated) != 0 ? $"{name} R= {v};" : $"{name} S= {v};"
            : (flags & Negated) != 0 ? $"{name} := NOT ({v});"
            : $"{name} := {v};";
        return line + Unknown(flags, StoreBits);
    }
}
