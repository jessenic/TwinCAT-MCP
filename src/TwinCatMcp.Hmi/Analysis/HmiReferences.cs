using TwinCatMcp.Hmi.Markup;

namespace TwinCatMcp.Hmi.Analysis;

/// <summary>What <see cref="HmiReferences.Find"/> looks for.</summary>
public enum HmiReferenceKind
{
    /// <summary>A view or content page: region targets, navigation and tchmiconfig registration.</summary>
    Page,
    /// <summary>A user control: TcHmiUserControlHost elements that place it.</summary>
    UserControl,
    /// <summary>A control id: %ctrl%Id::…%/ctrl% bindings, trigger events it raises and trigger actions that address it.</summary>
    Control,
    /// <summary>A server symbol: %s%…%/s% bindings and trigger symbols (prefix match on the symbol path).</summary>
    Symbol,
    /// <summary>A user control parameter: %pp%Name%/pp% inside user controls, with any index or member after the name.</summary>
    Parameter,
    /// <summary>A function: calls in %f% expressions and Function actions, matched by whole name.</summary>
    Function,
}

/// <summary>One place a target is used.</summary>
/// <param name="Where">The attribute name ("data-tchmi-text"), "trigger onPressed" or "tchmiconfig".</param>
public sealed record HmiReference(string Page, string? ControlId, int Line, string Where, string Text);

/// <summary>
/// Finds where a page, user control, control, symbol, parameter or function is used across a project's pages, so an
/// agent can see what a change would affect before making it. A rename guided by an incomplete list breaks the
/// places it missed, so trigger JSON is searched in full (every string at any depth: fnParams, conditions,
/// SwitchCase, function expressions, JavaScript), and names are matched as whole names, never as substrings.
/// </summary>
public static class HmiReferences
{
    public static IReadOnlyList<HmiReference> Find(HmiWorkspace workspace, HmiReferenceKind kind, string target, int limit = 200)
    {
        var results = new List<HmiReference>();
        var value = target.Trim();
        var targetUrl = HmiPaths.ToUrl(value);

        if (kind == HmiReferenceKind.Page && workspace.Project.Config is { } config)
        {
            foreach (var (list, name) in new[] { (config.Views, "views"), (config.Content, "content"), (config.UserControls, "userControls") })
                foreach (var url in list.Where(u => HmiAnalysisText.UrlMatches(u, targetUrl)))
                    results.Add(new HmiReference("Properties/tchmiconfig.json", null, 0, "tchmiconfig " + name, HmiPaths.ToUrl(url)));
            if (config.StartupView is { } startup && HmiAnalysisText.UrlMatches(startup, targetUrl))
                results.Add(new HmiReference("Properties/tchmiconfig.json", null, 0, "tchmiconfig startupView", startup));
        }

        foreach (var (url, page) in workspace.Pages)
        {
            if (kind == HmiReferenceKind.Parameter && !url.EndsWith(".usercontrol", StringComparison.OrdinalIgnoreCase))
                continue;
            foreach (var control in page.Controls)
            {
                foreach (var attribute in control.Attributes)
                {
                    if (results.Count >= limit)
                        return results;
                    if (attribute.Name.Equals("data-tchmi-trigger", StringComparison.OrdinalIgnoreCase) && attribute.IsScriptBlock)
                    {
                        AddTriggerMatches(results, url, control, attribute, kind, value, limit);
                        continue;
                    }
                    if (Matches(attribute, kind, value, targetUrl))
                        results.Add(new HmiReference(url, control.Id, attribute.Line, attribute.Name, Shorten(attribute.Value)));
                }
            }
        }
        return results;
    }

    private static bool Matches(HmiAttribute attribute, HmiReferenceKind kind, string value, string targetUrl)
    {
        // A script-block attribute (menu data, column definitions…) is JSON whose strings carry the values.
        IReadOnlyList<string> texts = attribute.IsScriptBlock
            ? HmiAnalysisText.JsonStrings(attribute.Value).Select(s => s.Value).ToList()
            : [attribute.Value];
        return MatchesAny(texts, kind, value, targetUrl);
    }

    /// <summary>True when one of <paramref name="texts"/> (an attribute value or a trigger's strings) references the target.</summary>
    private static bool MatchesAny(IEnumerable<string> texts, HmiReferenceKind kind, string value, string targetUrl)
    {
        foreach (var text in texts)
        {
            switch (kind)
            {
                case HmiReferenceKind.Page:
                case HmiReferenceKind.UserControl:
                    // Region targets, navigation and user control hosts name the page by URL, sometimes with a
                    // leading slash, or pass it as a string to a function.
                    if (HmiAnalysisText.UrlMatches(text, targetUrl))
                        return true;
                    if (Bindings(text).Where(b => b.Kind == HmiBindingKind.Function)
                        .Any(b => HmiAnalysisText.StringLiterals(b.Expression).Any(s => HmiAnalysisText.UrlMatches(s, targetUrl))))
                        return true;
                    break;
                case HmiReferenceKind.Control:
                    if (Bindings(text).Any(b => b.Kind == HmiBindingKind.Control && string.Equals(b.ControlId?.Trim(), value, StringComparison.OrdinalIgnoreCase)))
                        return true;
                    break;
                case HmiReferenceKind.Symbol:
                    if (Bindings(text).Any(b => b.Kind == HmiBindingKind.ServerSymbol && SymbolMatches(b.Path, value)))
                        return true;
                    break;
                case HmiReferenceKind.Parameter:
                    if (Bindings(text).Any(b => b.Kind == HmiBindingKind.Parameter && ParameterMatches(b.Path, value)))
                        return true;
                    break;
                case HmiReferenceKind.Function:
                    if (Bindings(text).Where(b => b.Kind == HmiBindingKind.Function)
                        .Any(b => HmiAnalysisText.CallNames(b.Expression).Any(n => HmiAnalysisText.FunctionMatches(n, value))))
                        return true;
                    break;
            }
        }
        return false;
    }

    private static void AddTriggerMatches(List<HmiReference> results, string url, HmiControlNode control, HmiAttribute attribute, HmiReferenceKind kind, string value, int limit)
    {
        HmiTriggerList triggers;
        try { triggers = HmiTriggers.Parse(attribute.Value); }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException) { return; }

        var targetUrl = HmiPaths.ToUrl(value);
        foreach (var e in triggers.Events)
        {
            if (results.Count >= limit)
                return;
            var actions = HmiTriggers.Flatten(e.Actions).ToList();
            // Only this event's own JSON, so a hit names the event that uses the target and not its neighbours.
            var texts = e.Actions.SelectMany(a => HmiAnalysisText.JsonStrings(a.Json)).Select(s => s.Value).Append(e.Event).ToList();
            var hit = kind switch
            {
                HmiReferenceKind.Control => RaisedBy(e, control, value)
                    || actions.Any(a => string.Equals(a.Control?.Trim(), value, StringComparison.OrdinalIgnoreCase))
                    || MatchesAny(texts, kind, value, targetUrl),
                HmiReferenceKind.Function => actions.Any(a => a.FunctionName is { } f && HmiAnalysisText.FunctionMatches(f, value))
                    || MatchesAny(texts, kind, value, targetUrl),
                _ => MatchesAny(texts, kind, value, targetUrl),
            };
            if (hit)
                results.Add(new HmiReference(url, control.Id, attribute.Line, "trigger " + EventLabel(e, control),
                    Shorten(string.Join(", ", actions.Select(a => HmiOutline.SummarizeAction(a)).Where(s => s.Length > 0)))));
        }
    }

    /// <summary>
    /// True when the event is raised by the control <paramref name="id"/>: "Id.onPressed", "%ctrl%Id%/ctrl%.onPressed",
    /// or the designer's "%ctx%owner::id…%/ctx%.onPressed" on the control <paramref name="id"/> itself.
    /// </summary>
    private static bool RaisedBy(HmiTriggerEvent e, HmiControlNode owner, string id)
    {
        if (e.EventName is null)
            return false;
        if (e.IsOwnerEvent)
            return string.Equals(owner.Id, id, StringComparison.OrdinalIgnoreCase);
        var source = e.Source.Trim();
        if (!source.Contains('%'))
            return string.Equals(source, id, StringComparison.OrdinalIgnoreCase);
        return HmiBindings.IsSingleBinding(source, out var binding) && binding.Kind == HmiBindingKind.Control
               && binding.Member is null && string.Equals(binding.ControlId?.Trim(), id, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// "onPressed" for an event of the control itself (either spelling), "Other.onPressed" for another control's
    /// event, and the binding for a symbol-change event.
    /// </summary>
    private static string EventLabel(HmiTriggerEvent e, HmiControlNode owner)
    {
        if (e.EventName is not { } name)
            return Shorten(e.Event);
        if (e.IsOwnerEvent || string.Equals(e.Source.Trim(), owner.Id, StringComparison.OrdinalIgnoreCase))
            return name;
        var source = e.Source.Trim();
        if (HmiBindings.IsSingleBinding(source, out var binding) && binding.Kind == HmiBindingKind.Control && binding.ControlId is { } id)
            source = id.Trim();
        return source + "." + name;
    }

    /// <summary>Exact symbol or anything under it: "PLC1.MAIN.Motor" matches "PLC1.MAIN.Motor::bRun" and "PLC1.MAIN.Motor.bRun".</summary>
    internal static bool SymbolMatches(string symbol, string target)
    {
        var s = symbol.Split('|')[0].Trim();
        return s.Equals(target, StringComparison.OrdinalIgnoreCase)
               || s.StartsWith(target + ".", StringComparison.OrdinalIgnoreCase)
               || s.StartsWith(target + "::", StringComparison.OrdinalIgnoreCase)
               || s.StartsWith(target + "[", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The parameter itself or anything under it, the same rule the validator uses: "MotorNames" matches
    /// "MotorNames[0]", "Axis" matches "Axis::Status", "Recipe" matches "Recipe.fSpeeds[0]".
    /// </summary>
    internal static bool ParameterMatches(string path, string parameter)
        => HmiAnalysisText.RootName(path).Equals(HmiAnalysisText.RootName(parameter), StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<HmiBinding> Bindings(string value)
    {
        // Extract returns nested bindings too (%f%Fn(%s%X%/s%)%/f% gives the function and the symbol).
        return value.Contains('%') ? HmiBindings.Extract(value) : [];
    }

    private static string Shorten(string text)
    {
        var flat = string.Join(' ', text.Split(['\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()));
        return flat.Length > 160 ? flat[..157] + "..." : flat;
    }
}
