using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using TwinCatMcp.Hmi.Catalog;
using TwinCatMcp.Hmi.Markup;

namespace TwinCatMcp.Hmi.Authoring;

/// <summary>How a project names its controls (<see cref="Analysis.HmiConventions"/>).</summary>
public enum HmiIdStyle
{
    /// <summary>The designer's generated ids: "TcHmi_Controls_Beckhoff_TcHmiButton_3".</summary>
    Generated,

    /// <summary>Hand-named projects: a new control gets "TcHmiButton_3" and is expected to be renamed.</summary>
    Short,
}

/// <summary>What the editor needs to know about the project.</summary>
public sealed class HmiPageEditContext
{
    /// <summary>Control description by type (full or short name, or a user control path); null when unknown.</summary>
    public Func<string, HmiControlDescription?> Describe { get; init; } = _ => null;

    /// <summary>Enum values of a tchmi type ref, for value checks; empty when unknown.</summary>
    public Func<string, IReadOnlyList<string>> EnumValues { get; init; } = _ => [];

    /// <summary>
    /// Ids used by the pages that share an id space with the edited page (for a view or content: every other view
    /// and content; for a user control: none). New ids must not collide with them.
    /// </summary>
    public IReadOnlySet<string> OtherIds { get; init; } = new HashSet<string>();

    /// <summary>Text of the other pages, to warn when a renamed or removed id is referenced elsewhere.</summary>
    public IReadOnlyDictionary<string, string> OtherPages { get; init; } = new Dictionary<string, string>();

    public HmiIdStyle IdStyle { get; init; } = HmiIdStyle.Generated;

    /// <summary>True: an attribute the control type does not declare is an error; false: a warning.</summary>
    public bool StrictAttributes { get; init; } = true;

    /// <summary>The catalog cannot check types (packages not restored, legacy project): only syntax is checked.</summary>
    public bool CatalogUnavailable { get; init; }

    /// <summary>add_usercontrol: the user control context (edited page, registrations, instance sizes); see <see cref="HmiUserControlPlacement"/>.</summary>
    public HmiUserControlPlacement? UserControls { get; init; }
}

/// <summary>The result of <see cref="HmiPageEditor.Apply"/>.</summary>
/// <param name="Text">The new page text.</param>
/// <param name="Changes">One line per operation: what it did ("add TcHmiButton 'btnStart' to 'Motors'").</param>
public sealed record HmiPageEditResult(string Text, IReadOnlyList<string> Changes, IReadOnlyList<string> Warnings);

/// <summary>
/// Applies edit_hmi_page operations to a page's text, as span edits on the parsed markup: only the attributes,
/// script blocks and elements an operation names are rewritten; every other character of the page stays as it was.
/// Operations run in order, each on the result of the previous one, and the batch is all or nothing: the first
/// operation that cannot be applied throws <see cref="HmiEditException"/> naming it.
/// </summary>
public sealed partial class HmiPageEditor(HmiPageEditContext context)
{
    private static readonly string[] LengthNames =
        ["left", "top", "right", "bottom", "width", "height", "min-width", "max-width", "min-height", "max-height"];

    private readonly List<string> _changes = [];
    private readonly List<string> _warnings = [];
    private readonly HashSet<string> _allocated = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Operation names.</summary>
    public static readonly IReadOnlyList<string> Operations =
        ["add", "set", "move", "resize", "remove", "rename", "duplicate", "set_trigger", "replace_markup", "add_usercontrol"];

    public HmiPageEditResult Apply(string text, IReadOnlyList<JsonElement> ops)
    {
        if (ops.Count == 0)
            throw new HmiEditException("ops is empty: pass at least one operation.");
        var current = text;
        for (var i = 0; i < ops.Count; i++)
        {
            var op = ops[i];
            string kind = "?";
            try
            {
                if (op.ValueKind != JsonValueKind.Object)
                    throw new HmiEditException("each operation is a JSON object such as {\"op\":\"set\",\"id\":\"...\",\"attributes\":{...}}.");
                kind = String(op, "op") ?? throw new HmiEditException($"missing \"op\"; one of {string.Join(", ", Operations)}.");
                current = kind switch
                {
                    "add" => Add(current, op),
                    "set" => Set(current, op),
                    "move" => Move(current, op),
                    "resize" => Resize(current, op),
                    "remove" => Remove(current, op),
                    "rename" => Rename(current, op),
                    "duplicate" => Duplicate(current, op),
                    "set_trigger" => SetTrigger(current, op),
                    "replace_markup" => ReplaceMarkup(current, op),
                    "add_usercontrol" => AddUserControl(current, op),
                    _ => throw new HmiEditException($"unknown op '{kind}'; use one of {string.Join(", ", Operations)}."),
                };
            }
            catch (HmiEditException ex)
            {
                throw new HmiEditException($"ops[{i}] ({kind}): {ex.Message} Nothing was written.");
            }
            catch (JsonException ex)
            {
                throw new HmiEditException($"ops[{i}] ({kind}): invalid JSON value: {ex.Message} Nothing was written.");
            }
        }
        return new HmiPageEditResult(current, _changes.ToList(), _warnings.Distinct().ToList());
    }

    /// <summary>
    /// Appends the child controls of <paramref name="sourceText"/>'s root to the root of <paramref name="text"/>
    /// (create_hmi_item copyFrom). Every copied id gets an unused one ("Motor_1" for "Motor"), and references between
    /// the copied controls follow the new ids.
    /// </summary>
    public HmiPageEditResult CopyChildren(string text, string sourceText, string sourceName)
    {
        var doc = Parse(text);
        var nl = HmiFileText.NewLineOf(text);
        var source = Parse(sourceText);
        if (source.Root.Children.Count == 0)
            return new HmiPageEditResult(text, [], [$"{sourceName} has no controls to copy."]);
        var copied = source.Root.Descendants().ToList();
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var id in copied.Select(n => n.Id).OfType<string>())
        {
            if (map.ContainsKey(id))
                continue;
            var replacement = UniqueFrom(doc, id);
            _allocated.Add(replacement);
            map[id] = replacement;
        }
        var renamed = Parse(HmiTextEdit.Apply(sourceText, RenameEdits(source, copied, map)));
        var fragment = renamed.Text[renamed.Root.Children[0].Span.Start..renamed.Root.Children[^1].Span.End];
        fragment = HmiFileText.NormalizeNewLines(fragment, nl);
        if (source.Root.Id is { } sourceRoot && ReferencePattern(sourceRoot).IsMatch(fragment))
            _warnings.Add($"Copied controls reference '{sourceRoot}', the root of {sourceName}; point them at the new page's root.");
        var result = HmiTextEdit.Apply(text, [Insertion(text, doc.Root, null, fragment, nl)]);
        _changes.Add($"copy {map.Count} control(s) from {sourceName} with new ids");
        return new HmiPageEditResult(result, _changes.ToList(), _warnings.Distinct().ToList());
    }

    // --- operations ------------------------------------------------------------------------------------------

    /// <summary>{op:add, type, id?, parent?, before?|after?, left?, top?, width?, height?, attributes?}</summary>
    private string Add(string text, JsonElement op)
    {
        var doc = Parse(text);
        var nl = HmiFileText.NewLineOf(text);
        var typeName = String(op, "type") ?? throw new HmiEditException("missing \"type\" (e.g. \"TcHmiButton\").");
        var description = context.Describe(typeName);
        if (description is not null && description.Type.IsUserControl)
            throw new HmiEditException($"'{typeName}' is a user control; place it with {{\"op\":\"add_usercontrol\",\"userControl\":\"{description.Type.FullName}\",\"parameters\":{{…}}}}.");
        string type;
        if (description is null)
        {
            if (!context.CatalogUnavailable)
                throw new HmiEditException($"unknown control type '{typeName}'. Use list_hmi_control_types to find the type.");
            if (!typeName.Contains('.'))
                throw new HmiEditException($"the catalog is not available (packages not restored), so pass the full type name, e.g. TcHmi.Controls.Beckhoff.TcHmiButton, not '{typeName}'.");
            type = typeName;
            _warnings.Add($"The control catalog is not available; '{type}' and its attributes were not checked.");
        }
        else
        {
            type = description.Type.FullName;
        }

        var (parent, anchor) = Placement(doc, op, defaultParent: doc.Root);
        var id = String(op, "id") is { } requested ? CheckNewId(doc, requested) : NewId(doc, type);
        _allocated.Add(id);

        var values = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in new[] { "left", "top", "width", "height" })
            if (op.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null)
                values[name] = v;
        if (op.TryGetProperty("attributes", out var attributes))
        {
            if (attributes.ValueKind != JsonValueKind.Object)
                throw new HmiEditException("\"attributes\" must be an object of name: value.");
            foreach (var a in attributes.EnumerateObject())
                values[a.Name] = a.Value;
        }
        // Defaults only for what no key sets, in any spelling ("left", "Left", "data-tchmi-left").
        void Default(string name, double value)
        {
            var attribute = HmiAttributeNames.ToAttributeName(name);
            if (!values.Keys.Any(k => AttributeNameOf(description, k).Equals(attribute, StringComparison.OrdinalIgnoreCase)))
                values[name] = Number(value);
        }
        Default("left", 0);
        Default("top", 0);
        if (description?.Type.DefaultSize is { } size)
        {
            Default("width", size.Width);
            Default("height", size.Height);
        }

        var resolved = Resolve(description, id, values, existing: null);
        var inline = new List<KeyValuePair<string, string>>();
        var scripts = new List<KeyValuePair<string, string>>();
        foreach (var value in resolved)
        {
            if (value.Remove)
                continue;
            if (value.Script is { } json)
                scripts.Add(new(value.Name, HmiMarkupWriter.FormatJson(json, nl)));
            else
                inline.Add(new(value.Name, value.Inline!));
        }
        var markup = HmiMarkupWriter.Control(id, type, inline, scripts, nl);
        var result = HmiTextEdit.Apply(text, [Insertion(text, parent, anchor, markup, nl)]);
        _changes.Add($"add {Short(type)} '{id}' to '{parent.Id ?? parent.TagName}'");
        return result;
    }

    /// <summary>{op:set, id, attributes:{name: value|null}}</summary>
    private string Set(string text, JsonElement op)
    {
        var doc = Parse(text);
        var node = Control(doc, op);
        if (!op.TryGetProperty("attributes", out var attributes) || attributes.ValueKind != JsonValueKind.Object || !attributes.EnumerateObject().Any())
            throw new HmiEditException("\"attributes\" must be a non-empty object of name: value (null removes an attribute).");
        var values = attributes.EnumerateObject().ToDictionary(a => a.Name, a => a.Value, StringComparer.OrdinalIgnoreCase);
        var result = SetValues(text, doc, node, values);
        var set = values.Where(v => v.Value.ValueKind != JsonValueKind.Null).Select(v => v.Key).ToList();
        var removed = values.Where(v => v.Value.ValueKind == JsonValueKind.Null).Select(v => v.Key).ToList();
        if (set.Count > 0)
            _changes.Add($"set {string.Join(", ", set)} on '{node.Id}'");
        if (removed.Count > 0)
            _changes.Add($"remove {string.Join(", ", removed)} from '{node.Id}'");
        return result;
    }

    /// <summary>{op:resize, id, width?, height?}</summary>
    private string Resize(string text, JsonElement op)
    {
        var doc = Parse(text);
        var node = Control(doc, op);
        var values = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in new[] { "width", "height" })
            if (op.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null)
                values[name] = v;
        if (values.Count == 0)
            throw new HmiEditException("pass width and/or height.");
        var result = SetValues(text, doc, node, values);
        _changes.Add($"resize '{node.Id}' to {Describe(values)}");
        return result;
    }

    /// <summary>{op:move, id, left?, top?, parent?, before?|after?}</summary>
    private string Move(string text, JsonElement op)
    {
        var doc = Parse(text);
        var node = Control(doc, op);
        var relocate = op.TryGetProperty("parent", out _) || op.TryGetProperty("before", out _) || op.TryGetProperty("after", out _);
        var current = text;
        if (relocate)
        {
            if (node == doc.Root)
                throw new HmiEditException("the page's root control cannot be moved to another parent.");
            var (parent, anchor) = Placement(doc, op, defaultParent: node.Parent!);
            for (var p = parent; p is not null; p = p.Parent)
                if (p == node)
                    throw new HmiEditException($"'{node.Id}' cannot be moved into itself or one of its children.");
            if (anchor?.Node == node)
                throw new HmiEditException("before/after names the moved control itself.");
            var nl = HmiFileText.NewLineOf(text);
            var markup = node.Span.Slice(text);
            current = HmiTextEdit.Apply(text, [Removal(text, node), Insertion(text, parent, anchor, markup, nl)]);
            _changes.Add($"move '{node.Id}' into '{parent.Id}'{(anchor is { } a ? $" {(a.Before ? "before" : "after")} '{a.Node.Id}'" : "")}");
        }
        var values = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in new[] { "left", "top", "right", "bottom" })
            if (op.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null)
                values[name] = v;
        if (values.Count > 0)
        {
            var moved = Parse(current);
            current = SetValues(current, moved, FindExact(moved, node.Id!)!, values);
            _changes.Add($"move '{node.Id}' to {Describe(values)}");
        }
        if (!relocate && values.Count == 0)
            throw new HmiEditException("pass left/top (and/or right/bottom) to move within the parent, or parent/before/after to move elsewhere.");
        return current;
    }

    /// <summary>{op:remove, id}</summary>
    private string Remove(string text, JsonElement op)
    {
        var doc = Parse(text);
        var node = Control(doc, op);
        if (node == doc.Root)
            throw new HmiEditException("the page's root control cannot be removed.");
        var removedIds = new[] { node }.Concat(node.Descendants()).Select(n => n.Id).OfType<string>().ToList();
        var result = HmiTextEdit.Apply(text, [Removal(text, node)]);
        var remaining = Parse(result).Text;
        foreach (var id in removedIds)
        {
            if (ReferencePattern(id).IsMatch(remaining))
                _warnings.Add($"'{id}' was removed but this page still references it (%ctrl%{id}… or a trigger on {id}); fix or remove those references.");
            foreach (var (page, pageText) in context.OtherPages)
                if (ReferencePattern(id).IsMatch(pageText))
                    _warnings.Add($"'{id}' was removed but {page} references it.");
        }
        _changes.Add($"remove '{node.Id}'{(removedIds.Count > 1 ? $" and {removedIds.Count - 1} child control(s)" : "")}");
        return result;
    }

    /// <summary>{op:rename, id, newId}: the id and every reference to it on this page.</summary>
    private string Rename(string text, JsonElement op)
    {
        var doc = Parse(text);
        var node = Control(doc, op);
        var oldId = node.Id!;
        var newId = String(op, "newId") ?? throw new HmiEditException("missing \"newId\".");
        if (newId == oldId)
            throw new HmiEditException("newId equals the current id.");
        if (!string.Equals(newId, oldId, StringComparison.OrdinalIgnoreCase))
            CheckNewId(doc, newId);
        _allocated.Add(newId);

        var map = new Dictionary<string, string>(StringComparer.Ordinal) { [oldId] = newId };
        var edits = RenameEdits(doc, doc.Nodes, map).ToList();
        var result = HmiTextEdit.Apply(text, edits);
        var references = edits.Count - 1;
        foreach (var (page, pageText) in context.OtherPages)
            if (ReferencePattern(oldId).IsMatch(pageText))
                _warnings.Add($"{page} references '{oldId}'; it is not changed by this edit (rename it there with another edit_hmi_page).");
        _changes.Add($"rename '{oldId}' to '{newId}'{(references > 0 ? $" ({references} reference(s) on this page updated)" : "")}");
        return result;
    }

    /// <summary>{op:duplicate, id, newId?, parent?, before?|after?, left?, top?}</summary>
    private string Duplicate(string text, JsonElement op)
    {
        var doc = Parse(text);
        var node = Control(doc, op);
        if (node == doc.Root)
            throw new HmiEditException("the page's root control cannot be duplicated; use create_hmi_item with copyFrom for a copy of a page.");
        var nl = HmiFileText.NewLineOf(text);
        var source = node.Span.Slice(text);
        var copy = HmiMarkupDocument.Parse(source);
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var control in copy.Nodes.Where(n => n.Id is not null))
        {
            var id = control.Id!;
            if (map.ContainsKey(id))
                continue;
            var replacement = control == copy.Root && String(op, "newId") is { } requested ? CheckNewId(doc, requested) : UniqueFrom(doc, id);
            _allocated.Add(replacement);
            map[id] = replacement;
        }
        var copied = HmiTextEdit.Apply(source, RenameEdits(copy, copy.Nodes, map));

        HmiControlNode parent;
        Anchor? anchor;
        if (op.TryGetProperty("parent", out _) || op.TryGetProperty("before", out _) || op.TryGetProperty("after", out _))
            (parent, anchor) = Placement(doc, op, defaultParent: node.Parent!);
        else
            (parent, anchor) = (node.Parent!, new Anchor(node, Before: false));
        var result = HmiTextEdit.Apply(text, [Insertion(text, parent, anchor, copied, nl)]);
        var newId = map[node.Id!];

        var values = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in new[] { "left", "top" })
            if (op.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null)
                values[name] = v;
        if (values.Count > 0)
        {
            var updated = Parse(result);
            result = SetValues(result, updated, FindExact(updated, newId)!, values);
        }
        else if (parent == node.Parent)
        {
            _warnings.Add($"'{newId}' sits exactly on top of '{node.Id}'; pass left/top to place it.");
        }
        _changes.Add($"duplicate '{node.Id}' as '{newId}'{(map.Count > 1 ? $" with {map.Count - 1} child id(s) renamed" : "")}");
        return result;
    }

    /// <summary>{op:set_trigger, id, event, actions:[...]|null}</summary>
    private string SetTrigger(string text, JsonElement op)
    {
        var doc = Parse(text);
        var node = Control(doc, op);
        var nl = HmiFileText.NewLineOf(text);
        var eventName = String(op, "event") ?? throw new HmiEditException("missing \"event\", e.g. \"onPressed\", \"<id>.onPressed\" or \"%s%PLC1.MAIN.bRun%/s%\".");
        var fullEvent = IsShortEvent(eventName) ? $"{node.Id}.{eventName}" : eventName;
        if (!op.TryGetProperty("actions", out var actions))
            throw new HmiEditException("missing \"actions\": a JSON array of actions, or null to remove the event.");
        if (actions.ValueKind is not (JsonValueKind.Array or JsonValueKind.Null))
            throw new HmiEditException("\"actions\" must be an array of action objects (or null to remove the event).");
        if (actions.ValueKind == JsonValueKind.Array)
        {
            var index = 0;
            foreach (var action in actions.EnumerateArray())
            {
                if (action.ValueKind != JsonValueKind.Object || String(action, "objectType") is null)
                    throw new HmiEditException($"actions[{index}] needs an \"objectType\" (WriteToSymbol, Function, Condition, …); see describe_hmi_control_type filter='trigger'.");
                index++;
            }
        }

        var description = node.Type is { } type ? context.Describe(type) : null;
        var eventSuffix = EventSuffix(fullEvent);
        if (description is not null && eventSuffix is not null && fullEvent.StartsWith(node.Id + ".", StringComparison.Ordinal)
            && !description.Events.Any(e => e.Name.TrimStart('.').Equals(eventSuffix, StringComparison.Ordinal)))
            _warnings.Add($"{Short(node.Type!)} has no event '{eventSuffix}' in the catalog (events: {string.Join(", ", description.Events.Select(e => e.Name.TrimStart('.')).Take(12))}).");

        var existing = node.Attributes.FirstOrDefault(a => a.IsScriptBlock && a.Name.Equals(HmiAttributeNames.Trigger, StringComparison.OrdinalIgnoreCase));
        JsonArray list;
        try
        {
            list = existing is null ? [] : JsonNode.Parse(existing.Value) as JsonArray
                ?? throw new HmiEditException($"the existing trigger block of '{node.Id}' is not a JSON array; fix it with replace_markup.");
        }
        catch (JsonException ex)
        {
            throw new HmiEditException($"the existing trigger block of '{node.Id}' is not valid JSON ({ex.Message}); fix it with replace_markup.");
        }

        // The raw text of each existing event: events this op does not touch are written back exactly as they were.
        var originals = new Dictionary<JsonNode, string>(ReferenceEqualityComparer.Instance);
        if (existing is not null)
        {
            var spans = ElementSpans(existing.Value);
            for (var i = 0; i < list.Count && i < spans.Count; i++)
                if (list[i] is { } element)
                    originals[element] = existing.Value[spans[i].Start..spans[i].End];
        }

        static string? EventOf(JsonObject entry) => entry["event"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        var matches = list.OfType<JsonObject>().Where(e => SameEvent(EventOf(e), fullEvent, node.Id!)).ToList();
        string change;
        if (actions.ValueKind == JsonValueKind.Null)
        {
            if (matches.Count == 0)
                throw new HmiEditException($"'{node.Id}' has no trigger for '{fullEvent}'.");
            foreach (var m in matches)
                list.Remove(m);
            change = $"remove trigger {fullEvent}";
        }
        else if (matches.Count > 0)
        {
            matches[0]["actions"] = JsonNode.Parse(actions.GetRawText());
            originals.Remove(matches[0]);
            change = $"replace actions of trigger {matches[0]["event"]}";
        }
        else
        {
            // The designer writes a control's own events in the owner-context form, which does not depend on the id.
            var written = OwnEvent(fullEvent, node.Id!) is { } own ? OwnerContext + "." + own : fullEvent;
            list.Add(new JsonObject { ["event"] = written, ["actions"] = JsonNode.Parse(actions.GetRawText()) });
            change = $"add trigger {written}";
        }

        string result;
        if (list.Count == 0)
        {
            result = HmiTextEdit.Apply(text, [ScriptRemoval(text, existing!)]);
        }
        else
        {
            using var document = JsonDocument.Parse(list.ToJsonString());
            var json = HmiMarkupWriter.FormatJson(document.RootElement, nl);
            // Put the untouched events' own text back in place of their re-formatted copies.
            var formattedSpans = ElementSpans(json);
            for (var i = Math.Min(list.Count, formattedSpans.Count) - 1; i >= 0; i--)
                if (list[i] is { } element && originals.TryGetValue(element, out var raw))
                    json = json[..formattedSpans[i].Start] + raw + json[formattedSpans[i].End..];
            result = HmiTextEdit.Apply(text, [existing is null ? ScriptInsertion(text, node, HmiAttributeNames.Trigger, json, nl) : ScriptReplacement(text, existing, json)]);
        }
        _changes.Add($"{change} on '{node.Id}'");
        return result;
    }

    /// <summary>{op:replace_markup, id, markup}: the control's whole element, children included.</summary>
    private string ReplaceMarkup(string text, JsonElement op)
    {
        var doc = Parse(text);
        var node = Control(doc, op);
        var nl = HmiFileText.NewLineOf(text);
        var markup = String(op, "markup") ?? throw new HmiEditException("missing \"markup\": the control's complete <div …>…</div>.");
        markup = HmiFileText.NormalizeNewLines(markup.Trim(), nl);
        HmiMarkupDocument fragment;
        try { fragment = HmiMarkupDocument.Parse(markup); }
        catch (InvalidDataException) { throw new HmiEditException("\"markup\" contains no element."); }
        if (fragment.TopLevel.Count != 1 || !fragment.Root.IsControl || fragment.Root.Span.Length != markup.Length || fragment.Root.EndTagSpan is null)
            throw new HmiEditException("\"markup\" must be exactly one complete control element <div id=\"…\" data-tchmi-type=\"…\">…</div>, nothing before or after it.");
        if (node == doc.Root && !string.Equals(fragment.Root.Type, node.Type, StringComparison.Ordinal))
            throw new HmiEditException($"the root control must stay a {node.Type}.");

        // Ids inside the new markup must not collide with the rest of the page or the project.
        var outside = new HashSet<string>(doc.Nodes.Where(n => !(n == node || node.Descendants().Contains(n))).Select(n => n.Id).OfType<string>(), StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in fragment.Nodes.Select(n => n.Id).OfType<string>())
        {
            if (!seen.Add(id))
                throw new HmiEditException($"id '{id}' appears twice in the new markup.");
            if (outside.Contains(id))
                throw new HmiEditException($"id '{id}' is already used elsewhere on this page.");
            var before = node.Descendants().Prepend(node).Any(n => string.Equals(n.Id, id, StringComparison.OrdinalIgnoreCase));
            if (!before && context.OtherIds.Contains(id))
                throw new HmiEditException($"id '{id}' is already used on another page of the project.");
        }
        foreach (var control in fragment.Controls)
        {
            if (context.Describe(control.Type!) is null && !context.CatalogUnavailable && control.Depth >= 0
                && !string.Equals(control.Type, node.Type, StringComparison.Ordinal))
                _warnings.Add($"Unknown control type '{control.Type}' in the new markup.");
        }
        var result = HmiTextEdit.Apply(text, [new HmiTextEdit(node.Span, markup)]);
        _changes.Add($"replace markup of '{node.Id}' ({fragment.Controls.Count} control(s))");
        return result;
    }

    // --- attribute values ------------------------------------------------------------------------------------

    private sealed record ResolvedValue(string Name, string? Inline, JsonElement? Script, bool Remove);

    /// <summary>
    /// Checks names and values against the control's description and converts them to markup: inline text or a
    /// JSON script block. Length shorthands ("100%", "40px") set the value and its unit; a px length without a unit
    /// attribute gets one, as the designer writes it.
    /// </summary>
    /// <summary>The markup attribute a key names: the catalog's HtmlName for a property name, else data-tchmi-&lt;kebab&gt;.</summary>
    private static string AttributeNameOf(HmiControlDescription? description, string key)
    {
        var name = HmiAttributeNames.ToAttributeName(key);
        return (description?.FindAttribute(name) ?? description?.FindAttribute(key))?.HtmlName ?? name;
    }

    private List<ResolvedValue> Resolve(HmiControlDescription? description, string id, Dictionary<string, JsonElement> values, HmiControlNode? existing)
    {
        var result = new Dictionary<string, ResolvedValue>(StringComparer.OrdinalIgnoreCase);
        var problems = new List<string>();
        // Two keys for one attribute ("left" and "data-tchmi-left") would let the later one win silently.
        foreach (var group in values.Keys.GroupBy(k => AttributeNameOf(description, k), StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
            problems.Add($"{string.Join(" and ", group.Select(k => $"'{k}'"))} both set {group.Key}; pass it once");
        foreach (var (key, value) in values)
        {
            var name = HmiAttributeNames.ToAttributeName(key);
            if (name is "id" or HmiAttributeNames.Type)
                throw new HmiEditException(name == "id" ? "the id is changed with the rename operation." : "data-tchmi-type cannot be changed; replace the control instead.");
            if (name.Equals("data-tchmi-target-user-control", StringComparison.OrdinalIgnoreCase))
                throw new HmiEditException("data-tchmi-target-user-control is set by add_usercontrol; to show another user control, remove this host and add_usercontrol the other one.");

            var declared = description?.FindAttribute(name) ?? description?.FindAttribute(key);
            if (declared is not null)
                name = declared.HtmlName;
            else if (description is not null && !name.StartsWith(HmiAttributeNames.Prefix, StringComparison.Ordinal) && name is not ("class" or "style"))
            {
                problems.Add($"'{key}' is not an attribute of {Short(description.Type.FullName)}");
                continue;
            }
            else if (description is not null && name.StartsWith(HmiAttributeNames.Prefix, StringComparison.Ordinal)
                     && value.ValueKind != JsonValueKind.Null) // removing an attribute the control does not declare is always safe
            {
                var message = $"{Short(description.Type.FullName)} has no attribute '{key}'" + CloseAttributes(description, key);
                if (context.StrictAttributes)
                    problems.Add(message);
                else
                    _warnings.Add(message + "; written anyway (validate='warn').");
            }

            var shortName = HmiAttributeNames.ToShortName(name);
            if (value.ValueKind == JsonValueKind.Null)
            {
                result[name] = new ResolvedValue(name, null, null, Remove: true);
                if (LengthNames.Contains(shortName) && existing?.GetAttribute(name + "-unit") is not null)
                    result[name + "-unit"] = new ResolvedValue(name + "-unit", null, null, Remove: true);
                continue;
            }

            if (LengthNames.Contains(shortName) && value.ValueKind == JsonValueKind.String && LengthShorthand().Match(value.GetString()!.Trim()) is { Success: true } length)
            {
                result[name] = new ResolvedValue(name, length.Groups["n"].Value, null, false);
                result[name + "-unit"] = new ResolvedValue(name + "-unit", length.Groups["u"].Value, null, false);
                continue;
            }

            if (declared is not null && Check(declared, key, value) is { } problem)
            {
                problems.Add(problem);
                continue;
            }
            result[name] = Convert(declared, name, value);
            if (LengthNames.Contains(shortName) && value.ValueKind == JsonValueKind.Number
                && !values.Keys.Any(k => HmiAttributeNames.ToAttributeName(k).Equals(name + "-unit", StringComparison.OrdinalIgnoreCase))
                // A new length gets the designer's explicit px unit; an existing one keeps its unit (or the implied px).
                && existing?.GetAttribute(name) is null && existing?.GetAttribute(name + "-unit") is null && !result.ContainsKey(name + "-unit"))
                result[name + "-unit"] = new ResolvedValue(name + "-unit", "px", null, false);
        }
        if (problems.Count > 0)
            throw new HmiEditException(string.Join("; ", problems) + ".");
        return result.Values.ToList();
    }

    private static string CloseAttributes(HmiControlDescription description, string key)
    {
        static string Plain(string name) => HmiAttributeNames.ToShortName(HmiAttributeNames.ToAttributeName(name)).Replace("-", "", StringComparison.Ordinal).ToLowerInvariant();
        var wanted = Plain(key);
        var close = description.Attributes
            .Select(a => (Attribute: a, Plain: Plain(a.HtmlName)))
            .Select(x => (x.Attribute, Distance: x.Plain.Contains(wanted, StringComparison.Ordinal) || wanted.Contains(x.Plain, StringComparison.Ordinal) ? 0 : Distance(x.Plain, wanted)))
            .Where(x => x.Distance <= Math.Max(2, wanted.Length / 4))
            .OrderBy(x => x.Distance).Select(x => x.Attribute.PropertyName ?? x.Attribute.HtmlName).Take(5).ToList();
        return close.Count > 0 ? $" (did you mean {string.Join(", ", close)}?)" : " (see describe_hmi_control_type)";
    }

    private static int Distance(string a, string b)
    {
        var previous = Enumerable.Range(0, b.Length + 1).ToArray();
        for (var i = 1; i <= a.Length; i++)
        {
            var current = new int[b.Length + 1];
            current[0] = i;
            for (var j = 1; j <= b.Length; j++)
                current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
            previous = current;
        }
        return previous[b.Length];
    }

    /// <summary>A value that does not fit the declared type, or null when it fits.</summary>
    private string? Check(HmiControlAttribute declared, string key, JsonElement value)
    {
        var text = value.ValueKind == JsonValueKind.String ? value.GetString()! : null;
        var binding = text is not null && IsBinding(text);
        if (declared.ReadOnly)
            return $"'{key}' is a read-only output of the control and is not written in markup";
        if (binding)
        {
            if (!declared.Bindable)
                _warnings.Add($"'{key}' is not bindable according to the catalog; the binding may not update.");
            return null;
        }
        if (declared.IsBindingOnly)
            return $"'{key}' takes a single binding such as \"%s%PLC1.MAIN.bRun%/s%\" or \"%ctrl%Id%/ctrl%\", not a literal value";
        switch (declared.TypeKind)
        {
            case HmiTypeKind.Boolean:
                if (value.ValueKind is JsonValueKind.True or JsonValueKind.False || (text is not null && bool.TryParse(text, out _)))
                    return null;
                return $"'{key}' is a boolean: pass true or false";
            case HmiTypeKind.Number:
            case HmiTypeKind.Integer:
                double number;
                if (value.ValueKind == JsonValueKind.Number)
                    number = value.GetDouble();
                else if (text is null || !double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out number))
                    return $"'{key}' is a number";
                if (declared.TypeKind == HmiTypeKind.Integer && number != Math.Floor(number))
                    return $"'{key}' is an integer";
                return null;
            case HmiTypeKind.Enum:
                var allowed = declared.TypeRef is { } typeRef ? context.EnumValues(typeRef) : [];
                var literal = text ?? value.GetRawText();
                if (allowed.Count > 0 && !allowed.Contains(literal, StringComparer.Ordinal))
                    return $"'{key}' must be one of {string.Join(", ", allowed)}, not '{literal}'";
                return null;
            case HmiTypeKind.Object:
            case HmiTypeKind.Array:
                if (value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                    return value.ValueKind == JsonValueKind.Array && declared.TypeKind == HmiTypeKind.Object && !declared.IsComplex
                        ? $"'{key}' is an object, not an array" : null;
                if (text is not null && TryParseJson(text) is { ValueKind: JsonValueKind.Object or JsonValueKind.Array })
                    return null;
                return $"'{key}' is {declared.TypeSummary}: pass a JSON {(declared.TypeKind == HmiTypeKind.Array ? "array" : "object")} or a binding";
            case HmiTypeKind.String:
                if (value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                    return $"'{key}' is a string";
                return null;
            default:
                return null;
        }
    }

    private static ResolvedValue Convert(HmiControlAttribute? declared, string name, JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.True:
                return new ResolvedValue(name, "True", null, false);
            case JsonValueKind.False:
                return new ResolvedValue(name, "False", null, false);
            case JsonValueKind.Number:
                return new ResolvedValue(name, value.GetRawText(), null, false);
            case JsonValueKind.Object:
            case JsonValueKind.Array:
                return new ResolvedValue(name, null, value.Clone(), false);
            default:
                var text = value.GetString() ?? "";
                if (!IsBinding(text) && declared is { TypeKind: HmiTypeKind.Object or HmiTypeKind.Array } && TryParseJson(text) is { } json)
                    return new ResolvedValue(name, null, json, false);
                if (declared?.TypeKind == HmiTypeKind.Boolean && bool.TryParse(text, out var flag))
                    return new ResolvedValue(name, flag ? "True" : "False", null, false);
                return new ResolvedValue(name, text, null, false);
        }
    }

    /// <summary>Span edits that set or remove attributes of one control.</summary>
    private string SetValues(string text, HmiMarkupDocument doc, HmiControlNode node, Dictionary<string, JsonElement> values)
    {
        var nl = HmiFileText.NewLineOf(text);
        var description = DescribeNode(node);
        if (description is null && node.Type is not null && !context.CatalogUnavailable)
            _warnings.Add($"'{node.Type}' is not in the catalog; attribute names and values of '{node.Id}' were not checked.");
        var resolved = Resolve(description, node.Id ?? "", values, node);
        var edits = new List<HmiTextEdit>();
        foreach (var value in resolved)
        {
            var matches = node.Attributes.Where(a => a.Name.Equals(value.Name, StringComparison.OrdinalIgnoreCase)).ToList();
            var first = matches.FirstOrDefault();
            // A repeated attribute (the designer sometimes writes one twice) is set once; the copies go.
            foreach (var duplicate in matches.Skip(1))
                edits.Add(duplicate.IsScriptBlock ? ScriptRemoval(text, duplicate) : InlineRemoval(text, duplicate));

            if (value.Remove)
            {
                if (first is not null)
                    edits.Add(first.IsScriptBlock ? ScriptRemoval(text, first) : InlineRemoval(text, first));
                continue;
            }
            if (value.Script is { } json)
            {
                var formatted = HmiMarkupWriter.FormatJson(json, nl);
                if (first is { IsScriptBlock: true })
                    edits.Add(ScriptReplacement(text, first, formatted));
                else
                {
                    if (first is not null)
                        edits.Add(InlineRemoval(text, first));
                    edits.Add(ScriptInsertion(text, node, value.Name, formatted, nl));
                }
                continue;
            }
            var inline = value.Inline!;
            if (first is { IsScriptBlock: false, HasValue: true, Quote: '"' or '\'' })
                edits.Add(new HmiTextEdit(first.ValueSpan, HmiMarkupWriter.EscapeAttribute(inline, first.Quote)));
            else if (first is { IsScriptBlock: false })
                edits.Add(new HmiTextEdit(first.Span, $"{first.Name}=\"{HmiMarkupWriter.EscapeAttribute(inline)}\""));
            else
            {
                if (first is not null)
                    edits.Add(ScriptRemoval(text, first));
                edits.Add(InlineInsertion(text, node, value.Name, inline));
            }
        }
        return HmiTextEdit.Apply(text, edits);
    }

    // --- span edits ------------------------------------------------------------------------------------------

    private sealed record Anchor(HmiControlNode Node, bool Before);

    /// <summary>The parent (default: <paramref name="defaultParent"/>) and the sibling to insert before or after.</summary>
    private (HmiControlNode Parent, Anchor? Anchor) Placement(HmiMarkupDocument doc, JsonElement op, HmiControlNode defaultParent)
    {
        var before = String(op, "before");
        var after = String(op, "after");
        if (before is not null && after is not null)
            throw new HmiEditException("pass before or after, not both.");
        var parentId = String(op, "parent");
        var parent = parentId is null ? null : FindExact(doc, parentId) ?? throw new HmiEditException($"no control '{parentId}' (parent) on this page.");
        if ((before ?? after) is { } siblingId)
        {
            var sibling = FindExact(doc, siblingId) ?? throw new HmiEditException($"no control '{siblingId}' ({(before is not null ? "before" : "after")}) on this page.");
            if (sibling.Parent is null)
                throw new HmiEditException("the root control has no siblings.");
            if (parent is not null && sibling.Parent != parent)
                throw new HmiEditException($"'{siblingId}' is not a child of '{parentId}'.");
            CheckContainer(doc, sibling.Parent);
            return (sibling.Parent, new Anchor(sibling, before is not null));
        }
        parent ??= defaultParent;
        if (parent.EndTagSpan is null)
            throw new HmiEditException($"'{parent.Id}' has no end tag, so it cannot hold child controls.");
        CheckContainer(doc, parent);
        return (parent, null);
    }

    /// <summary>Short type names of controls that hold child controls in markup (besides the page's root).</summary>
    private static readonly HashSet<string> ContainerTypes = new(StringComparer.Ordinal)
    {
        "TcHmiContainer", "TcHmiGrid", "TcHmiView", "TcHmiContent", "TcHmiUserControl",
    };

    /// <summary>
    /// A user control host's content comes from its .usercontrol at runtime, so children in markup are refused;
    /// another control that is not a known container gets a warning.
    /// </summary>
    private void CheckContainer(HmiMarkupDocument doc, HmiControlNode parent)
    {
        if (string.Equals(parent.Type, HmiControlCatalog.UserControlHostType, StringComparison.Ordinal))
            throw new HmiEditException($"'{parent.Id}' is a user control host: its content comes from its user control, so controls cannot be placed inside it. " +
                                       "Place the control next to it, or edit the user control itself.");
        if (parent != doc.Root && parent.Type is { } type && !ContainerTypes.Contains(Short(type)))
            _warnings.Add($"'{parent.Id}' is a {Short(type)}, not a known container; the designer may not show or keep controls placed inside it.");
    }

    /// <summary>Inserts an element as a child: before or after a sibling, else after the last child (or the parent's
    /// script blocks), separated by a blank line as the designer does.</summary>
    private static HmiTextEdit Insertion(string text, HmiControlNode parent, Anchor? anchor, string markup, string nl)
    {
        if (anchor is { Before: true })
            return HmiTextEdit.Insert(anchor.Node.Span.Start, markup + nl + nl);
        if (anchor is { Before: false })
            return HmiTextEdit.Insert(anchor.Node.Span.End, nl + nl + markup);
        var offset = parent.Children.Count > 0
            ? parent.Children[^1].Span.End
            : parent.Attributes.Where(a => a.IsScriptBlock).Select(a => a.Span.End).DefaultIfEmpty(parent.StartTagSpan.End).Max();
        var end = parent.EndTagSpan!.Value.Start;
        var between = text[offset..end];
        return HmiTextEdit.Insert(offset, nl + nl + markup + (between.Contains('\n') ? "" : nl + nl));
    }

    /// <summary>Removes an element with the whitespace before it (the blank line that separated it).</summary>
    private static HmiTextEdit Removal(string text, HmiControlNode node)
    {
        var start = node.Span.Start;
        while (start > 0 && text[start - 1] is ' ' or '\t' or '\r' or '\n')
            start--;
        // Never eat into the parent's start tag line break structure beyond the element's own separator.
        return HmiTextEdit.Delete(HmiTextSpan.FromBounds(start, node.Span.End));
    }

    private static HmiTextEdit InlineRemoval(string text, HmiAttribute attribute)
    {
        var start = attribute.Span.Start;
        while (start > 0 && text[start - 1] is ' ' or '\t' or '\r' or '\n')
            start--;
        return HmiTextEdit.Delete(HmiTextSpan.FromBounds(start, attribute.Span.End));
    }

    private static HmiTextEdit InlineInsertion(string text, HmiControlNode node, string name, string value)
    {
        // A start tag written one attribute per line (TE2000's item templates) gets the new one on its own line too.
        var last = node.Attributes.Where(a => !a.IsScriptBlock && a.Span.End <= node.StartTagSpan.End).MaxBy(a => a.Span.End);
        if (last is not null)
        {
            var start = last.Span.Start;
            while (start > node.StartTagSpan.Start && char.IsWhiteSpace(text[start - 1]))
                start--;
            var separator = text[start..last.Span.Start];
            if (separator.Contains('\n'))
                return HmiTextEdit.Insert(last.Span.End, $"{separator}{name}=\"{HmiMarkupWriter.EscapeAttribute(value)}\"");
        }
        var end = node.StartTagSpan.End - 1; // '>'
        if (end > node.StartTagSpan.Start && text[end - 1] == '/')
            end--;
        while (end > node.StartTagSpan.Start && char.IsWhiteSpace(text[end - 1]))
            end--;
        return HmiTextEdit.Insert(end, $" {name}=\"{HmiMarkupWriter.EscapeAttribute(value)}\"");
    }

    private static HmiTextEdit ScriptRemoval(string text, HmiAttribute script)
    {
        var start = script.Span.Start;
        while (start > 0 && text[start - 1] is ' ' or '\t' or '\r' or '\n')
            start--;
        return HmiTextEdit.Delete(HmiTextSpan.FromBounds(start, script.Span.End));
    }

    /// <summary>New JSON in an existing block, keeping the block's own layout (JSON on its own lines or right after the tag).</summary>
    private static HmiTextEdit ScriptReplacement(string text, HmiAttribute script, string formattedJson)
    {
        var raw = script.ValueSpan.Slice(text);
        var lead = raw[..(raw.Length - raw.TrimStart().Length)];
        var trail = raw[raw.TrimEnd().Length..];
        if (raw.Trim().Length == 0)
            (lead, trail) = ("", "");
        return new HmiTextEdit(script.ValueSpan, lead + formattedJson + trail);
    }

    /// <summary>A new script block after the control's last script block (or right after its start tag).</summary>
    private static HmiTextEdit ScriptInsertion(string text, HmiControlNode node, string name, string formattedJson, string nl)
    {
        var offset = node.Attributes.Where(a => a.IsScriptBlock).Select(a => a.Span.End).DefaultIfEmpty(node.StartTagSpan.End).Max();
        // An element written as "...></div>" (TE2000's item templates) keeps its end tag on its own line.
        var endTagFollows = node.EndTagSpan is { } end && end.Start >= offset && !text[offset..end.Start].Contains('\n');
        return HmiTextEdit.Insert(offset, nl + HmiMarkupWriter.ScriptBlock(name, formattedJson, nl) + (endTagFollows ? nl : ""));
    }

    /// <summary>Edits that rename ids (keys of <paramref name="map"/>) and their references among <paramref name="nodes"/>.</summary>
    private static IEnumerable<HmiTextEdit> RenameEdits(HmiMarkupDocument doc, IEnumerable<HmiControlNode> nodes, IReadOnlyDictionary<string, string> map)
    {
        var text = doc.Text;
        // One pass over all ids: a reference already renamed (Lamp -> Lamp_1) is never matched again by the next
        // mapping (Lamp_1 -> Lamp_2).
        var pattern = map.Count == 0 ? null : ReferencePattern(map.Keys);
        foreach (var node in nodes)
        {
            foreach (var attribute in node.Attributes)
            {
                if (attribute.Name.Equals("id", StringComparison.OrdinalIgnoreCase))
                {
                    if (map.TryGetValue(attribute.Value, out var renamed))
                        yield return new HmiTextEdit(attribute.ValueSpan, HmiMarkupWriter.EscapeAttribute(renamed, attribute.Quote));
                    continue;
                }
                if (pattern is null)
                    continue;
                var raw = attribute.ValueSpan.Slice(text);
                var updated = pattern.Replace(raw, m => map[m.Value]);
                if (!string.Equals(updated, raw, StringComparison.Ordinal))
                    yield return new HmiTextEdit(attribute.ValueSpan, updated);
            }
        }
    }

    /// <summary>
    /// Where a control id is referenced: %ctrl%Id::Prop%/ctrl%, %ctrl%Id%/ctrl%, a trigger event "Id.onX" and an
    /// action's "control": "Id". Matches the id only, so a replacement rewrites just the id.
    /// </summary>
    private static Regex ReferencePattern(string id) => ReferencePattern([id]);

    /// <summary>As <see cref="ReferencePattern(string)"/> for any of <paramref name="ids"/> (longest first).</summary>
    private static Regex ReferencePattern(IEnumerable<string> ids)
    {
        var escaped = "(?:" + string.Join("|", ids.OrderByDescending(i => i.Length).Select(Regex.Escape)) + ")";
        return new Regex($"(?<=%ctrl%){escaped}(?=::|%/ctrl%|\\|)|(?<=\"){escaped}(?=\\.on[A-Za-z])|(?<=\"control\"\\s*:\\s*\"){escaped}(?=\")", RegexOptions.CultureInvariant);
    }

    // --- ids -------------------------------------------------------------------------------------------------

    private bool IdTaken(HmiMarkupDocument doc, string id)
        => _allocated.Contains(id)
           || doc.Nodes.Any(n => string.Equals(n.Id, id, StringComparison.OrdinalIgnoreCase))
           || context.OtherIds.Contains(id);

    private string CheckNewId(HmiMarkupDocument doc, string id)
    {
        if (!IdPattern().IsMatch(id))
            throw new HmiEditException($"'{id}' is not a valid control id: use letters, digits, '_' and '-', starting with a letter or '_'.");
        if (doc.Nodes.Any(n => string.Equals(n.Id, id, StringComparison.OrdinalIgnoreCase)) || _allocated.Contains(id))
            throw new HmiEditException($"id '{id}' is already used on this page.");
        if (context.OtherIds.Contains(id))
            throw new HmiEditException($"id '{id}' is already used on another page of the project (views and contents share one id space).");
        return id;
    }

    /// <summary>The next id in the project's style: TcHmi_Controls_Beckhoff_TcHmiButton_4 or TcHmiButton_4.</summary>
    private string NewId(HmiMarkupDocument doc, string type)
    {
        var stem = context.IdStyle == HmiIdStyle.Generated ? type.Replace('.', '_') : Short(type);
        var prefix = stem + "_";
        var all = doc.Nodes.Select(n => n.Id).OfType<string>().Concat(context.OtherIds).Concat(_allocated);
        var next = all.Where(i => i.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Select(i => int.TryParse(i[prefix.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0)
            .DefaultIfEmpty(0).Max() + 1;
        var id = prefix + next.ToString(CultureInfo.InvariantCulture);
        while (IdTaken(doc, id))
            id = prefix + (++next).ToString(CultureInfo.InvariantCulture);
        return id;
    }

    /// <summary>An unused id derived from <paramref name="id"/>: "Lamp" -> "Lamp_1", "Lamp_3" -> "Lamp_4".</summary>
    private string UniqueFrom(HmiMarkupDocument doc, string id)
    {
        var match = NumberSuffix().Match(id);
        var stem = match.Success ? id[..match.Index] : id;
        var next = match.Success ? int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) + 1 : 1;
        string candidate;
        do candidate = $"{stem}_{next++}";
        while (IdTaken(doc, candidate));
        return candidate;
    }

    // --- helpers ---------------------------------------------------------------------------------------------

    private static HmiMarkupDocument Parse(string text)
    {
        try { return HmiMarkupDocument.Parse(text); }
        catch (InvalidDataException ex) { throw new HmiEditException(ex.Message); }
    }

    private static HmiControlNode Control(HmiMarkupDocument doc, JsonElement op)
    {
        var id = String(op, "id") ?? throw new HmiEditException("missing \"id\" of the control.");
        return FindExact(doc, id) ?? throw new HmiEditException(
            $"no control '{id}' on this page. Ids: {string.Join(", ", doc.Controls.Select(c => c.Id).OfType<string>().Take(40))}{(doc.Controls.Count > 40 ? ", …" : "")}.");
    }

    private static HmiControlNode? FindExact(HmiMarkupDocument doc, string id)
        => doc.Nodes.FirstOrDefault(n => string.Equals(n.Id, id, StringComparison.Ordinal))
           ?? doc.Nodes.FirstOrDefault(n => string.Equals(n.Id, id, StringComparison.OrdinalIgnoreCase));

    private static string? String(JsonElement op, string name)
        => op.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s
            : op.TryGetProperty(name, out v) && v.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined or JsonValueKind.String)
                ? throw new HmiEditException($"\"{name}\" must be a string.")
                : null;

    private static JsonElement Number(double value)
    {
        using var document = JsonDocument.Parse(value.ToString("0.###", CultureInfo.InvariantCulture));
        return document.RootElement.Clone();
    }

    private static JsonElement? TryParseJson(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.Length == 0 || trimmed[0] is not ('{' or '['))
            return null;
        try
        {
            using var document = JsonDocument.Parse(trimmed);
            return document.RootElement.Clone();
        }
        catch (JsonException) { return null; }
    }

    /// <summary>One binding expression: %s%…%/s%, %ctrl%…%/ctrl%, %pp%…%/pp%, %i%…%/i%, %f%…%/f%, %ctx%…%/ctx%, %l%…%/l%.</summary>
    internal static bool IsBinding(string text)
    {
        var t = text.Trim();
        var m = BindingStart().Match(t);
        return m.Success && t.EndsWith($"%/{m.Groups[1].Value}%", StringComparison.Ordinal);
    }

    /// <summary>How the designer names the control that owns a trigger, in "%ctx%owner::Id|…%/ctx%.onPressed".</summary>
    internal const string OwnerContext = "%ctx%owner::Id|EventRegistrationMode=Resolve%/ctx%";

    /// <summary>The event name ("onPressed") when <paramref name="fullEvent"/> is "&lt;id&gt;.onX" of the control itself, else null.</summary>
    private static string? OwnEvent(string fullEvent, string id)
        => fullEvent.StartsWith(id + ".", StringComparison.Ordinal) && fullEvent[(id.Length + 1)..] is var name && IsShortEvent(name) ? name : null;

    /// <summary>
    /// The character ranges of the top-level elements of a JSON array text (comments and trailing commas allowed).
    /// Empty when the text is not an array.
    /// </summary>
    private static List<(int Start, int End)> ElementSpans(string json)
    {
        var spans = new List<(int, int)>();
        var bytes = Encoding.UTF8.GetBytes(json);
        var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        try
        {
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray)
                return spans;
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                var start = (int)reader.TokenStartIndex;
                if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                    reader.Skip();
                var end = (int)reader.BytesConsumed;
                spans.Add((Encoding.UTF8.GetCharCount(bytes, 0, start), Encoding.UTF8.GetCharCount(bytes, 0, end)));
            }
        }
        catch (JsonException) { spans.Clear(); }
        return spans;
    }

    private static bool IsShortEvent(string name) => name.StartsWith("on", StringComparison.Ordinal) && !name.Contains('.') && !name.Contains('%');

    private static string? EventSuffix(string fullEvent)
    {
        var dot = fullEvent.LastIndexOf('.');
        return dot > 0 && !fullEvent.EndsWith("%", StringComparison.Ordinal) ? fullEvent[(dot + 1)..] : null;
    }

    private static bool SameEvent(string? written, string requested, string id)
    {
        if (written is null)
            return false;
        if (string.Equals(written, requested, StringComparison.Ordinal))
            return true;
        // The designer writes a control's own events as "%ctx%owner::Id|…%/ctx%.onPressed" in some versions.
        var suffix = EventSuffix(requested);
        return suffix is not null && requested.StartsWith(id + ".", StringComparison.Ordinal)
               && written.StartsWith("%ctx%owner::Id", StringComparison.Ordinal) && written.EndsWith("." + suffix, StringComparison.Ordinal);
    }

    private static string Short(string type) => HmiControlNode.ShortenType(type);

    private static string Describe(Dictionary<string, JsonElement> values)
        => string.Join(" ", values.Select(v => $"{v.Key}={(v.Value.ValueKind == JsonValueKind.String ? v.Value.GetString() : v.Value.GetRawText())}"));

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_\-]*$")]
    private static partial Regex IdPattern();

    [GeneratedRegex(@"_(\d+)$")]
    private static partial Regex NumberSuffix();

    [GeneratedRegex(@"^(?<n>-?\d+(\.\d+)?)\s*(?<u>%|px)$")]
    private static partial Regex LengthShorthand();

    [GeneratedRegex(@"^%(s|ctrl|pp|i|f|ctx|l|lu|ts)%")]
    private static partial Regex BindingStart();
}
