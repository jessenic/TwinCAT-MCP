using TwinCatMcp.Hmi.Analysis;
using TwinCatMcp.Hmi.Catalog;
using TwinCatMcp.Hmi.Markup;

namespace TwinCatMcp.Hmi.UserControls;

/// <summary>A %pp% reference in a user control's own markup.</summary>
public sealed record HmiParameterReference(string Name, int Line, string? ControlId);

/// <summary>One TcHmiUserControlHost that shows a user control, and how its attributes fit the parameters.</summary>
/// <param name="Unknown">data-tchmi-* attributes that are neither a parameter nor a host attribute (a misspelt or earlier removed parameter); only judged when the catalog describes the host.</param>
/// <param name="Removed">Attributes of parameters removed by the change being judged that the host still passes; found without the catalog.</param>
/// <param name="MissingRequired">Parameters with requiredOnCompile that the host does not set.</param>
/// <param name="Passed">Parameter attribute -> value the host sets.</param>
public sealed record HmiHostUse(
    string PageUrl,
    string HostId,
    int Line,
    IReadOnlyList<string> Unknown,
    IReadOnlyList<string> MissingRequired,
    IReadOnlyDictionary<string, string> Passed,
    IReadOnlyList<string> Removed);

/// <summary>How a user control's parameters are used: %pp% references inside it and the hosts that place it.</summary>
public static class HmiUserControlAnalysis
{
    /// <summary>Attributes of a host that are neither parameters nor control properties.</summary>
    private static readonly HashSet<string> Structural = new(StringComparer.OrdinalIgnoreCase)
    {
        "id", HmiAttributeNames.Type, "data-tchmi-target-user-control", "class", "style",
    };

    /// <summary>Every %pp%Name%/pp% (also inside triggers and function bindings) in a user control's markup.</summary>
    public static IReadOnlyList<HmiParameterReference> ParameterReferences(HmiMarkupDocument userControl)
    {
        var result = new List<HmiParameterReference>();
        foreach (var control in userControl.Controls)
        {
            foreach (var attribute in control.Attributes.Where(a => a.Value.Contains("%pp%", StringComparison.Ordinal)))
            {
                foreach (var binding in HmiBindings.Extract(attribute.Value).Where(b => b.Kind == HmiBindingKind.Parameter))
                {
                    var name = HmiAnalysisText.RootName(binding.Path);
                    if (name.Length > 0 && !name.Contains('%'))
                        result.Add(new HmiParameterReference(name, attribute.Line, control.Id));
                }
            }
        }
        return result;
    }

    /// <summary>%pp% names the markup uses that no parameter declares (one entry per name, first line).</summary>
    public static IReadOnlyList<HmiParameterReference> Undeclared(HmiMarkupDocument userControl, IReadOnlyList<HmiUserControlParameter> parameters)
        => ParameterReferences(userControl)
            .Where(r => HmiUserControlConfigEditor.Find(parameters, r.Name) is null)
            .GroupBy(r => r.Name, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToList();

    /// <summary>The hosts of <paramref name="userControlUrl"/> on <paramref name="pages"/>.</summary>
    /// <param name="isHostAttribute">True for an attribute TcHmiUserControlHost itself has (left, width, visibility …); null when the catalog is not available, then only parameters are judged.</param>
    /// <param name="removedAttributes">Markup names of parameters the change removes; a host that passes one is reported in <see cref="HmiHostUse.Removed"/> whether or not the catalog is available.</param>
    public static IReadOnlyList<HmiHostUse> Hosts(IReadOnlyDictionary<string, HmiMarkupDocument> pages, string userControlUrl,
        IReadOnlyList<HmiUserControlParameter> parameters, Func<string, bool>? isHostAttribute, IReadOnlyCollection<string>? removedAttributes = null)
    {
        var result = new List<HmiHostUse>();
        foreach (var (url, page) in pages.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
        {
            foreach (var host in page.Controls.Where(c => string.Equals(c.Type, HmiControlCatalog.UserControlHostType, StringComparison.Ordinal)))
            {
                var target = host.GetValue("data-tchmi-target-user-control");
                if (target is null || !HmiPaths.ToUrl(target.Trim()).Equals(userControlUrl, StringComparison.OrdinalIgnoreCase))
                    continue;
                result.Add(Judge(url, host, parameters, isHostAttribute, removedAttributes));
            }
        }
        return result;
    }

    public static HmiHostUse Judge(string pageUrl, HmiControlNode host, IReadOnlyList<HmiUserControlParameter> parameters, Func<string, bool>? isHostAttribute,
        IReadOnlyCollection<string>? removedAttributes = null)
    {
        var removedPlain = (removedAttributes ?? []).Select(Plain).ToHashSet(StringComparer.Ordinal);
        var unknown = new List<string>();
        var removed = new List<string>();
        var passed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var attribute in host.Attributes)
        {
            if (Structural.Contains(attribute.Name) || !attribute.Name.StartsWith(HmiAttributeNames.Prefix, StringComparison.OrdinalIgnoreCase)
                || attribute.Name.StartsWith("data-tchmi-creator-", StringComparison.OrdinalIgnoreCase))
                continue;
            var parameter = parameters.FirstOrDefault(p => Plain(p.AttributeName) == Plain(attribute.Name));
            if (parameter is not null)
            {
                passed[parameter.AttributeName] = attribute.IsScriptBlock ? attribute.Value.Trim() : attribute.Value;
                continue;
            }
            // A parameter removed by this change is known exactly: it needs neither the catalog nor the -mode/-unit filter.
            if (removedPlain.Contains(Plain(attribute.Name)))
            {
                removed.Add(attribute.Name);
                continue;
            }
            if (isHostAttribute is null || isHostAttribute(attribute.Name) || attribute.Name.EndsWith("-unit", StringComparison.OrdinalIgnoreCase)
                || attribute.Name.EndsWith("-mode", StringComparison.OrdinalIgnoreCase))
                continue;
            unknown.Add(attribute.Name);
        }
        var missing = parameters.Where(p => p.RequiredOnCompile && !passed.ContainsKey(p.AttributeName)).Select(p => p.AttributeName).ToList();
        return new HmiHostUse(pageUrl, host.Id ?? "(no id)", host.Line, unknown, missing, passed, removed);
    }

    private static string Plain(string attribute) => attribute.Replace("-", "", StringComparison.Ordinal).ToLowerInvariant();
}
