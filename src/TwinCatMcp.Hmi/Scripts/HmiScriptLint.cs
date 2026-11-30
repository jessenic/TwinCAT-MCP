using System.Text.Json;
using System.Text.RegularExpressions;
using TwinCatMcp.Hmi.Catalog;
using TwinCatMcp.Hmi.Project;

namespace TwinCatMcp.Hmi.Scripts;

/// <summary>
/// Static checks of a project's functions and scripts that make the framework drop or fail a function without an
/// error at build time:
/// <list type="bullet">
/// <item>INVALID_FUNCTION_JSON (error): a .function.json that is not JSON or does not follow the Framework package's
/// FunctionDescription.Schema.json; the framework silently drops it at load.</item>
/// <item>FUNCTION_DEPENDENCY_TYPE (error): a dependency type that does not fit the script style. A namespace script
/// loaded as EsModule creates its own TcHmi object inside the module and registers nothing; an ES module loaded as
/// JavaScript fails at its first import.</item>
/// <item>FUNCTION_NAMESPACE_MISMATCH (warning): the script registers a name or namespace other than its
/// .function.json declares, or (namespace style) passes a function from another namespace.</item>
/// <item>ESM_IN_MODULE_NONE (error): module syntax in a script of a module:none project.</item>
/// </list>
/// </summary>
public static partial class HmiScriptLint
{
    /// <summary>import statements and re-exports at the start of a line; a namespace script's "export function" inside a module is not module syntax.</summary>
    [GeneratedRegex(@"^\s*(import\s+(?:type\s+)?(?:[\w*{}\s,]+\s+from\s+)?['""]|import\s*\{|export\s+(?:type\s+)?(?:\*|\{[^}]*\})\s*(?:as\s+\w+\s+)?from\s+['""]|export\s+default\b)", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex ModuleSyntaxPattern();

    [GeneratedRegex(@"registerFunctionEx\s*\(\s*(?<q1>['""])(?<name>[^'""]+)\k<q1>\s*,\s*(?<q2>['""])(?<ns>[^'""]+)\k<q2>\s*,\s*(?<fn>[\w$.]+)", RegexOptions.CultureInvariant)]
    private static partial Regex RegisterCall();

    /// <summary>The first module statement in <paramref name="script"/> (comments ignored), or null.</summary>
    public static string? ModuleSyntax(string script)
    {
        var match = ModuleSyntaxPattern().Match(StripComments(script));
        return match.Success ? match.Value.Trim() : null;
    }

    /// <summary>registerFunctionEx calls of a script: (name, namespace, function expression).</summary>
    public static IReadOnlyList<(string Name, string Namespace, string Function)> Registrations(string script)
        => RegisterCall().Matches(StripComments(script)).Select(m => (m.Groups["name"].Value, m.Groups["ns"].Value, m.Groups["fn"].Value)).ToList();

    /// <summary>Checks every .function.json of the project (or those of <paramref name="onlyUrls"/>'s scripts) and the scripts in <paramref name="scriptUrls"/>.</summary>
    public static IReadOnlyList<HmiProjectIssue> Check(HmiProject project, HmiPackageSet packages, IReadOnlyCollection<string>? scriptUrls = null)
    {
        var issues = new List<HmiProjectIssue>();
        var style = HmiScriptTemplates.StyleOf(project.Tsconfig?.Module);
        var wanted = scriptUrls?.Select(u => Stem(HmiPaths.ToUrl(u))).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var file in CatalogFiles.EnumerateProjectFiles(project.Directory, "*.function.json"))
        {
            var url = HmiPaths.RelativeUrl(project.Directory, file);
            var stem = url[..^".function.json".Length];
            if (wanted is not null && !wanted.Contains(stem))
                continue;
            CheckFunction(project.Directory, url, file, style, packages, issues, project.Config);
        }
        if (scriptUrls is not null && style == HmiScriptStyle.Namespace)
        {
            foreach (var url in scriptUrls.Select(HmiPaths.ToUrl).Where(u => u.EndsWith(".ts", StringComparison.OrdinalIgnoreCase) && !u.EndsWith(".d.ts", StringComparison.OrdinalIgnoreCase)))
            {
                var full = HmiPaths.FullPath(project.Directory, url);
                if (File.Exists(full) && ModuleSyntax(File.ReadAllText(full)) is { } statement)
                    issues.Add(new("ESM_IN_MODULE_NONE", HmiIssueSeverity.Error, url,
                        $"'{url}' uses module syntax ('{statement}') but tsconfig module is none; it compiles but fails at load. Write it as a namespace script with registerFunctionEx."));
            }
        }
        return issues;
    }

    private static void CheckFunction(string directory, string url, string file, HmiScriptStyle style, HmiPackageSet packages, List<HmiProjectIssue> issues, HmiConfig? config = null)
    {
        string text;
        try { text = File.ReadAllText(file); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }
        var check = HmiFrameworkSchemas.Check(text, packages, HmiFrameworkSchemas.FunctionDescription);
        if (check.ParseError is { } parse)
        {
            issues.Add(new("INVALID_FUNCTION_JSON", HmiIssueSeverity.Error, url, $"'{url}' is not valid JSON ({parse}); the framework drops the function."));
            return;
        }
        if (check.Errors.Count > 0)
            issues.Add(new("INVALID_FUNCTION_JSON", HmiIssueSeverity.Error, url,
                $"'{url}' does not follow FunctionDescription.Schema.json, so the framework drops the function at load: {string.Join("; ", check.Errors.Take(5))}" +
                (check.Errors.Count > 5 ? $" (+{check.Errors.Count - 5} more)" : "") + "."));

        using var document = JsonDocument.Parse(text, HmiJsonSchema.Options);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            return;
        var function = root.TryGetProperty("function", out var f) && f.ValueKind == JsonValueKind.Object ? f : (JsonElement?)null;
        var name = function?.TryGetProperty("name", out var n) == true && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
        var ns = function?.TryGetProperty("namespace", out var s) == true && s.ValueKind == JsonValueKind.String ? s.GetString() : null;

        var folder = Path.GetDirectoryName(file)!;
        var stem = url[..^".function.json".Length];
        var tsFull = HmiPaths.FullPath(directory, stem + ".ts");
        var jsFull = HmiPaths.FullPath(directory, stem + ".js");
        var source = File.Exists(tsFull) ? tsFull : File.Exists(jsFull) ? jsFull : null;
        var sourceText = source is null ? null : SafeRead(source);
        var isModule = sourceText is not null && ModuleSyntax(sourceText) is not null;

        if (root.TryGetProperty("dependencyFiles", out var dependencies) && dependencies.ValueKind == JsonValueKind.Array)
        {
            foreach (var dependency in dependencies.EnumerateArray())
            {
                if (dependency.ValueKind != JsonValueKind.Object || !dependency.TryGetProperty("type", out var t) || t.ValueKind != JsonValueKind.String)
                    continue;
                var type = t.GetString();
                var dependencyName = dependency.TryGetProperty("name", out var dn) && dn.ValueKind == JsonValueKind.String ? dn.GetString() : null;
                if (dependencyName is null || !dependencyName.EndsWith(".js", StringComparison.OrdinalIgnoreCase)
                    || !Path.GetFullPath(Path.Combine(folder, dependencyName)).Equals(Path.GetFullPath(jsFull), StringComparison.OrdinalIgnoreCase))
                    continue;
                if (type == "EsModule" && style == HmiScriptStyle.Namespace && sourceText is not null && !isModule && sourceText.Contains("module TcHmi", StringComparison.Ordinal))
                    issues.Add(new("FUNCTION_DEPENDENCY_TYPE", HmiIssueSeverity.Error, url,
                        $"'{url}' loads '{dependencyName}' as EsModule, but the script is a namespace script (module none): inside an ES module it builds its own TcHmi object and registers nothing. Use type JavaScript."));
                var jsUrl = HmiPaths.RelativeUrl(directory, jsFull);
                var registeredAs = config?.DependencyFiles.FirstOrDefault(d => HmiPaths.ToUrl(d.Name).Equals(jsUrl, StringComparison.OrdinalIgnoreCase))?.Type;
                if (registeredAs is not null && type is not null && !registeredAs.Equals(type, StringComparison.Ordinal))
                    issues.Add(new("FUNCTION_DEPENDENCY_TYPE", HmiIssueSeverity.Error, url,
                        $"tchmiconfig.json loads '{jsUrl}' as {registeredAs} but '{url}' declares {type}; the IDE takes the type from the script's 'Include As' property ({(type == "EsModule" ? "JavascriptModule" : "Javascript")} needed). Change it in XAE."));
                if (type == "JavaScript" && isModule)
                    issues.Add(new("FUNCTION_DEPENDENCY_TYPE", HmiIssueSeverity.Error, url,
                        $"'{url}' loads '{dependencyName}' as JavaScript, but the script imports modules; a classic script fails at its first import. Use type EsModule."));
            }
        }

        if (sourceText is null || name is null || ns is null)
            return;
        var registrations = Registrations(sourceText);
        var sourceUrl = HmiPaths.RelativeUrl(directory, source!);
        if (registrations.Count == 0)
        {
            issues.Add(new("FUNCTION_NAMESPACE_MISMATCH", HmiIssueSeverity.Warning, url,
                $"'{sourceUrl}' has no registerFunctionEx('{name}', '{ns}', …) call, so the function described by '{url}' is never registered."));
            return;
        }
        if (!registrations.Any(r => r.Name == name && r.Namespace == ns))
        {
            var r = registrations[0];
            issues.Add(new("FUNCTION_NAMESPACE_MISMATCH", HmiIssueSeverity.Warning, url,
                $"'{sourceUrl}' registers '{r.Namespace}.{r.Name}' but '{url}' declares '{ns}.{name}'; bindings that use the declared name find no function."));
            return;
        }
        var own = registrations.First(r => r.Name == name && r.Namespace == ns);
        if (own.Function.StartsWith("TcHmi.Functions.", StringComparison.Ordinal) && own.Function != ns + "." + name)
            issues.Add(new("FUNCTION_NAMESPACE_MISMATCH", HmiIssueSeverity.Warning, url,
                $"'{sourceUrl}' registers '{ns}.{name}' with the function '{own.Function}'; for a namespace script it should be '{ns}.{name}' (the module the function is declared in)."));
    }

    private static string? SafeRead(string path)
    {
        try { return File.ReadAllText(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static string Stem(string url)
    {
        foreach (var extension in new[] { ".function.json", ".ts", ".js" })
            if (url.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
                return url[..^extension.Length];
        return url;
    }

    // Line and block comments, keeping line numbers.
    internal static string StripComments(string text)
        => Regex.Replace(text, @"/\*.*?\*/|//[^\n]*", m => new string('\n', m.Value.Count(c => c == '\n')), RegexOptions.Singleline);
}
