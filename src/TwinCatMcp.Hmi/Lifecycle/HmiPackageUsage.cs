using System.Xml.Linq;
using TwinCatMcp.Hmi.Analysis;
using TwinCatMcp.Hmi.Catalog;

namespace TwinCatMcp.Hmi.Lifecycle;

/// <summary>One place a page uses something a package provides.</summary>
/// <param name="What">The control type or function the page uses.</param>
public sealed record HmiPackageUse(string Page, string? ControlId, int Line, string What);

/// <summary>What removing a package would break.</summary>
/// <param name="Uses">Controls of the package placed on pages and its functions called from pages.</param>
/// <param name="Dependents">Other pinned packages whose .nuspec depends on it.</param>
/// <param name="Known">False when the package is not restored, so its controls and functions are unknown.</param>
public sealed record HmiPackageUsageReport(string PackageId, IReadOnlyList<HmiPackageUse> Uses, IReadOnlyList<string> Dependents, bool Known);

/// <summary>
/// Finds where a project uses a NuGet package before it is removed: the control types the catalog attributes to
/// the package (its toolbox category / manifest) placed on pages, its functions called in %f% expressions and Function
/// actions, and the pinned packages that depend on it.
/// </summary>
public static class HmiPackageUsage
{
    public static HmiPackageUsageReport Find(HmiWorkspace workspace, string packageId)
    {
        var catalog = workspace.Catalog;
        var package = catalog.Packages.Find(packageId);
        var types = catalog.ControlTypes
            .Where(t => t.Package is { } p && p.Equals(packageId, StringComparison.OrdinalIgnoreCase))
            .Select(t => t.FullName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var uses = new List<HmiPackageUse>();
        foreach (var (url, page) in workspace.Pages.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
            foreach (var control in page.Controls)
                if (control.Type is { } type && types.Contains(type))
                    uses.Add(new HmiPackageUse(url, control.Id, control.Line, type));
        foreach (var function in catalog.Functions.All.Where(f => !f.IsProjectFunction && f.Source.Equals(packageId, StringComparison.OrdinalIgnoreCase)))
            foreach (var reference in HmiReferences.Find(workspace, HmiReferenceKind.Function, function.FullName))
                uses.Add(new HmiPackageUse(reference.Page, reference.ControlId, reference.Line, function.FullName));

        var dependents = new List<string>();
        foreach (var other in catalog.Packages.Packages.Where(p => !p.Id.Equals(packageId, StringComparison.OrdinalIgnoreCase)))
            if (DependsOn(other, packageId))
                dependents.Add($"{other.Id} {other.Version}");
        return new HmiPackageUsageReport(packageId, uses, dependents, package?.Restored == true);
    }

    /// <summary>True when the restored package's .nuspec lists <paramref name="id"/> as a dependency.</summary>
    internal static bool DependsOn(HmiPackage package, string id)
    {
        if (package.Directory is not { } directory || !Directory.Exists(directory))
            return false;
        try
        {
            foreach (var nuspec in Directory.EnumerateFiles(directory, "*.nuspec"))
            {
                var root = XDocument.Load(nuspec).Root;
                if (root is null)
                    continue;
                if (root.Descendants().Where(e => e.Name.LocalName == "dependency")
                    .Any(e => string.Equals((string?)e.Attribute("id"), id, StringComparison.OrdinalIgnoreCase)))
                    return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException) { }
        return false;
    }
}
