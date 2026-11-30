using System.Text.Json;

namespace TwinCatMcp.Hmi.Markup;

/// <summary>
/// The parsed value of a control's data-tchmi-trigger attribute: events with their action lists, plus the symbol
/// expressions and functions the actions reference anywhere (nested conditions included), which is what validation
/// and "where is this symbol written" questions need.
/// </summary>
public sealed record HmiTriggerList(IReadOnlyList<HmiTriggerEvent> Events, IReadOnlyList<string> SymbolExpressions, IReadOnlyList<string> FunctionNames);

/// <summary>
/// One entry of the trigger array. <see cref="Event"/> is as written: "Btn.onPressed",
/// "%ctx%owner::Id|EventRegistrationMode=Resolve%/ctx%.onPressed" (the designer's spelling for the control itself), or
/// a bare binding such as "%s%PLC1.X%/s%" (runs when the symbol changes) or "%pp%Event%/pp%".
/// </summary>
public sealed record HmiTriggerEvent(string Event, string? DisplayName, IReadOnlyList<HmiTriggerAction> Actions)
{
    /// <summary>"onPressed" for "Btn.onPressed"; null when the event is a bare binding.</summary>
    public string? EventName => Split().Name;

    /// <summary>"Btn" or the %ctx% binding before ".onPressed"; the whole event when it is a bare binding.</summary>
    public string Source => Split().Source;

    /// <summary>True when the source is the owning control (the %ctx%owner::...%/ctx% spelling).</summary>
    public bool IsOwnerEvent
        => HmiBindings.IsSingleBinding(Source, out var binding) && binding.Kind == HmiBindingKind.Context
           && string.Equals(binding.ControlId, "owner", StringComparison.OrdinalIgnoreCase);

    private (string Source, string? Name) Split()
    {
        // The last '.' outside a binding separates the source from the event name ("%s%PLC1.X%/s%" has none).
        var bindings = HmiBindings.ExtractTopLevel(Event);
        for (var i = Event.Length - 1; i > 0; i--)
        {
            if (Event[i] != '.' || bindings.Any(b => b.Span.Contains(i)))
                continue;
            var name = Event[(i + 1)..];
            return name.Length > 0 && name.All(char.IsAsciiLetterOrDigit) ? (Event[..i], name) : (Event, null);
        }
        return (Event, null);
    }
}

/// <summary>
/// One action. Only the fields that belong to <see cref="ObjectType"/> are set; <see cref="Json"/> keeps the whole
/// object for anything not modelled. Object types seen in real projects: WriteToSymbol, Condition, Function,
/// JavaScript, Comment, SwitchCase, ControlApiFunction and ActionTemplate.
/// </summary>
public sealed record HmiTriggerAction(string ObjectType, bool Active, JsonElement Json)
{
    /// <summary>WriteToSymbol: the target expression.</summary>
    public string? SymbolExpression { get; init; }

    /// <summary>WriteToSymbol: the value written.</summary>
    public HmiTriggerValue? Value { get; init; }

    /// <summary>Function and ControlApiFunction: "TcHmi.Functions.Beckhoff.SetLocale", "closeMenu".</summary>
    public string? FunctionName { get; init; }

    /// <summary>ControlApiFunction: the control id.</summary>
    public string? Control { get; init; }

    /// <summary>ActionTemplate: the template name.</summary>
    public string? TemplateName { get; init; }

    /// <summary>Function and ActionTemplate: fnParams.</summary>
    public IReadOnlyList<HmiTriggerValue> Parameters { get; init; } = [];

    /// <summary>SwitchCase: the value compared against each case.</summary>
    public HmiTriggerValue? Compare { get; init; }

    /// <summary>
    /// Nested action lists: Condition parts (if, elseif, else), the older Condition shape (true, false),
    /// SwitchCase cases and default, and any other property holding actions (WriteToSymbol "success").
    /// </summary>
    public IReadOnlyList<HmiTriggerBranch> Branches { get; init; } = [];

    /// <summary>JavaScript: sourceLines joined; Comment: the comment.</summary>
    public string? Source { get; init; }

    public string? Comment { get; init; }
}

/// <summary>
/// A nested action list. <see cref="Kind"/> is "if", "elseif", "else", "true", "false", "case", "default" or the
/// JSON property name for other lists.
/// </summary>
public sealed record HmiTriggerBranch(string Kind, IReadOnlyList<HmiTriggerCondition> Conditions, HmiTriggerValue? CaseValue, IReadOnlyList<HmiTriggerAction> Actions);

/// <summary>One comparison of a Condition; <see cref="Logic"/> ("AND", "OR" or null) joins it to the next one.</summary>
public sealed record HmiTriggerCondition(HmiTriggerValue? Compare1, string? Operator, HmiTriggerValue? Compare2, string? Logic);

/// <summary>
/// An operand: StaticValue (<see cref="Value"/> holds the JSON value), Symbol (<see cref="SymbolExpression"/>) or
/// FunctionExpression (<see cref="FunctionExpression"/>, which may contain bindings).
/// </summary>
public sealed record HmiTriggerValue(string ObjectType, string? ValueType, string? SymbolExpression, string? FunctionExpression, JsonElement? Value);

public static class HmiTriggers
{
    /// <summary>
    /// Parses the JSON of a data-tchmi-trigger attribute (an array of { event, actions }); empty or whitespace text is
    /// an empty list. Throws <see cref="JsonException"/> for invalid JSON. <see cref="HmiTriggerList.SymbolExpressions"/>
    /// includes the bindings an event itself listens to.
    /// </summary>
    public static HmiTriggerList Parse(string json)
    {
        // The designer leaves an empty script block behind when the last event is removed; that is "no triggers".
        if (string.IsNullOrWhiteSpace(json))
            return new HmiTriggerList([], [], []);
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        var root = document.RootElement.Clone();
        var events = new List<HmiTriggerEvent>();
        IEnumerable<JsonElement> entries = root.ValueKind switch
        {
            JsonValueKind.Array => root.EnumerateArray(),
            JsonValueKind.Object => [root],
            _ => [],
        };
        foreach (var entry in entries)
        {
            if (entry.ValueKind != JsonValueKind.Object)
                continue;
            events.Add(new HmiTriggerEvent(GetString(entry, "event") ?? "", GetString(entry, "displayName"), ParseActions(entry, "actions")));
        }

        var symbols = new List<string>();
        var functions = new List<string>();
        foreach (var triggerEvent in events)
        {
            // A symbol-change event ("%s%PLC1.X%/s%", "%pp%Pressed%/pp%") references that symbol as much as an action
            // writing it does; the %ctx%owner::...%/ctx% spelling of the control itself is not a symbol.
            foreach (var binding in HmiBindings.Extract(triggerEvent.Event))
            {
                if (binding.Kind is not (HmiBindingKind.Function or HmiBindingKind.Context))
                    symbols.Add(binding.Text);
            }
            foreach (var action in triggerEvent.Actions)
                Collect(action, symbols, functions);
        }
        return new HmiTriggerList(events, symbols.Distinct(StringComparer.Ordinal).ToList(), functions.Distinct(StringComparer.Ordinal).ToList());
    }

    /// <summary>Every action in the list and, depth first, in its branches.</summary>
    public static IEnumerable<HmiTriggerAction> Flatten(IEnumerable<HmiTriggerAction> actions)
    {
        foreach (var action in actions)
        {
            yield return action;
            foreach (var nested in Flatten(action.Branches.SelectMany(b => b.Actions)))
                yield return nested;
        }
    }

    private static IReadOnlyList<HmiTriggerAction> ParseActions(JsonElement owner, string property)
        => owner.TryGetProperty(property, out var list) ? ParseActionList(list) : [];

    private static IReadOnlyList<HmiTriggerAction> ParseActionList(JsonElement list)
        => list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Where(a => a.ValueKind == JsonValueKind.Object).Select(ParseAction).ToList()
            : [];

    private static HmiTriggerAction ParseAction(JsonElement json)
    {
        var objectType = GetString(json, "objectType") ?? "";
        var active = !json.TryGetProperty("active", out var a) || a.ValueKind != JsonValueKind.False;
        var branches = new List<HmiTriggerBranch>();
        var modelled = new HashSet<string>(StringComparer.Ordinal) { "objectType", "active", "asyncWait" };

        if (objectType == "Condition")
        {
            modelled.UnionWith(["parts", "expressions", "true", "false"]);
            if (json.TryGetProperty("parts", out var parts) && parts.ValueKind == JsonValueKind.Array)
            {
                foreach (var part in parts.EnumerateArray().Where(p => p.ValueKind == JsonValueKind.Object))
                {
                    if (part.TryGetProperty("if", out var conditions))
                        branches.Add(new HmiTriggerBranch("if", ParseConditions(conditions), null, ParseActions(part, "then")));
                    else if (part.TryGetProperty("elseif", out conditions))
                        branches.Add(new HmiTriggerBranch("elseif", ParseConditions(conditions), null, ParseActions(part, "then")));
                    else if (part.TryGetProperty("else", out var elseActions))
                        branches.Add(new HmiTriggerBranch("else", [], null, ParseActionList(elseActions)));
                }
            }
            else if (json.TryGetProperty("expressions", out var expressions))
            {
                // The older shape: { expressions: [...], true: [...], false: [...] }.
                var conditions = ParseConditions(expressions);
                branches.Add(new HmiTriggerBranch("true", conditions, null, ParseActions(json, "true")));
                branches.Add(new HmiTriggerBranch("false", conditions, null, ParseActions(json, "false")));
            }
        }
        else if (objectType == "SwitchCase")
        {
            modelled.UnionWith(["compare", "cases", "caseDefault"]);
            if (json.TryGetProperty("cases", out var cases) && cases.ValueKind == JsonValueKind.Array)
            {
                foreach (var c in cases.EnumerateArray().Where(c => c.ValueKind == JsonValueKind.Object))
                    branches.Add(new HmiTriggerBranch("case", [], GetValue(c, "caseValue"), ParseActions(c, "actions")));
            }
            if (json.TryGetProperty("caseDefault", out var caseDefault) && caseDefault.ValueKind == JsonValueKind.Object)
                branches.Add(new HmiTriggerBranch("default", [], null, ParseActions(caseDefault, "actions")));
        }

        // Any other property that holds actions (WriteToSymbol has "success") is a branch too, so nothing nested is missed.
        foreach (var property in json.EnumerateObject())
        {
            if (modelled.Contains(property.Name) || property.Value.ValueKind != JsonValueKind.Array)
                continue;
            if (property.Value.EnumerateArray().Any(IsAction) && !(property.Name is "fnParams"))
                branches.Add(new HmiTriggerBranch(property.Name, [], null, ParseActionList(property.Value)));
        }

        return new HmiTriggerAction(objectType, active, json.Clone())
        {
            SymbolExpression = objectType == "WriteToSymbol" ? GetString(json, "symbolExpression") : null,
            Value = objectType == "WriteToSymbol" ? GetValue(json, "value") : null,
            FunctionName = GetString(json, "fn"),
            Control = GetString(json, "control"),
            TemplateName = GetString(json, "templateName"),
            Parameters = json.TryGetProperty("fnParams", out var parameters) && parameters.ValueKind == JsonValueKind.Array
                ? parameters.EnumerateArray().Select(ToValue).OfType<HmiTriggerValue>().ToList()
                : [],
            Compare = objectType == "SwitchCase" ? GetValue(json, "compare") : null,
            Branches = branches,
            Source = json.TryGetProperty("sourceLines", out var lines) && lines.ValueKind == JsonValueKind.Array
                ? string.Join("\n", lines.EnumerateArray().Select(l => l.ValueKind == JsonValueKind.String ? l.GetString() : l.GetRawText()))
                : null,
            Comment = objectType == "Comment" ? GetString(json, "comment") : null,
        };
    }

    private static bool IsAction(JsonElement element)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty("objectType", out var type)
           && type.ValueKind == JsonValueKind.String
           && type.GetString() is not ("StaticValue" or "Symbol" or "FunctionExpression");

    private static IReadOnlyList<HmiTriggerCondition> ParseConditions(JsonElement list)
        => list.ValueKind != JsonValueKind.Array
            ? []
            : list.EnumerateArray().Where(c => c.ValueKind == JsonValueKind.Object)
                .Select(c => new HmiTriggerCondition(GetValue(c, "compare1"), GetString(c, "compareOperator"), GetValue(c, "compare2"), GetString(c, "logic")))
                .ToList();

    private static HmiTriggerValue? GetValue(JsonElement owner, string property)
        => owner.TryGetProperty(property, out var value) ? ToValue(value) : null;

    private static HmiTriggerValue? ToValue(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object || GetString(value, "objectType") is not { } objectType)
            return null;
        return new HmiTriggerValue(objectType, GetString(value, "valueType"), GetString(value, "symbolExpression"), GetString(value, "functionExpression"),
            value.TryGetProperty("value", out var v) ? v.Clone() : null);
    }

    private static string? GetString(JsonElement owner, string property)
        => owner.ValueKind == JsonValueKind.Object && owner.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static void Collect(HmiTriggerAction action, List<string> symbols, List<string> functions)
    {
        AddExpression(action.SymbolExpression, symbols);
        AddValue(action.Value, symbols);
        AddValue(action.Compare, symbols);
        foreach (var parameter in action.Parameters)
            AddValue(parameter, symbols);
        if (action.ObjectType == "Function" && !string.IsNullOrEmpty(action.FunctionName))
            functions.Add(action.FunctionName);
        if (action.ObjectType == "JavaScript")
            AddBindings(action.Source, symbols);
        foreach (var branch in action.Branches)
        {
            foreach (var condition in branch.Conditions)
            {
                AddValue(condition.Compare1, symbols);
                AddValue(condition.Compare2, symbols);
            }
            AddValue(branch.CaseValue, symbols);
            foreach (var nested in branch.Actions)
                Collect(nested, symbols, functions);
        }
    }

    private static void AddValue(HmiTriggerValue? value, List<string> symbols)
    {
        if (value is null)
            return;
        AddExpression(value.SymbolExpression, symbols);
        AddBindings(value.FunctionExpression, symbols);
    }

    private static void AddExpression(string? expression, List<string> symbols)
    {
        if (!string.IsNullOrWhiteSpace(expression))
            symbols.Add(expression);
    }

    /// <summary>Bindings inside a function expression or script: each outermost one, plus the symbols a %f% wraps.</summary>
    private static void AddBindings(string? text, List<string> symbols)
    {
        foreach (var binding in HmiBindings.Extract(text))
        {
            if (binding.Kind != HmiBindingKind.Function)
                symbols.Add(binding.Text);
        }
    }
}
