using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace TwinCatMcp.Hmi.Markup;

/// <summary>Options for <see cref="HmiOutline.Render"/>.</summary>
public sealed record HmiOutlineOptions
{
    /// <summary>Render only this control and its descendants.</summary>
    public string? ControlId { get; init; }

    /// <summary>Levels below the starting control to show (0 = only that control); deeper controls are counted as "(+N)".</summary>
    public int? MaxDepth { get; init; }

    /// <summary>Attribute values longer than this are cut with "…"; a value that is exactly one binding is never cut.</summary>
    public int MaxValueLength { get; init; } = 60;

    /// <summary>
    /// (control type, full attribute name, value) -> true when the value is the type's default and adds nothing.
    /// The control catalog supplies this; without it every non-layout attribute is shown.
    /// </summary>
    public Func<string, string, string, bool>? IsDefault { get; init; }
}

/// <summary>
/// A compact text outline of a page, for reading a page into an agent's context without its markup. One line per
/// control, indented by depth: "id Type &lt;geometry&gt; [row,col]" then the notable attributes and the trigger events
/// with a one-phrase summary of their actions (onPressed→WriteToSymbol(PLC1.MAIN.x=true)). The catalog's defaults
/// can be filtered out.
/// <para>
/// Geometry is what the designer wrote, so that an agent can place a new control next to an existing one: one token
/// per layout attribute that is set, in the order <c>L T R B W H minW maxW minH maxH</c>, e.g.
/// <c>L10 T20 R10 H30 minW50%</c>. Each token is the letter(s) and the value with its unit; px is left out and any
/// other unit (%, factor) follows the number. L/T/R/B are the distances from the parent's left, top, right and
/// bottom edge: a control with both L and R (or T and B) and no W (H) stretches between them. W and H are the
/// width and height; with data-tchmi-width-mode (height-mode) Content or Parent the value is ignored by the
/// framework and the token is <c>WContent</c>/<c>WParent</c> (<c>HContent</c>/<c>HParent</c>) instead. A layout
/// attribute that is not written is not shown (the framework then uses its default: no edge offset, mode Value).
/// A binding is shown as written, followed by its unit when that is not px (<c>L%s%PLC1.X%/s%</c>,
/// <c>W%ctrl%Box::Width%/ctrl%%</c>).
/// </para>
/// <para>
/// A child of a TcHmiGrid always shows its cell as [row,col]: data-tchmi-grid-row-index and grid-column-index
/// default to 0 in TcHmiControl's Description.json (defaultValueInternal), so a missing index is cell 0, not
/// "outside the grid". An index is shown as written, so a bound one stays a binding (<c>[%f%1%/f%,0]</c>).
/// Outside a grid the cell is shown only when an index is written.
/// </para>
/// </summary>
public static class HmiOutline
{
    /// <summary>Attributes the geometry and cell columns say (see the class summary), or that only the designer reads.</summary>
    private static readonly HashSet<string> LayoutAttributes = new(StringComparer.OrdinalIgnoreCase)
    {
        "id", HmiAttributeNames.Type, HmiAttributeNames.Trigger,
        "data-tchmi-left", "data-tchmi-left-unit", "data-tchmi-top", "data-tchmi-top-unit",
        "data-tchmi-right", "data-tchmi-right-unit", "data-tchmi-bottom", "data-tchmi-bottom-unit",
        "data-tchmi-width", "data-tchmi-width-unit", "data-tchmi-height", "data-tchmi-height-unit",
        "data-tchmi-width-mode", "data-tchmi-height-mode",
        "data-tchmi-min-width", "data-tchmi-min-width-unit", "data-tchmi-max-width", "data-tchmi-max-width-unit",
        "data-tchmi-min-height", "data-tchmi-min-height-unit", "data-tchmi-max-height", "data-tchmi-max-height-unit",
        "data-tchmi-grid-row-index", "data-tchmi-grid-column-index",
        "data-tchmi-creator-viewport-width", "data-tchmi-creator-viewport-height",
    };

    /// <summary>
    /// Writer settings for minified JSON. Written with <see cref="Utf8JsonWriter"/> rather than JsonSerializer so the
    /// outline also works in hosts that disable reflection-based serialization (trimmed, AOT or file-based apps).
    /// </summary>
    private static readonly JsonWriterOptions CompactJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, Indented = false };

    public static string Render(HmiMarkupDocument document, HmiOutlineOptions? options = null)
    {
        options ??= new HmiOutlineOptions();
        var start = document.Root;
        if (options.ControlId is { } id)
        {
            start = document.FindById(id) ?? throw new ArgumentException(
                $"'{document.Path ?? "The page"}' has no control '{id}'. Controls: {string.Join(", ", document.Controls.Take(40).Select(c => c.Id))}{(document.Controls.Count > 40 ? ", ..." : "")}.");
        }

        var builder = new StringBuilder();
        var roots = options.ControlId is null ? document.TopLevel : [start];
        foreach (var root in roots)
            Append(builder, root, 0, options);
        return builder.ToString();
    }

    private static void Append(StringBuilder builder, HmiControlNode node, int depth, HmiOutlineOptions options)
    {
        builder.Append(' ', depth * 2).Append(RenderLine(node, options));
        var hidden = options.MaxDepth is { } max && depth >= max;
        if (hidden && node.Children.Count > 0)
            builder.Append(" (+").Append(node.Descendants().Count(n => n.IsControl)).Append(')');
        builder.Append('\n');
        if (hidden)
            return;
        foreach (var child in node.Children)
            Append(builder, child, depth + 1, options);
    }

    /// <summary>One control's line, without indentation.</summary>
    public static string RenderLine(HmiControlNode node, HmiOutlineOptions? options = null)
    {
        options ??= new HmiOutlineOptions();
        var parts = new List<string> { node.Id ?? "(no id)", node.ShortType ?? "<" + node.TagName + ">" };
        if (Geometry(node) is { Length: > 0 } geometry)
            parts.Add(geometry);
        if (Cell(node) is { } cell)
            parts.Add(cell);

        foreach (var attribute in node.Attributes)
        {
            if (LayoutAttributes.Contains(attribute.Name) || !attribute.Name.StartsWith(HmiAttributeNames.Prefix, StringComparison.OrdinalIgnoreCase))
                continue;
            if (options.IsDefault is { } isDefault && node.Type is { } type && isDefault(type, attribute.Name, attribute.Value))
                continue;
            parts.Add(GridTracks(attribute) ?? attribute.ShortName + "=" + FormatValue(attribute, options.MaxValueLength));
        }

        if (node.GetAttribute(HmiAttributeNames.Trigger) is { } trigger)
            parts.AddRange(RenderEvents(node, trigger.Value, options.MaxValueLength));
        return string.Join(' ', parts);
    }

    /// <summary>The layout tokens described in the class summary, e.g. "L0 T438 R0 B0" or "L10 T5 WContent H30 minW100".</summary>
    private static string Geometry(HmiControlNode node) => Geometry(node, includePosition: true);

    /// <summary>
    /// Only the size tokens (W H minW maxW minH maxH) of the outline's geometry, e.g. "W100% HContent" for a user
    /// control's root: the catalog uses it to say how a user control sizes itself in its host.
    /// </summary>
    public static string SizeGeometry(HmiControlNode node) => Geometry(node, includePosition: false);

    private static string Geometry(HmiControlNode node, bool includePosition)
    {
        var parts = new List<string>(6);
        void Add(string label, HmiLength? length)
        {
            // HmiLength.ToString gives a binding without its unit; the unit still applies to the bound number.
            if (length is not null && length.Raw.Trim().Length > 0)
                parts.Add(label + length + (length.Value is null && !length.IsPixels ? length.Unit : ""));
        }

        if (includePosition)
        {
            Add("L", node.Left);
            Add("T", node.Top);
            Add("R", node.Right);
            Add("B", node.Bottom);
        }
        AddSize("W", node.Width, node.WidthMode);
        AddSize("H", node.Height, node.HeightMode);
        Add("minW", node.GetLength("min-width"));
        Add("maxW", node.GetLength("max-width"));
        Add("minH", node.GetLength("min-height"));
        Add("maxH", node.GetLength("max-height"));
        return string.Join(' ', parts);

        void AddSize(string label, HmiLength? length, string? mode)
        {
            if (mode is { Length: > 0 } && !mode.Equals("Value", StringComparison.OrdinalIgnoreCase))
                parts.Add(label + mode);
            else
                Add(label, length);
        }
    }

    /// <summary>
    /// "[row,col]" (see the class summary), or null outside a grid when no index is written. An index is shown as
    /// written: a binding (a 3PointSwitch user control writes grid-row-index="%f%1%/f%") is not cell 0, and the attribute is
    /// otherwise hidden as layout.
    /// </summary>
    private static string? Cell(HmiControlNode node)
    {
        var row = node.GetValue("grid-row-index")?.Trim();
        var column = node.GetValue("grid-column-index")?.Trim();
        if (string.IsNullOrEmpty(row) && string.IsNullOrEmpty(column) && !IsGrid(node.Parent))
            return null;
        return $"[{(string.IsNullOrEmpty(row) ? "0" : row)},{(string.IsNullOrEmpty(column) ? "0" : column)}]";
    }

    /// <summary>TcHmiGrid (System) or a type derived from it by name; a grid places its children in cells.</summary>
    private static bool IsGrid(HmiControlNode? node)
        => node?.Type is { } type && (type == "TcHmi.Controls.System.TcHmiGrid" || type.EndsWith(".TcHmiGrid", StringComparison.Ordinal));

    /// <summary>
    /// A grid's row-options and column-options are layout: "rows=[70,1factor]" says what matters (each track's size
    /// and unit, px omitted) where the JSON takes a dozen lines per track.
    /// </summary>
    private static string? GridTracks(HmiAttribute attribute)
    {
        var (label, size) = attribute.Name.ToLowerInvariant() switch
        {
            "data-tchmi-row-options" => ("rows", "height"),
            "data-tchmi-column-options" => ("columns", "width"),
            _ => (null, null),
        };
        if (label is null)
            return null;
        try
        {
            using var document = JsonDocument.Parse(attribute.Value);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
                return null;
            var tracks = document.RootElement.EnumerateArray().Select(track =>
            {
                if (track.ValueKind != JsonValueKind.Object || !track.TryGetProperty(size!, out var value))
                    return "?";
                var unit = track.TryGetProperty(size + "Unit", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : "px";
                var number = value.ValueKind == JsonValueKind.Number ? HmiLength.Parse(value.GetRawText(), unit ?? "px").ToString() : value.ToString();
                return number;
            });
            return $"{label}=[{string.Join(',', tracks)}]";
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string FormatValue(HmiAttribute attribute, int maxLength)
    {
        var value = attribute.IsScriptBlock ? MinifyJson(attribute.Value) : attribute.Value;
        value = value.Replace("\r\n", "\\n").Replace("\n", "\\n");
        if (HmiBindings.IsSingleBinding(value, out var binding) && binding.Kind != HmiBindingKind.Function)
            return value;
        value = Truncate(value, maxLength);
        return attribute.IsScriptBlock || (value.Length > 0 && !value.Any(char.IsWhiteSpace) && !value.Contains('"')) ? value : "\"" + value + "\"";
    }

    private static IEnumerable<string> RenderEvents(HmiControlNode node, string json, int maxLength)
    {
        HmiTriggerList triggers;
        try
        {
            triggers = HmiTriggers.Parse(json);
        }
        catch (JsonException)
        {
            return ["trigger=(invalid JSON)"];
        }

        // The designer leaves { "event": "", "actions": [] } behind when an event is cleared; it does nothing.
        return triggers.Events.Where(e => e.Event.Length > 0 || e.Actions.Count > 0).Select(e =>
        {
            var source = e.IsOwnerEvent || string.Equals(e.Source, node.Id, StringComparison.Ordinal) ? null : CompactSymbol(e.Source);
            var name = e.EventName is null ? source ?? "" : source is null ? e.EventName : source + "." + e.EventName;
            var actions = string.Join("; ", e.Actions.Select(a => SummarizeAction(a, maxLength)).Where(s => s.Length > 0));
            return Truncate(name + "→" + actions, maxLength * 2);
        });
    }

    /// <summary>A one-phrase summary of an action, e.g. WriteToSymbol(PLC1.MAIN.x=true) or Function(SetLocale).</summary>
    public static string SummarizeAction(HmiTriggerAction action, int maxValueLength = 60)
    {
        var summary = action.ObjectType switch
        {
            "WriteToSymbol" => $"WriteToSymbol({CompactSymbol(action.SymbolExpression ?? "")}={Truncate(CompactValue(action.Value), maxValueLength)})",
            "Function" => $"Function({ShortFunction(action.FunctionName)})",
            "ControlApiFunction" => $"ControlApiFunction({action.Control}.{action.FunctionName})",
            "ActionTemplate" => $"ActionTemplate({action.TemplateName})",
            "JavaScript" => $"JavaScript({(action.Source ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries).Length} lines)",
            "SwitchCase" => $"SwitchCase({CompactValue(action.Compare)}: {action.Branches.Count(b => b.Kind == "case")} cases)",
            "Condition" => "Condition(" + SummarizeCondition(action, maxValueLength) + ")",
            "Comment" => "",
            _ => action.ObjectType,
        };
        return action.Active || summary.Length == 0 ? summary : "[off]" + summary;
    }

    private static string SummarizeCondition(HmiTriggerAction action, int maxValueLength)
    {
        var builder = new StringBuilder();
        foreach (var branch in action.Branches)
        {
            var actions = string.Join("; ", branch.Actions.Select(a => SummarizeAction(a, maxValueLength)).Where(s => s.Length > 0));
            switch (branch.Kind)
            {
                case "if" or "elseif" or "true":
                    if (builder.Length > 0)
                        builder.Append(" : ");
                    builder.Append(string.Join(" ", branch.Conditions.Select(FormatCondition))).Append(" ? ").Append(actions.Length > 0 ? actions : "-");
                    break;
                case "else" or "false":
                    builder.Append(" : ").Append(actions.Length > 0 ? actions : "-");
                    break;
            }
        }
        return builder.ToString();
    }

    private static string FormatCondition(HmiTriggerCondition condition)
    {
        var text = $"{CompactValue(condition.Compare1)}{condition.Operator}{CompactValue(condition.Compare2)}";
        return condition.Logic is { Length: > 0 } logic ? text + " " + logic : text;
    }

    private static string CompactValue(HmiTriggerValue? value) => value?.ObjectType switch
    {
        null => "",
        "Symbol" => CompactSymbol(value.SymbolExpression ?? ""),
        "FunctionExpression" => value.FunctionExpression ?? "",
        _ => value.Value is { } json ? MinifyJson(json.GetRawText()) : "null",
    };

    /// <summary>"%s%PLC1.MAIN.x%/s%" -> "PLC1.MAIN.x", "%ctrl%Btn::Text%/ctrl%" -> "Btn::Text", "%i%X%/i%" -> "i:X"; other text unchanged.</summary>
    private static string CompactSymbol(string expression)
    {
        if (!HmiBindings.IsSingleBinding(expression, out var binding))
            return expression;
        return binding.Kind switch
        {
            HmiBindingKind.ServerSymbol or HmiBindingKind.Control => binding.Path,
            HmiBindingKind.InternalSymbol => "i:" + binding.Path,
            HmiBindingKind.Parameter => "pp:" + binding.Path,
            HmiBindingKind.Context => "ctx:" + binding.Path,
            _ => expression,
        };
    }

    private static string ShortFunction(string? name)
    {
        const string beckhoff = "TcHmi.Functions.Beckhoff.";
        return name is null ? "" : name.StartsWith(beckhoff, StringComparison.Ordinal) ? name[beckhoff.Length..] : name;
    }

    private static string MinifyJson(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var buffer = new ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(buffer, CompactJson))
                document.RootElement.WriteTo(writer);
            return Encoding.UTF8.GetString(buffer.WrittenSpan);
        }
        catch (JsonException)
        {
            return string.Join(' ', json.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        }
    }

    /// <summary>Cuts to <paramref name="maxLength"/> characters with "…", never between the halves of a surrogate pair.</summary>
    private static string Truncate(string value, int maxLength)
    {
        if (maxLength <= 1 || value.Length <= maxLength)
            return value;
        var cut = maxLength - 1;
        if (char.IsHighSurrogate(value[cut - 1]))
            cut--;
        return value[..cut] + "…";
    }
}
