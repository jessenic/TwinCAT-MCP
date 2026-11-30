namespace TwinCatMcp.Hmi.Markup;

/// <summary>What a binding marker refers to.</summary>
public enum HmiBindingKind
{
    /// <summary><c>%s%PLC1.MAIN.x%/s%</c>: a server symbol (ADS, PLC, server extensions).</summary>
    ServerSymbol,
    /// <summary><c>%i%Name%/i%</c>: an internal (client-side) symbol from tchmiconfig.json.</summary>
    InternalSymbol,
    /// <summary><c>%pp%Name%/pp%</c>: a user control parameter, only valid inside a .usercontrol.</summary>
    Parameter,
    /// <summary><c>%ctrl%Id::Property%/ctrl%</c> or <c>%ctrl%Id%/ctrl%</c>: another control or one of its attributes.</summary>
    Control,
    /// <summary><c>%ctx%owner::Id|...%/ctx%</c>: the event context of a trigger.</summary>
    Context,
    /// <summary><c>%f%expression%/f%</c>: a function expression; JavaScript-like text that may nest other bindings.</summary>
    Function,
    /// <summary><c>%tr%Control::Type::Property%/tr%</c>: a value from the active theme.</summary>
    ThemedResource,
    /// <summary><c>%l%Key%/l%</c>: a localized text.</summary>
    Localization,
    /// <summary>A <c>%x%...%/x%</c> pair with a marker this code does not know; kept so that nothing is lost.</summary>
    Unknown,
}

/// <summary>
/// One binding found in a value. <see cref="Span"/> is relative to the string given to <see cref="HmiBindings.Extract"/>
/// (for an attribute that is the decoded <see cref="HmiAttribute.Value"/>). Nested bindings are in <see cref="Children"/>.
/// </summary>
public sealed record HmiBinding(HmiBindingKind Kind, string Marker, string Text, string Expression, HmiTextSpan Span, int Depth, IReadOnlyList<HmiBinding> Children)
{
    /// <summary>
    /// The expression without its "|Option=Value" modifiers: "PLC1.MAIN.x" for <c>%s%PLC1.MAIN.x|BindingMode=TwoWay%/s%</c>.
    /// A function expression is returned whole, because '|' is JavaScript's "or" there.
    /// </summary>
    public string Path => Kind == HmiBindingKind.Function ? Expression : SplitOptions().Path;

    /// <summary>The "|Name=Value" modifiers, e.g. BindingMode=TwoWay, BindingEvent=onTextChanged, Interval=10.</summary>
    public IReadOnlyDictionary<string, string> Options => Kind == HmiBindingKind.Function ? new Dictionary<string, string>() : SplitOptions().Options;

    /// <summary>"ContentRegion" for <c>%ctrl%ContentRegion::TargetContent%/ctrl%</c>, "owner" for a context binding; null for other kinds.</summary>
    public string? ControlId => Kind is HmiBindingKind.Control or HmiBindingKind.Context ? SplitMember().Target : null;

    /// <summary>"TargetContent" for <c>%ctrl%ContentRegion::TargetContent%/ctrl%</c>; null when the binding names the control itself.</summary>
    public string? Member => Kind is HmiBindingKind.Control or HmiBindingKind.Context ? SplitMember().Member : null;

    private (string Path, Dictionary<string, string> Options) SplitOptions()
    {
        var parts = Expression.Split('|');
        var options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in parts.Skip(1))
        {
            var eq = part.IndexOf('=');
            if (eq > 0)
                options[part[..eq].Trim()] = part[(eq + 1)..].Trim();
            else if (part.Length > 0)
                options[part.Trim()] = "";
        }
        return (parts[0], options);
    }

    private (string Target, string? Member) SplitMember()
    {
        var path = Path;
        var separator = path.IndexOf("::", StringComparison.Ordinal);
        return separator < 0 ? (path, null) : (path[..separator], path[(separator + 2)..]);
    }
}

/// <summary>
/// Finds binding expressions in attribute values, trigger JSON and function expressions. The syntax is
/// <c>%marker%expression%/marker%</c>; markers nest (<c>%f%Fn(%s%X%/s%)%/f%</c>) and the same marker may nest in
/// itself, so closing markers are matched by depth. A '%' that does not start a closed marker is plain text: values
/// such as "100%" or the URL-encoded "STRING%2880%29" in a valueType are not bindings.
/// </summary>
public static class HmiBindings
{
    private static readonly Dictionary<string, HmiBindingKind> Kinds = new(StringComparer.Ordinal)
    {
        ["s"] = HmiBindingKind.ServerSymbol,
        ["i"] = HmiBindingKind.InternalSymbol,
        ["pp"] = HmiBindingKind.Parameter,
        ["ctrl"] = HmiBindingKind.Control,
        ["ctx"] = HmiBindingKind.Context,
        ["f"] = HmiBindingKind.Function,
        ["tr"] = HmiBindingKind.ThemedResource,
        ["l"] = HmiBindingKind.Localization,
    };

    /// <summary>All bindings in the value, nested ones included, in document order (an outer binding before its children).</summary>
    public static IReadOnlyList<HmiBinding> Extract(string? value)
    {
        var all = new List<HmiBinding>();
        void Add(IEnumerable<HmiBinding> bindings)
        {
            foreach (var binding in bindings)
            {
                all.Add(binding);
                Add(binding.Children);
            }
        }
        Add(ExtractTopLevel(value));
        return all;
    }

    /// <summary>Only the outermost bindings; their nested bindings are in <see cref="HmiBinding.Children"/>.</summary>
    public static IReadOnlyList<HmiBinding> ExtractTopLevel(string? value)
        => string.IsNullOrEmpty(value) || !value.Contains('%') ? [] : Scan(value, 0, value.Length, 0);

    /// <summary>True when the whole value is exactly one binding, e.g. "%s%PLC1.MAIN.x%/s%".</summary>
    public static bool IsSingleBinding(string? value, out HmiBinding binding)
    {
        var top = ExtractTopLevel(value);
        binding = top.Count == 1 ? top[0] : null!;
        return top.Count == 1 && binding.Span.Start == 0 && binding.Span.Length == value!.Length;
    }

    private static List<HmiBinding> Scan(string value, int start, int end, int depth)
    {
        var result = new List<HmiBinding>();
        // Markers with no closing marker anywhere in the range are skipped without searching again, so text full of
        // '%x%' look-alikes (scripts, format strings) stays linear instead of searching to the end for every one.
        var unclosed = new HashSet<string>(StringComparer.Ordinal);
        var i = start;
        while (i < end)
        {
            var open = value.IndexOf('%', i, end - i);
            if (open < 0)
                break;
            var marker = ReadMarker(value, open, end);
            if (marker is null || unclosed.Contains(marker))
            {
                i = open + 1;
                continue;
            }
            var innerStart = open + marker.Length + 2;
            var close = FindClose(value, marker, innerStart, end);
            if (close < 0)
            {
                if (value.IndexOf("%/" + marker + "%", innerStart, end - innerStart, StringComparison.Ordinal) < 0)
                    unclosed.Add(marker);
                i = open + 1;
                continue;
            }
            var closeEnd = close + marker.Length + 3;
            var span = HmiTextSpan.FromBounds(open, closeEnd);
            var kind = Kinds.TryGetValue(marker, out var known) ? known : HmiBindingKind.Unknown;
            result.Add(new HmiBinding(kind, marker, span.Slice(value), value[innerStart..close], span, depth,
                Scan(value, innerStart, close, depth + 1)));
            i = closeEnd;
        }
        return result;
    }

    /// <summary>"s" for "%s%" at <paramref name="at"/>: a letter followed by letters or digits, between two '%'.</summary>
    private static string? ReadMarker(string value, int at, int end)
    {
        var i = at + 1;
        if (i >= end || !char.IsAsciiLetter(value[i]))
            return null;
        while (i < end && char.IsAsciiLetterOrDigit(value[i]))
            i++;
        return i < end && value[i] == '%' ? value[(at + 1)..i] : null;
    }

    /// <summary>Index of the "%/marker%" that closes the marker opened before <paramref name="from"/>, or -1.</summary>
    private static int FindClose(string value, string marker, int from, int end)
    {
        var opening = "%" + marker + "%";
        var closing = "%/" + marker + "%";
        var depth = 0;
        var i = from;
        while (i < end)
        {
            var next = value.IndexOf('%', i, end - i);
            if (next < 0)
                return -1;
            if (next + closing.Length <= end && string.CompareOrdinal(value, next, closing, 0, closing.Length) == 0)
            {
                if (depth == 0)
                    return next;
                depth--;
                i = next + closing.Length;
                continue;
            }
            if (next + opening.Length <= end && string.CompareOrdinal(value, next, opening, 0, opening.Length) == 0)
            {
                depth++;
                i = next + opening.Length;
                continue;
            }
            i = next + 1;
        }
        return -1;
    }
}
