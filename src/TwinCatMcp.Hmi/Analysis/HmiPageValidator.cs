using TwinCatMcp.Hmi.Catalog;
using TwinCatMcp.Hmi.Markup;
using TwinCatMcp.Hmi.Project;

namespace TwinCatMcp.Hmi.Analysis;

/// <summary>One finding of <see cref="HmiPageValidator"/>.</summary>
/// <param name="Path">Project URL of the page or file.</param>
public sealed record HmiValidationIssue(string Code, HmiIssueSeverity Severity, string? Path, int? Line, string? ControlId, string Message);

/// <summary>
/// Static checks over a project's pages, against the control catalog of its package versions and the symbols its
/// server maps, plus the project's own consistency checks. Each issue has a code an agent can act on:
/// UNKNOWN_TYPE, UNKNOWN_ATTRIBUTE, DUPLICATE_ATTRIBUTE, COMPLEX_INLINE, DUPLICATE_ID, MISSING_USERCONTROL,
/// UNREGISTERED_USERCONTROL, UNKNOWN_PARAMETER, UNKNOWN_SYMBOL, UNKNOWN_CONTROL, UNKNOWN_FUNCTION, INVALID_TRIGGER,
/// PAGE_NOT_FOUND, PAGE_UNREADABLE, PAGE_SCAN_LIMITED, RESTORE_NEEDED, LEGACY_PROJECT and the
/// <see cref="HmiProject.CheckConsistency"/> codes.
/// <para>
/// Catalog checks (types, attributes, package functions) only run where the catalog can answer them. With packages
/// not restored a type's base chain stops short, so every inherited attribute (left, top, width…) and every Beckhoff
/// function would look unknown: one RESTORE_NEEDED replaces those checks. A 1.10 project has no catalog at all and
/// gets one LEGACY_PROJECT instead. Checks against the project itself (ids, user-control parameters, project
/// functions, symbols, control references) still run in both cases.
/// </para>
/// </summary>
public static class HmiPageValidator
{
    public const string UserControlHost = "TcHmi.Controls.System.TcHmiUserControlHost";
    private const string TargetUserControl = "data-tchmi-target-user-control";
    private const string Trigger = "data-tchmi-trigger";

    // Attributes every element may carry that are not control properties.
    private static readonly HashSet<string> StructuralAttributes = new(StringComparer.OrdinalIgnoreCase)
    {
        "id", "data-tchmi-type", "class", "style", TargetUserControl,
    };

    /// <summary>Validates <paramref name="pages"/> (URLs; all pages when null) and, with <paramref name="includeProject"/>, the project registries.</summary>
    public static IReadOnlyList<HmiValidationIssue> Validate(HmiWorkspace workspace, IEnumerable<string>? pages = null, bool includeProject = true)
    {
        var issues = new List<HmiValidationIssue>();
        var run = new Run(workspace, issues);
        if (run.Legacy)
            issues.Add(new("LEGACY_PROJECT", HmiIssueSeverity.Info, workspace.Project.Name + ".hmiproj", null, null,
                "This is a TwinCAT HMI 1.10 project (legacy control names such as tchmi-textblock, no NuGet packages), so control types, " +
                "attributes and framework functions are not checked. Treat it as read-only or migrate it in the engineering."));
        else if (workspace.Catalog.RestoreNeeded)
            run.ReportRestoreNeeded(null);

        if (includeProject)
        {
            issues.AddRange(workspace.Project.CheckConsistency().Select(i => new HmiValidationIssue(i.Code, i.Severity, i.Path, null, null, i.Message)));
            issues.AddRange(HmiUserControlChecks.Scripts(workspace));
            issues.AddRange(workspace.PageErrors.Select(e => new HmiValidationIssue("PAGE_UNREADABLE", HmiIssueSeverity.Error, e.Url, null, null, e.Message)));
            issues.AddRange(workspace.ScanWarnings.Select(w => new HmiValidationIssue("PAGE_SCAN_LIMITED", HmiIssueSeverity.Warning, null, null, null, w)));
        }

        var selected = new List<KeyValuePair<string, HmiMarkupDocument>>();
        if (pages is null)
            selected.AddRange(workspace.Pages);
        else
        {
            foreach (var requested in pages)
            {
                // A typo, a deleted page or a path outside the project must not read as "validated, no issues".
                var url = HmiPaths.ToUrl(requested ?? "");
                var key = workspace.Pages.Keys.FirstOrDefault(k => k.Equals(url, StringComparison.OrdinalIgnoreCase));
                if (key is null)
                    issues.Add(new("PAGE_NOT_FOUND", HmiIssueSeverity.Error, url, null, null,
                        $"'{requested}' is not a page of this project (a .view, .content or .usercontrol under the project folder), so it was not validated."));
                else if (!selected.Any(p => p.Key == key))
                    selected.Add(new(key, workspace.Pages[key]));
            }
        }

        foreach (var (url, page) in selected)
            run.ValidatePage(url, page);
        return issues;
    }

    /// <summary>The state of one validation: what the project offers to check against, built once for all pages.</summary>
    private sealed class Run
    {
        private readonly HmiWorkspace _workspace;
        private readonly List<HmiValidationIssue> _issues;
        private readonly HmiControlCatalog _catalog;
        private readonly HashSet<string> _registeredUserControls;
        private readonly bool _checkSymbols;
        private readonly HashSet<string> _globalIds;
        private readonly HashSet<string> _projectFunctionNamespaces;
        private bool _restoreReported;

        public Run(HmiWorkspace workspace, List<HmiValidationIssue> issues)
        {
            _workspace = workspace;
            _issues = issues;
            _catalog = workspace.Catalog;
            Legacy = IsLegacy(workspace);
            _registeredUserControls = new(
                (workspace.Project.Config?.UserControls ?? []).Select(HmiPaths.ToUrl), StringComparer.OrdinalIgnoreCase);
            // Without any mapped symbol (no server config in the copy) every binding would look unmapped.
            _checkSymbols = workspace.AllSymbols.Entries.Any(e => e.Mapped);
            // Views and contents share one id space at runtime (a content's controls are addressable from the view
            // that shows it); a user control's own ids are only visible inside that user control.
            _globalIds = new(workspace.Pages.Where(p => !IsUserControl(p.Key)).SelectMany(p => Ids(p.Value)), StringComparer.OrdinalIgnoreCase);
            _projectFunctionNamespaces = new(_catalog.Functions.All.Where(f => f.IsProjectFunction).Select(f => f.Namespace ?? ""), StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>A 1.10 project: there is no catalog for it, so catalog checks would only produce noise.</summary>
        public bool Legacy { get; }

        public void ReportRestoreNeeded(string? missingBase)
        {
            if (_restoreReported)
                return;
            _restoreReported = true;
            _issues.Add(new("RESTORE_NEEDED", HmiIssueSeverity.Warning, "packages.config", null, null,
                (missingBase is null ? "Some packages are not restored" : $"Base type '{missingBase}' is not in the installed packages") +
                ", so control types, inherited attributes and framework functions are not checked. Restore NuGet packages (open the solution in XAE) and validate again."));
        }

        public void ValidatePage(string url, HmiMarkupDocument page)
        {
            var ids = new Dictionary<string, int>(StringComparer.Ordinal);
            var isUserControl = IsUserControl(url);
            var ownParameters = isUserControl ? ParameterNames(_catalog.Describe(url)) : null;
            var visibleIds = isUserControl ? new HashSet<string>(_globalIds.Concat(Ids(page)), StringComparer.OrdinalIgnoreCase) : _globalIds;
            var scope = new PageScope(url, ownParameters, visibleIds);

            foreach (var control in page.Controls)
            {
                if (control.Id is { Length: > 0 } id && ids.TryGetValue(id, out var firstLine))
                    _issues.Add(new("DUPLICATE_ID", HmiIssueSeverity.Error, url, control.Line, id, $"Id '{id}' is used again (first on line {firstLine}); ids must be unique."));
                else if (control.Id is { Length: > 0 } newId)
                    ids[newId] = control.Line;

                CheckDuplicateAttributes(control, url);
                if (!Legacy)
                {
                    var description = DescribeControl(control, url);
                    if (description is not null)
                        CheckAttributes(control, description, url);
                }

                foreach (var attribute in control.Attributes)
                {
                    if (attribute.Name.Equals(Trigger, StringComparison.OrdinalIgnoreCase) && attribute.IsScriptBlock)
                        CheckTriggers(attribute, control, scope);
                    else if (attribute.Value.Contains('%'))
                        CheckAttributeValue(attribute, control, scope);
                }
            }
        }

        private void CheckDuplicateAttributes(HmiControlNode control, string url)
        {
            foreach (var group in control.Attributes.GroupBy(a => a.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
            {
                // The designer leaves these behind (an inline binding next to a script block of the same attribute,
                // grid indexes written twice); which one wins is not something a page should depend on.
                var repeated = group.Skip(1).First();
                var lines = group.Select(a => a.Line).Distinct().ToList();
                _issues.Add(new("DUPLICATE_ATTRIBUTE", HmiIssueSeverity.Warning, url, repeated.Line, control.Id,
                    $"'{group.Key}' is set {group.Count()} times on this element" + (lines.Count > 1 ? $" (lines {string.Join(", ", lines)})" : "") +
                    (group.Any(a => a.IsScriptBlock) && group.Any(a => !a.IsScriptBlock) ? ", inline and as a script block" : "") +
                    "; only one value takes effect. Keep one."));
            }
        }

        private HmiControlDescription? DescribeControl(HmiControlNode control, string url)
        {
            if (control.Type is not { } type)
                return null;

            if (type.Equals(UserControlHost, StringComparison.OrdinalIgnoreCase))
            {
                var target = control.GetValue(TargetUserControl);
                if (string.IsNullOrWhiteSpace(target))
                {
                    _issues.Add(new("MISSING_USERCONTROL", HmiIssueSeverity.Error, url, control.Line, control.Id, "User control host without data-tchmi-target-user-control."));
                    return _catalog.Describe(type);
                }
                var targetUrl = HmiPaths.ToUrl(target);
                var description = _catalog.Describe(targetUrl);
                if (description is null)
                {
                    _issues.Add(new("MISSING_USERCONTROL", HmiIssueSeverity.Error, url, control.Line, control.Id, $"User control '{targetUrl}' does not exist in the project."));
                    return _catalog.Describe(type);
                }
                if (description.Type.IsUserControl && !_registeredUserControls.Contains(targetUrl))
                    _issues.Add(new("UNREGISTERED_USERCONTROL", HmiIssueSeverity.Error, url, control.Line, control.Id,
                        $"User control '{targetUrl}' is not in tchmiconfig.json userControls, so the host renders nothing at runtime."));
                if (description.Type.IsUserControl)
                    _issues.AddRange(HmiUserControlChecks.MissingRequired(control, description, url));
                return description;
            }

            var found = _catalog.Describe(type, out var close);
            if (found is null && !_catalog.RestoreNeeded)
                _issues.Add(new("UNKNOWN_TYPE", HmiIssueSeverity.Error, url, control.Line, control.Id,
                    $"Control type '{type}' is not in the installed packages." + (close.Count > 0 ? $" Did you mean {string.Join(", ", close)}?" : "")));
            return found;
        }

        private void CheckAttributes(HmiControlNode control, HmiControlDescription description, string url)
        {
            // A cut base chain (its package is not restored) lacks every inherited attribute; checking against it
            // would flag left/top/width/height on every user control host.
            var complete = description.MissingBase is null;
            if (!complete)
                ReportRestoreNeeded(description.MissingBase);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var attribute in control.Attributes)
            {
                if (StructuralAttributes.Contains(attribute.Name) || !attribute.Name.StartsWith("data-tchmi-", StringComparison.OrdinalIgnoreCase)
                    || attribute.Name.StartsWith("data-tchmi-creator-", StringComparison.OrdinalIgnoreCase)  // designer-only (creator viewport)
                    || !seen.Add(attribute.Name))  // a repeat is DUPLICATE_ATTRIBUTE, not a second finding of the same kind
                    continue;
                var declared = description.FindAttribute(attribute.Name) ?? FindDashless(description, attribute.Name);
                if (declared is null)
                {
                    // Geometry units and modes pair with attributes the catalog lists without them on some controls.
                    if (complete && description.Type.IsUserControl && !attribute.Name.EndsWith("-unit", StringComparison.OrdinalIgnoreCase))
                        _issues.Add(HmiUserControlChecks.UnknownHostAttribute(control, attribute, description, url)!);
                    else if (complete && !attribute.Name.EndsWith("-unit", StringComparison.OrdinalIgnoreCase))
                        _issues.Add(new("UNKNOWN_ATTRIBUTE", HmiIssueSeverity.Warning, url, attribute.Line, control.Id,
                            $"'{attribute.Name}' is not an attribute of {description.Type.ShortName}."));
                    continue;
                }
                if (declared.IsComplex && !attribute.IsScriptBlock && !HmiBindings.IsSingleBinding(attribute.Value, out _) && attribute.Value.Trim().Length > 0)
                    _issues.Add(new("COMPLEX_INLINE", HmiIssueSeverity.Warning, url, attribute.Line, control.Id,
                        $"'{attribute.Name}' takes {declared.TypeSummary}; write it as a <script data-tchmi-target-attribute> JSON block, not inline."));
            }
        }

        private void CheckAttributeValue(HmiAttribute attribute, HmiControlNode control, PageScope scope)
        {
            var bindings = HmiBindings.Extract(attribute.Value);
            var reported = new HashSet<string>(StringComparer.Ordinal);
            CheckBindings(bindings, control, attribute.Line, scope, reported);
            foreach (var binding in bindings.Where(b => b.Kind == HmiBindingKind.Function))
                foreach (var function in HmiAnalysisText.CatalogCalls(binding.Expression))
                    CheckFunction(function, control, attribute.Line, scope.Url, reported);
        }

        private void CheckTriggers(HmiAttribute attribute, HmiControlNode control, PageScope scope)
        {
            HmiTriggerList triggers;
            try { triggers = HmiTriggers.Parse(attribute.Value); }
            catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException)
            {
                _issues.Add(new("INVALID_TRIGGER", HmiIssueSeverity.Error, scope.Url, attribute.Line, control.Id, "data-tchmi-trigger is not valid JSON: " + ex.Message));
                return;
            }

            var reported = new HashSet<string>(StringComparer.Ordinal);
            foreach (var triggerEvent in triggers.Events)
            {
                // "Btn.onPressed" listens to control Btn; a binding source ("%ctrl%Btn%/ctrl%.onPressed", "%s%X%/s%",
                // the designer's %ctx%owner spelling) is checked with the other bindings below.
                if (triggerEvent.EventName is not null && !triggerEvent.Source.Contains('%'))
                    CheckControlId(triggerEvent.Source.Trim(), control, attribute.Line, scope, reported,
                        $"Trigger event '{triggerEvent.Event}' listens to control '{triggerEvent.Source.Trim()}'");
                foreach (var action in HmiTriggers.Flatten(triggerEvent.Actions))
                {
                    if (action.ObjectType == "ControlApiFunction" && action.Control is { Length: > 0 } target && !target.Contains('%'))
                        CheckControlId(target.Trim(), control, attribute.Line, scope, reported, $"ControlApiFunction calls control '{target.Trim()}'");
                }
            }

            // Every string in the trigger (fnParams, conditions, SwitchCase, functionExpression, JavaScript) may hold bindings.
            var strings = HmiAnalysisText.JsonStrings(attribute.Value);
            var bindings = strings.SelectMany(s => HmiBindings.Extract(s.Value)).ToList();
            CheckBindings(bindings, control, attribute.Line, scope, reported);
            foreach (var function in triggers.FunctionNames)
                CheckFunction(function, control, attribute.Line, scope.Url, reported);
            foreach (var binding in bindings.Where(b => b.Kind == HmiBindingKind.Function))
                foreach (var function in HmiAnalysisText.CatalogCalls(binding.Expression))
                    CheckFunction(function, control, attribute.Line, scope.Url, reported);
        }

        private void CheckFunction(string function, HmiControlNode control, int line, string url, HashSet<string> reported)
        {
            if (Legacy || _catalog.Functions.Find(function) is not null)
                return;
            // Unrestored packages bring no functions; only a name in a project function namespace can be judged.
            if (_catalog.RestoreNeeded && !_projectFunctionNamespaces.Contains(NamespaceOf(function)))
                return;
            if (!reported.Add("f:" + function))
                return;
            _issues.Add(new("UNKNOWN_FUNCTION", HmiIssueSeverity.Warning, url, line, control.Id,
                $"Function '{function}' is not in the packages or the project." +
                (_catalog.Functions.CloseMatches(function) is { Count: > 0 } close ? $" Did you mean {string.Join(", ", close)}?" : "")));
        }

        private void CheckBindings(IEnumerable<HmiBinding> bindings, HmiControlNode control, int line, PageScope scope, HashSet<string> reported)
        {
            foreach (var binding in bindings)
            {
                switch (binding.Kind)
                {
                    case HmiBindingKind.Parameter when scope.Parameters is not null:
                    {
                        var name = HmiAnalysisText.RootName(binding.Path);
                        if (name.Length > 0 && !name.Contains('%') && !scope.Parameters.Contains(name) && !scope.Parameters.Contains(name.Replace("-", "", StringComparison.Ordinal))
                            && reported.Add("pp:" + name))
                            _issues.Add(new("UNKNOWN_PARAMETER", HmiIssueSeverity.Error, scope.Url, line, control.Id,
                                $"%pp%{name}%/pp% is not a parameter declared in the user control's .usercontrol.json."));
                        break;
                    }
                    case HmiBindingKind.ServerSymbol when _checkSymbols:
                    {
                        var symbol = binding.Path.Split('|')[0].Trim();
                        if (symbol.Contains('%') || IsMapped(symbol) || !reported.Add("s:" + symbol))
                            break;
                        var root = HmiAnalysisText.RootName(symbol);
                        if (_workspace.AdsRuntimes.Contains(root))
                            _issues.Add(new("UNKNOWN_SYMBOL", HmiIssueSeverity.Warning, scope.Url, line, control.Id,
                                $"%s%{symbol}%/s% is not mapped in the HMI server. Map it (TwinCAT HMI Configuration) or check the name."));
                        // Server built-ins have no dot (ListUsers, ServerTime::…), and extension symbols
                        // (TcHmiRecipeManagement.Config::…, ADS.…) are the extension's business: neither needs a mapping
                        // here. A dotted path under any other root names a runtime this project does not have (an old
                        // runtime name, another server's prefix), which no binding can resolve.
                        else if (symbol.Split("::")[0].Contains('.') && !IsServerDomain(root))
                            _issues.Add(new("UNKNOWN_SYMBOL", HmiIssueSeverity.Warning, scope.Url, line, control.Id,
                                $"%s%{symbol}%/s% is not mapped in the HMI server, and '{root}' is not an ADS runtime of this project" +
                                (_workspace.AdsRuntimes.Count > 0 ? $" ({string.Join(", ", _workspace.AdsRuntimes.Order(StringComparer.OrdinalIgnoreCase))})" : "") +
                                ". Point the binding at a mapped symbol or map it (TwinCAT HMI Configuration)."));
                        break;
                    }
                    case HmiBindingKind.Control:
                    {
                        if (binding.ControlId is { } id)
                            CheckControlId(id.Trim(), control, line, scope, reported, $"{binding.Text} refers to control '{id.Trim()}'");
                        break;
                    }
                }
            }
        }

        private void CheckControlId(string id, HmiControlNode control, int line, PageScope scope, HashSet<string> reported, string what)
        {
            if (id.Length == 0 || id.Contains('%') || scope.VisibleIds.Contains(id) || !reported.Add("ctrl:" + id))
                return;
            _issues.Add(new("UNKNOWN_CONTROL", HmiIssueSeverity.Warning, scope.Url, line, control.Id,
                $"{what}, which is on no page of the project" + (IsUserControl(scope.Url) ? " or in this user control" : "") +
                ". It was renamed or removed, or lives inside a user control where this page cannot address it."));
        }

        private bool IsServerDomain(string root)
            => root.StartsWith("TcHmi", StringComparison.OrdinalIgnoreCase) || _workspace.ServerDomains.Contains(root);

        private bool IsMapped(string symbol)
        {
            var root = symbol.Split("::")[0].Trim();
            if (_workspace.AllSymbols.Get(root) is { Mapped: true })
                return true;
            // An array element or member of a mapped symbol ("PLC1.MAIN.aValues[2]").
            var bracket = root.IndexOf('[');
            return bracket > 0 && _workspace.AllSymbols.Get(root[..bracket]) is { Mapped: true };
        }
    }

    private sealed record PageScope(string Url, HashSet<string>? Parameters, HashSet<string> VisibleIds);

    private static bool IsUserControl(string url) => url.EndsWith(".usercontrol", StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<string> Ids(HmiMarkupDocument page)
        => page.Controls.Select(c => c.Id).Where(id => !string.IsNullOrWhiteSpace(id)).Select(id => id!.Trim());

    private static string NamespaceOf(string function)
    {
        var dot = function.LastIndexOf('.');
        return dot < 0 ? "" : function[..dot];
    }

    /// <summary>
    /// A 1.10 project: detected generation 1.10, the 1.10 package folder (.hmipkgs) or the 1.10 control spelling
    /// (data-tchmi-type="tchmi-textblock" instead of TcHmi.Controls.Beckhoff.TcHmiTextblock) on most controls. One stray
    /// legacy element pasted into a current project must not switch off every catalog check, so the spelling counts
    /// only when it is the majority.
    /// </summary>
    internal static bool IsLegacy(HmiWorkspace workspace)
    {
        if (workspace.Project.Generation == "1.10" || Directory.Exists(Path.Combine(workspace.Project.Directory, ".hmipkgs")))
            return true;
        var types = workspace.Pages.Values.SelectMany(p => p.Controls).Select(c => c.Type).OfType<string>().ToList();
        return types.Count > 0 && types.Count(t => t.StartsWith("tchmi-", StringComparison.OrdinalIgnoreCase)) * 2 > types.Count;
    }

    // User control hosts carry parameters the designer writes without dashes ("data-tchmi-textfontsize").
    private static HmiControlAttribute? FindDashless(HmiControlDescription description, string name)
    {
        var key = name.Replace("-", "", StringComparison.Ordinal);
        return description.Attributes.FirstOrDefault(a => a.HtmlName.Replace("-", "", StringComparison.Ordinal).Equals(key, StringComparison.OrdinalIgnoreCase));
    }

    private static HashSet<string>? ParameterNames(HmiControlDescription? description)
    {
        if (description is null || !description.Type.IsUserControl)
            return null;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var attribute in description.Attributes.Where(a => string.Equals(a.DeclaredIn, description.Type.FullName, StringComparison.OrdinalIgnoreCase)))
        {
            if (attribute.PropertyName is { } property) names.Add(property);
            names.Add(HmiAttributeNames.ToShortName(attribute.HtmlName));
            names.Add(HmiAttributeNames.ToShortName(attribute.HtmlName).Replace("-", "", StringComparison.Ordinal));
        }
        return names;
    }
}
