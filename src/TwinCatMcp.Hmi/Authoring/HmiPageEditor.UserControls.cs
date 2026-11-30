using System.Text.Json;
using TwinCatMcp.Hmi.Catalog;
using TwinCatMcp.Hmi.Markup;

namespace TwinCatMcp.Hmi.Authoring;

/// <summary>What add_usercontrol needs to know about the project's user controls.</summary>
/// <param name="PageUrl">The page being edited (a user control cannot place itself).</param>
/// <param name="Registered">tchmiconfig.json userControls as URLs; null when the registry cannot be read.</param>
/// <param name="Available">Every user control of the project (URLs), for did-you-mean.</param>
/// <param name="Usage">How the existing instances of a user control are sized (<see cref="HmiControlCatalog.UserControlUsage"/>).</param>
public sealed record HmiUserControlPlacement(
    string? PageUrl,
    IReadOnlySet<string>? Registered,
    IReadOnlyList<string> Available,
    Func<string, HmiUserControlUsage?> Usage);

public sealed partial class HmiPageEditor
{
    /// <summary>
    /// {op:add_usercontrol, userControl, id?, parent?, before?|after?, left?, top?, width?, height?, parameters?:{name: value}, attributes?}
    /// places a user control the way the designer does: a TcHmiUserControlHost whose data-tchmi-target-user-control
    /// is the user control's path, its parameters as attributes of the host (each parameter's data-tchmi-… name from
    /// the .usercontrol.json, values type-checked against the parameter's type), and the parameter defaults the
    /// designer writes into a new instance. An unknown parameter is refused with the closest names; a required
    /// parameter (requiredOnCompile) must be given. The size defaults to the size the project's other instances use,
    /// else the user control's own size.
    /// </summary>
    private string AddUserControl(string text, JsonElement op)
    {
        var doc = Parse(text);
        var nl = HmiFileText.NewLineOf(text);
        var placement = context.UserControls;
        var requested = String(op, "userControl") ?? String(op, "target")
            ?? throw new HmiEditException("missing \"userControl\": the user control's path, e.g. \"Controls/Motor.usercontrol\".");
        var url = HmiPaths.ToUrl(requested.Trim());
        if (!url.EndsWith(".usercontrol", StringComparison.OrdinalIgnoreCase))
            url += ".usercontrol";
        var description = context.Describe(url);
        if (description is null || !description.Type.IsUserControl)
        {
            var close = (placement?.Available ?? [])
                .Select(a => (Url: a, Score: Distance(Path.GetFileNameWithoutExtension(a).ToLowerInvariant(), Path.GetFileNameWithoutExtension(url).ToLowerInvariant())))
                .Where(x => x.Score <= Math.Max(2, Path.GetFileNameWithoutExtension(url).Length / 3)).OrderBy(x => x.Score).Select(x => x.Url).Take(5).ToList();
            throw new HmiEditException($"no user control '{url}' in the project" +
                                       (close.Count > 0 ? $" (did you mean {string.Join(", ", close)}?)" : placement?.Available is { Count: > 0 } all ? $"; user controls: {string.Join(", ", all.Take(20))}" : "") +
                                       ". Create one with create_hmi_item kind=usercontrol.");
        }
        url = description.Type.FullName;
        if (placement?.PageUrl is { } page && page.Equals(url, StringComparison.OrdinalIgnoreCase))
            throw new HmiEditException($"'{url}' cannot be placed inside itself.");
        if (placement?.Registered is { } registered && !registered.Contains(url))
            _warnings.Add($"'{url}' is not in tchmiconfig.json userControls, so the host renders nothing at runtime (\"Required TargetUserControl … is missing\"); it was created outside the IDE. Re-add it in XAE.");

        var (parent, anchor) = Placement(doc, op, defaultParent: doc.Root);
        var id = String(op, "id") is { } wanted ? CheckNewId(doc, wanted) : NewId(doc, description.Type.ShortName);
        _allocated.Add(id);

        var values = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in new[] { "left", "top", "width", "height" })
            if (op.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null)
                values[name] = v;
        if (op.TryGetProperty("attributes", out var attributes))
        {
            if (attributes.ValueKind != JsonValueKind.Object)
                throw new HmiEditException("\"attributes\" must be an object of host attribute: value (left, width, visibility …); parameters go in \"parameters\".");
            foreach (var a in attributes.EnumerateObject())
                values[a.Name] = a.Value;
        }

        var parameters = description.Parameters;
        var problems = new List<string>();
        var given = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (op.TryGetProperty("parameters", out var passed) && passed.ValueKind != JsonValueKind.Null)
        {
            if (passed.ValueKind != JsonValueKind.Object)
                throw new HmiEditException("\"parameters\" must be an object of parameter name: value, e.g. {\"Speed\": \"%s%PLC1.MAIN.rSpeed%/s%\", \"Caption\": \"M1\"}.");
            foreach (var p in passed.EnumerateObject())
            {
                var parameter = FindParameter(parameters, p.Name);
                if (parameter is null)
                {
                    problems.Add($"'{p.Name}' is not a parameter of {description.Type.ShortName}" + CloseParameters(parameters, p.Name));
                    continue;
                }
                if (!given.Add(parameter.HtmlName))
                {
                    problems.Add($"parameter {parameter.PropertyName ?? parameter.HtmlName} is given twice");
                    continue;
                }
                values[parameter.HtmlName] = p.Value;
            }
        }
        foreach (var key in values.Keys.ToList())
            if (FindParameter(parameters, key) is { } parameter && !key.Equals(parameter.HtmlName, StringComparison.OrdinalIgnoreCase))
            {
                // A parameter passed through "attributes" under another spelling: the .usercontrol.json name wins.
                values[parameter.HtmlName] = values[key];
                values.Remove(key);
                given.Add(parameter.HtmlName);
            }
            else if (FindParameter(parameters, key) is { } same)
            {
                given.Add(same.HtmlName);
            }

        // The designer writes each parameter's default into a new instance.
        foreach (var parameter in parameters.Where(p => !p.ReadOnly && p.DefaultValue is not null && !given.Contains(p.HtmlName)))
        {
            using var document = JsonDocument.Parse(parameter.DefaultValue!);
            var value = document.RootElement;
            if (value.ValueKind == JsonValueKind.Null)
                continue;
            values[parameter.HtmlName] = value.ValueKind == JsonValueKind.Number && value.GetDouble() is var d && d == Math.Floor(d) && Math.Abs(d) < 1e15
                ? Number(d) : value.Clone();
        }
        foreach (var parameter in parameters.Where(p => p.Required && !values.ContainsKey(p.HtmlName)))
            problems.Add($"parameter {parameter.PropertyName ?? parameter.HtmlName} is required (requiredOnCompile) and has no value");
        var parameterList = $" Parameters of {description.Type.ShortName}: " +
                            (parameters.Count == 0 ? "none" : string.Join(", ", parameters.Select(p => $"{p.PropertyName ?? p.HtmlName} ({p.TypeSummary}{(p.Required ? ", required" : "")})"))) + ".";
        if (problems.Count > 0)
            throw new HmiEditException(string.Join("; ", problems) + "." + parameterList);

        void Default(string name, double value)
        {
            var attribute = HmiAttributeNames.ToAttributeName(name);
            if (!values.Keys.Any(k => AttributeNameOf(description, k).Equals(attribute, StringComparison.OrdinalIgnoreCase)))
                values[name] = Number(value);
        }
        Default("left", 0);
        Default("top", 0);
        var usage = placement?.Usage(url);
        var size = usage?.CommonSize is { } common
                   && (usage.CommonSizeCount >= 2 || usage.CommonSizeCount == usage.Instances || description.Type.DefaultSize is null
                       || description.Type.DefaultSizeSource?.Contains("designer's default", StringComparison.Ordinal) == true)
            ? common
            : description.Type.DefaultSize;
        if (size is not null)
        {
            Default("width", size.Width);
            Default("height", size.Height);
        }

        List<ResolvedValue> resolved;
        try { resolved = Resolve(description, id, values, existing: null); }
        catch (HmiEditException ex) { throw new HmiEditException(ex.Message + parameterList); }
        var inline = new List<KeyValuePair<string, string>> { new("data-tchmi-target-user-control", url) };
        var scripts = new List<KeyValuePair<string, string>>();
        foreach (var value in resolved.Where(v => !v.Remove))
        {
            if (value.Script is { } json)
                scripts.Add(new(value.Name, HmiMarkupWriter.FormatJson(json, nl)));
            else
                inline.Add(new(value.Name, value.Inline!));
        }
        var markup = HmiMarkupWriter.Control(id, HmiControlCatalog.UserControlHostType, inline, scripts, nl);
        var result = HmiTextEdit.Apply(text, [Insertion(text, parent, anchor, markup, nl)]);
        var count = resolved.Count(r => parameters.Any(p => p.HtmlName.Equals(r.Name, StringComparison.OrdinalIgnoreCase)));
        _changes.Add($"add user control {url} as '{id}' to '{parent.Id ?? parent.TagName}' with {count} parameter value(s)");
        return result;
    }

    /// <summary>The description that applies to a control: for a user control host its user control (parameters included).</summary>
    private HmiControlDescription? DescribeNode(HmiControlNode node)
    {
        if (node.Type is not { } type)
            return null;
        if (string.Equals(type, HmiControlCatalog.UserControlHostType, StringComparison.Ordinal)
            && node.GetValue("data-tchmi-target-user-control") is { Length: > 0 } target
            && context.Describe(HmiPaths.ToUrl(target.Trim())) is { Type.IsUserControl: true } userControl)
            return userControl;
        return context.Describe(type);
    }

    /// <summary>A parameter by property name, markup name (with or without dashes or prefix) or display name.</summary>
    private static HmiControlAttribute? FindParameter(IReadOnlyList<HmiControlAttribute> parameters, string key)
    {
        static string Plain(string s) => s.Replace("-", "", StringComparison.Ordinal).ToLowerInvariant();
        var name = key.Trim();
        var attribute = name.StartsWith(HmiAttributeNames.Prefix, StringComparison.OrdinalIgnoreCase) ? name : HmiAttributeNames.Prefix + name;
        return parameters.FirstOrDefault(p => string.Equals(p.PropertyName, name, StringComparison.Ordinal))
               ?? parameters.FirstOrDefault(p => string.Equals(p.PropertyName, name, StringComparison.OrdinalIgnoreCase))
               ?? parameters.FirstOrDefault(p => string.Equals(p.HtmlName, attribute, StringComparison.OrdinalIgnoreCase))
               ?? parameters.FirstOrDefault(p => Plain(p.HtmlName) == Plain(attribute))
               ?? parameters.FirstOrDefault(p => string.Equals(p.DisplayName, name, StringComparison.OrdinalIgnoreCase));
    }

    private static string CloseParameters(IReadOnlyList<HmiControlAttribute> parameters, string key)
    {
        var wanted = key.Replace("-", "", StringComparison.Ordinal).ToLowerInvariant();
        if (wanted.StartsWith("datatchmi", StringComparison.Ordinal))
            wanted = wanted["datatchmi".Length..];
        var close = parameters
            .Select(p => (Name: p.PropertyName ?? p.HtmlName, Plain: (p.PropertyName ?? HmiAttributeNames.ToShortName(p.HtmlName)).Replace("-", "", StringComparison.Ordinal).ToLowerInvariant()))
            .Select(x => (x.Name, Score: x.Plain.Contains(wanted, StringComparison.Ordinal) || wanted.Contains(x.Plain, StringComparison.Ordinal) ? 0 : Distance(x.Plain, wanted)))
            .Where(x => x.Score <= Math.Max(2, wanted.Length / 3)).OrderBy(x => x.Score).Select(x => x.Name).Take(3).ToList();
        return close.Count > 0 ? $" (did you mean {string.Join(", ", close)}?)" : "";
    }
}
