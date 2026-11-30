using System.Text.Json;

namespace TwinCatMcp.Hmi.Catalog;

/// <summary>An argument of an HMI function as the designer's function editor shows it.</summary>
/// <param name="IsRest">A rest parameter takes any number of trailing values (FormatString's args).</param>
/// <param name="DefaultValue">JSON text of the declared default, or null.</param>
public sealed record HmiFunctionArgument(
    string Name,
    string? DisplayName,
    string? TypeRef,
    string TypeSummary,
    bool Required,
    bool Bindable,
    bool IsRest,
    string? DefaultValue,
    string? Description);

/// <summary>A function usable in %f% expressions and Function trigger actions.</summary>
/// <param name="FullName">Namespace and name ("TcHmi.Functions.Beckhoff.FormatString"), the key the runtime registers.</param>
/// <param name="Source">The package id, or the project-relative URL of the .function.json for a project function.</param>
/// <param name="DescriptionPath">Full path of the .function.json.</param>
public sealed record HmiFunction(
    string FullName,
    string Name,
    string? Namespace,
    string? DisplayName,
    string? Category,
    string? Description,
    IReadOnlyList<HmiFunctionArgument> Arguments,
    string? ReturnTypeRef,
    string ReturnType,
    bool Visible,
    bool IsProjectFunction,
    string Source,
    string DescriptionPath);

/// <summary>
/// Functions from the pinned packages (Manifest.json modules of type Function, plus any other *.function.json in
/// the package's runtime folder, which some packages ship next to a control without listing it) and from the
/// project's own *.function.json files.
///
/// The current .function.json shape nests the function under "function" next to apiVersion, version and
/// dependencyFiles; older hand-written files are flat (name, namespace, arguments at the root). The framework
/// rejects flat files at load, so they are still listed (a page may reference them) with the shape they declare.
/// </summary>
public sealed class HmiFunctionCatalog
{
    /// <summary>ReturnType of a function that declares "returnValue": null (it returns nothing).</summary>
    public const string NoReturnValue = "None";

    private HmiFunctionCatalog(IReadOnlyList<HmiFunction> functions) => All = functions;

    public IReadOnlyList<HmiFunction> All { get; }

    /// <summary>Finds a function by full name or, when unique enough, by short name (case-insensitive).</summary>
    public HmiFunction? Find(string fullOrShortName)
    {
        var key = fullOrShortName.Trim();
        return All.FirstOrDefault(f => string.Equals(f.FullName, key, StringComparison.OrdinalIgnoreCase))
            ?? All.Where(f => string.Equals(f.Name, key, StringComparison.OrdinalIgnoreCase))
                  .OrderBy(f => f.IsProjectFunction) // a project function named like a Beckhoff one is the rarer intent
                  .FirstOrDefault();
    }

    /// <summary>Functions whose name, namespace, category or description contains the text.</summary>
    public IReadOnlyList<HmiFunction> Search(string text) => All
        .Where(f => f.FullName.Contains(text, StringComparison.OrdinalIgnoreCase)
                    || (f.Category?.Contains(text, StringComparison.OrdinalIgnoreCase) ?? false)
                    || (f.Description?.Contains(text, StringComparison.OrdinalIgnoreCase) ?? false))
        .ToList();

    /// <summary>"Did you mean" names for a function that was not found.</summary>
    public IReadOnlyList<string> CloseMatches(string name, int max = 5)
        => CatalogFiles.CloseMatches(name, All.Select(f => (f.Name, f.FullName)), max);

    internal static HmiFunctionCatalog Build(HmiPackageSet packages, string projectDirectory, HmiSchemaResolver schemas, List<string> warnings)
    {
        var functions = new List<HmiFunction>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var package in packages.Packages.Where(p => p.RuntimePath is not null))
        {
            var runtime = package.RuntimePath!;
            var files = new List<string>();
            if (File.Exists(Path.Combine(runtime, "Manifest.json")) && CatalogFiles.TryRead(Path.Combine(runtime, "Manifest.json"), out var manifest, out _))
                foreach (var module in manifest.Array("modules").Where(m => m.Str("type") == "Function"))
                    if (module.Str("descriptionFile") is { } file)
                        files.Add(Path.GetFullPath(Path.Combine(runtime, module.Str("basePath") ?? "", file)));
            files.AddRange(SafeFiles(runtime, "*.function.json"));

            foreach (var file in files.Where(f => seen.Add(f)))
                if (File.Exists(file) && Parse(file, package.Id, isProject: false, schemas, warnings) is { } function)
                    functions.Add(function);
        }

        foreach (var file in CatalogFiles.EnumerateProjectFiles(projectDirectory, "*.function.json"))
            if (seen.Add(Path.GetFullPath(file)) && Parse(file, HmiPaths.RelativeUrl(projectDirectory, file), isProject: true, schemas, warnings) is { } function)
                functions.Add(function);

        return new HmiFunctionCatalog(functions.OrderBy(f => f.FullName, StringComparer.OrdinalIgnoreCase).ToList());
    }

    private static IEnumerable<string> SafeFiles(string directory, string pattern)
    {
        try { return Directory.GetFiles(directory, pattern, SearchOption.AllDirectories).Select(Path.GetFullPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    internal static HmiFunction? Parse(string path, string source, bool isProject, HmiSchemaResolver schemas, List<string> warnings)
    {
        if (!CatalogFiles.TryRead(path, out var root, out var error))
        {
            warnings.Add(error!);
            return null;
        }
        var function = root.Prop("function") is { ValueKind: JsonValueKind.Object } nested ? nested : root;
        var name = function.Str("name");
        if (string.IsNullOrWhiteSpace(name))
        {
            warnings.Add($"{path}: no function name.");
            return null;
        }
        var ns = function.Str("namespace");
        var returnRef = function.Prop("returnValue")?.Str("type") ?? function.Str("returnType");
        // "returnValue": null is how the current shape says "returns nothing" (ActivateRecipe and the other
        // asynchronous functions); only a missing declaration means any value.
        var returnsNothing = returnRef is null && function.Prop("returnValue") is { ValueKind: JsonValueKind.Null };

        var arguments = function.Array("arguments").Select(a =>
        {
            var typeRef = a.Str("type");
            return new HmiFunctionArgument(
                a.Str("name") ?? "",
                a.Str("displayName"),
                typeRef,
                typeRef is null ? "Any" : schemas.Resolve(typeRef).Summary,
                a.Bool("required") ?? false,
                a.Bool("bindable") ?? true,
                a.Bool("restParameter") ?? false,
                a.Raw("defaultValue") is { } d && d != "\"\"" ? d : null,
                NullIfEmpty(a.Str("description")));
        }).ToList();

        return new HmiFunction(
            string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}",
            name,
            NullIfEmpty(ns),
            function.Str("displayName"),
            NullIfEmpty(function.Str("category")),
            NullIfEmpty(function.Str("description")),
            arguments,
            returnRef,
            returnRef is not null ? schemas.Resolve(returnRef).Summary : returnsNothing ? NoReturnValue : "Any",
            function.Bool("visible") ?? true,
            isProject,
            source,
            Path.GetFullPath(path));
    }

    private static string? NullIfEmpty(string? text) => string.IsNullOrWhiteSpace(text) ? null : text;
}
