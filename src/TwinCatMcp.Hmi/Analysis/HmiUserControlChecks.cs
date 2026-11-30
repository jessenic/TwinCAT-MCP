using TwinCatMcp.Hmi.Catalog;
using TwinCatMcp.Hmi.Markup;
using TwinCatMcp.Hmi.Project;
using TwinCatMcp.Hmi.Scripts;

namespace TwinCatMcp.Hmi.Analysis;

/// <summary>
/// The user control and script checks of <see cref="HmiPageValidator"/>: hosts against their user control's
/// parameters (UNKNOWN_PARAMETER, REQUIRED_PARAMETER_MISSING) and the project's function descriptions
/// (<see cref="HmiScriptLint"/>: INVALID_FUNCTION_JSON, FUNCTION_DEPENDENCY_TYPE, FUNCTION_NAMESPACE_MISMATCH).
/// </summary>
internal static class HmiUserControlChecks
{
    /// <summary>
    /// A host attribute its user control does not declare: a removed or misspelt parameter (the runtime ignores it,
    /// so the value the page meant to pass never arrives). Null for host and geometry attributes.
    /// </summary>
    public static HmiValidationIssue? UnknownHostAttribute(HmiControlNode host, HmiAttribute attribute, HmiControlDescription userControl, string url)
    {
        var name = HmiAttributeNames.ToShortName(attribute.Name).Replace("-", "", StringComparison.Ordinal).ToLowerInvariant();
        var close = userControl.Parameters
            .Select(p => (Name: p.PropertyName ?? p.HtmlName, Plain: HmiAttributeNames.ToShortName(p.HtmlName).Replace("-", "", StringComparison.Ordinal).ToLowerInvariant()))
            .Select(x => (x.Name, Score: CatalogFiles.Distance(x.Plain, name)))
            .Where(x => x.Score <= Math.Max(2, name.Length / 3)).OrderBy(x => x.Score).Select(x => x.Name).Take(3).ToList();
        return new HmiValidationIssue("UNKNOWN_PARAMETER", HmiIssueSeverity.Warning, url, attribute.Line, host.Id,
            $"'{attribute.Name}' is not a parameter of {userControl.Type.FullName} (or a host attribute), so its value is ignored." +
            (close.Count > 0 ? $" Did you mean {string.Join(", ", close)}?" : userControl.Parameters.Count > 0
                ? $" Parameters: {string.Join(", ", userControl.Parameters.Select(p => p.PropertyName ?? p.HtmlName))}."
                : " The user control declares no parameters."));
    }

    /// <summary>Parameters marked requiredOnCompile that the host does not set.</summary>
    public static IEnumerable<HmiValidationIssue> MissingRequired(HmiControlNode host, HmiControlDescription userControl, string url)
    {
        static string Plain(string s) => s.Replace("-", "", StringComparison.Ordinal).ToLowerInvariant();
        foreach (var parameter in userControl.Parameters.Where(p => p.Required))
        {
            if (host.Attributes.Any(a => Plain(a.Name) == Plain(parameter.HtmlName)))
                continue;
            yield return new HmiValidationIssue("REQUIRED_PARAMETER_MISSING", HmiIssueSeverity.Error, url, host.Line, host.Id,
                $"The host of {userControl.Type.FullName} does not set {parameter.HtmlName} ({parameter.PropertyName}), which the user control requires (requiredOnCompile).");
        }
    }

    /// <summary>Function description and script style problems of the whole project.</summary>
    public static IEnumerable<HmiValidationIssue> Scripts(HmiWorkspace workspace)
    {
        IReadOnlyList<HmiProjectIssue> issues;
        try { issues = HmiScriptLint.Check(workspace.Project, workspace.Catalog.Packages); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { yield break; }
        foreach (var issue in issues)
            yield return new HmiValidationIssue(issue.Code, issue.Severity, issue.Path, null, null, issue.Message);
    }
}
