using System.Text.Json;
using System.Text.RegularExpressions;
using TwinCatMcp.Hmi.Analysis;
using TwinCatMcp.Hmi.Authoring;
using TwinCatMcp.Hmi.Markup;
using TwinCatMcp.Hmi.Project;

namespace TwinCatMcp.Hmi.Lifecycle;

/// <summary>What a project path names, for delete and rename.</summary>
public enum HmiLifecycleKind
{
    View,
    Content,
    UserControl,
    /// <summary>A .ts or .js with a .function.json (function or code-behind).</summary>
    Function,
    /// <summary>A .ts or .js without a .function.json.</summary>
    Script,
    /// <summary>Any other file (stylesheet, image, theme, localization …).</summary>
    File,
    Folder,
}

/// <summary>
/// One project item and the files that go with it.
/// </summary>
/// <param name="Url">The item ("Pages/Motors.content", "Functions/FormatSpeed.ts", "Pages" for a folder).</param>
/// <param name="Dependents">Project items that belong to it and go with it: a user control's .usercontrol.json, a function's .function.json; for a folder, every file under it.</param>
/// <param name="Generated">Compiler output next to a .ts (.js, .js.map, .d.ts) that is not a project item of its own.</param>
/// <param name="FunctionName">For a function: its name in the .function.json (else the file name).</param>
/// <param name="FunctionNamespace">For a function: its namespace in the .function.json, if any.</param>
public sealed record HmiItemInfo(
    string Url,
    HmiLifecycleKind Kind,
    IReadOnlyList<string> Dependents,
    IReadOnlyList<string> Generated,
    string? FunctionName = null,
    string? FunctionNamespace = null)
{
    /// <summary>Every file the item consists of, main file first (none for a folder itself).</summary>
    public IReadOnlyList<string> Files => Kind == HmiLifecycleKind.Folder ? [.. Dependents, .. Generated] : [Url, .. Dependents, .. Generated];

    public bool IsPage => Kind is HmiLifecycleKind.View or HmiLifecycleKind.Content or HmiLifecycleKind.UserControl;

    /// <summary>The function's full name as pages call it ("TcHmi.Functions.HMI.FormatSpeed"), or its bare name.</summary>
    public string? QualifiedFunctionName => FunctionName is null ? null : FunctionNamespace is { Length: > 0 } ns ? ns + "." + FunctionName : FunctionName;
}

/// <summary>A delete as planned: what goes, what uses it, and why it may not go.</summary>
/// <param name="References">Places outside the deleted files that use the item (pages, scripts, theme registration).</param>
/// <param name="Refusals">Reasons the delete is not allowed at all (startup view, login page, never-written paths); force does not override them.</param>
/// <param name="Registry">tchmiconfig entries the IDE is expected to drop.</param>
public sealed record HmiDeletePlan(HmiItemInfo Item, IReadOnlyList<HmiReference> References, IReadOnlyList<string> Refusals, IReadOnlyList<string> Registry)
{
    public IReadOnlyList<string> Files => Item.Files;
}

/// <summary>One page whose references a rename rewrites.</summary>
public sealed record HmiRenameEdit(string Page, int Rewritten, IReadOnlyList<string> Places);

/// <summary>A rename or move as planned.</summary>
/// <param name="NewDependents">The dependents' new paths, in the order of <see cref="HmiItemInfo.Dependents"/>.</param>
/// <param name="SameFolder">True when only the file name changes (the IDE renames the item); false for a move to another folder.</param>
/// <param name="Edits">Pages whose references are rewritten (page protocol).</param>
/// <param name="Leftovers">References that will not be rewritten (a path spelled differently, scripts): fix them by hand.</param>
/// <param name="ChangesStartupView">The item is the startup view, which is set to the new path through the IDE.</param>
public sealed record HmiRenamePlan(
    HmiItemInfo Item,
    string NewUrl,
    IReadOnlyList<string> NewDependents,
    bool SameFolder,
    IReadOnlyList<HmiRenameEdit> Edits,
    IReadOnlyList<HmiReference> Leftovers,
    bool ChangesStartupView,
    IReadOnlyList<string> Refusals)
{
    /// <summary>The startup view value to set through the IDE (the new path, spelled like the old value), or null.</summary>
    public string? NewStartupView { get; init; }

    /// <summary>The login page value to set through the IDE, or null when the item is not the login page.</summary>
    public string? NewLoginPage { get; init; }

    public bool ChangesLoginPage => NewLoginPage is not null;

    /// <summary>For a function: its new name (the new file name) and qualified name.</summary>
    public string? NewFunctionName { get; init; }

    public string? NewQualifiedFunctionName { get; init; }

    /// <summary>The IDE mechanism: ITcHmiItem.Name for a page, user control or file in its folder; else staged copies, AddExistingItem_2 and DeleteChild.</summary>
    public bool RenamesInPlace => SameFolder && Item.Kind != HmiLifecycleKind.Function;
}

/// <summary>
/// Planning for delete_hmi_item and rename_hmi_item, from the files alone (no IDE): which files an item consists
/// of, who uses it, what must never be removed, and which page references a rename rewrites.
/// </summary>
public static partial class HmiItemLifecycle
{
    private static readonly string[] GeneratedExtensions = [".js", ".js.map", ".d.ts"];

    /// <summary>
    /// Describes the item at <paramref name="url"/>. Throws <see cref="ArgumentException"/> for a path that is neither a
    /// file nor a folder of the project, and for parts of an item that only go with their owner (a .usercontrol.json,
    /// a .function.json, the compiled .js of a .ts).
    /// </summary>
    public static HmiItemInfo Describe(HmiProject project, string url)
    {
        url = HmiPaths.ToUrl(url.Trim()).TrimEnd('/');
        var full = HmiPaths.FullPath(project.Directory, url);
        var items = project.Items.Select(i => i.Url).ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool Exists(string u) => File.Exists(HmiPaths.FullPath(project.Directory, u)) || items.Contains(u);

        if (Directory.Exists(full))
        {
            var files = new List<string>();
            foreach (var file in EnumerateFiles(full))
                files.Add(HmiPaths.RelativeUrl(project.Directory, file));
            // Project items under the folder that are missing on disk still go with it.
            files.AddRange(items.Where(i => i.StartsWith(url + "/", StringComparison.OrdinalIgnoreCase) && !files.Contains(i, StringComparer.OrdinalIgnoreCase)));
            return new HmiItemInfo(url, HmiLifecycleKind.Folder, files.OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList(), []);
        }
        if (!Exists(url))
            throw new ArgumentException($"'{url}' is neither a file nor a folder of {project.Name}.");

        var lower = url.ToLowerInvariant();
        if (lower.EndsWith(".usercontrol.json"))
            throw new ArgumentException($"'{url}' belongs to its user control; delete or rename '{url[..^".json".Length]}' instead.");
        if (lower.EndsWith(".function.json"))
            throw new ArgumentException($"'{url}' describes a function; delete or rename its script instead.");
        if (lower.EndsWith(".view"))
            return new HmiItemInfo(url, HmiLifecycleKind.View, [], []);
        if (lower.EndsWith(".content"))
            return new HmiItemInfo(url, HmiLifecycleKind.Content, [], []);
        if (lower.EndsWith(".usercontrol"))
            return new HmiItemInfo(url, HmiLifecycleKind.UserControl, Exists(url + ".json") ? [url + ".json"] : [], []);

        var isTs = lower.EndsWith(".ts") && !lower.EndsWith(".d.ts");
        var isJs = lower.EndsWith(".js");
        if (isTs || isJs)
        {
            var stem = url[..^3];
            if (isJs && Exists(stem + ".ts"))
                throw new ArgumentException($"'{url}' is the compiled output of '{stem}.ts'; delete or rename the .ts instead.");
            var description = stem + ".function.json";
            var generated = isTs
                ? GeneratedExtensions.Select(e => stem + e).Where(g => File.Exists(HmiPaths.FullPath(project.Directory, g)) && !items.Contains(g)).ToList()
                : [];
            if (Exists(description))
            {
                var (name, ns) = ReadFunction(HmiPaths.FullPath(project.Directory, description));
                return new HmiItemInfo(url, HmiLifecycleKind.Function, [description], generated, name ?? Path.GetFileName(stem), ns);
            }
            return new HmiItemInfo(url, HmiLifecycleKind.Script, [], generated);
        }
        return new HmiItemInfo(url, HmiLifecycleKind.File, [], []);
    }

    /// <summary>
    /// Plans deleting <paramref name="url"/>: the files, the places that use it (outside the deleted files), and the
    /// reasons it may never be deleted (the startup view, the login page, paths the MCP never writes).
    /// </summary>
    public static HmiDeletePlan PlanDelete(HmiWorkspace workspace, string url)
    {
        var project = workspace.Project;
        var item = Describe(project, url);
        var refusals = new List<string>();
        if (item.Url.Length == 0)
            refusals.Add("The project folder itself cannot be deleted.");

        var files = item.Files.Concat(item.Kind == HmiLifecycleKind.Folder ? [item.Url + "/x"] : []).ToList();
        foreach (var file in files)
        {
            if (HmiPathPolicy.WriteRefusal(file, ideMode: true) is { } refusal)
            {
                refusals.Add(item.Kind == HmiLifecycleKind.Folder && file.EndsWith("/x", StringComparison.Ordinal)
                    ? refusal.Replace(file, item.Url + "/", StringComparison.Ordinal)
                    : refusal);
                break;
            }
        }
        var config = project.Config;
        var inside = new HashSet<string>(item.Files, StringComparer.OrdinalIgnoreCase);
        bool Covers(string? u) => u is { Length: > 0 } && (inside.Contains(HmiPaths.ToUrl(u).TrimStart('/'))
                                                         || (item.Kind == HmiLifecycleKind.Folder && HmiPaths.ToUrl(u).TrimStart('/').StartsWith(item.Url + "/", StringComparison.OrdinalIgnoreCase)));
        if (Covers(config?.StartupView))
            refusals.Add($"'{config!.StartupView}' is the startup view; set another one first (set_hmi_project_config startupView=…).");
        if (Covers(config?.LoginPage))
            refusals.Add($"'{config!.LoginPage}' is the login page; set another one first (set_hmi_project_config loginPage=…).");

        var references = new List<HmiReference>();
        var registry = new List<string>();
        foreach (var target in Targets(item, project))
            Collect(workspace, target, inside, references, registry);
        if (config is not null)
        {
            foreach (var theme in config.Themes)
                foreach (var resource in theme.Resources.Where(r => Covers(r.Name)))
                {
                    if (string.Equals(theme.Name, config.ActiveTheme, StringComparison.Ordinal))
                        references.Add(new HmiReference("Properties/tchmiconfig.json", null, 0, $"tchmiconfig active theme '{theme.Name}'", resource.Name));
                    else
                        registry.Add($"themes.{theme.Name}: {resource.Name}");
                }
            foreach (var dependency in config.DependencyFiles.Where(d => Covers(d.Name)))
                registry.Add($"dependencyFiles: {dependency.Name}");
            foreach (var function in config.UserFunctions.Where(Covers))
                registry.Add($"userFunctions: {function}");
            foreach (var function in config.UserFunctions.Where(f => item.Kind == HmiLifecycleKind.Function && Covers(Path.ChangeExtension(f, ".ts"))))
                registry.Add($"userFunctions: {function}");
        }
        var distinct = references
            .GroupBy(r => (r.Page.ToLowerInvariant(), r.ControlId, r.Line, r.Where))
            .Select(g => g.First())
            .ToList();
        return new HmiDeletePlan(item, distinct, refusals.Distinct().ToList(), registry.Distinct(StringComparer.OrdinalIgnoreCase).ToList());
    }

    /// <summary>
    /// Plans renaming or moving <paramref name="url"/> (a view, content, user control, function, HTML page or image) to
    /// <paramref name="newUrl"/>: checks the new path (same kind, valid name, nothing there yet on disk or in the
    /// .hmiproj), and works out which pages' references are rewritten and which references would be left behind. The
    /// startup view and the login page move with the item (set to the new path through the IDE). A function takes the
    /// new file name as its name: its description, its code and the pages' calls are rewritten.
    /// </summary>
    public static HmiRenamePlan PlanRename(HmiWorkspace workspace, string url, string newUrl, bool updateReferences)
    {
        var project = workspace.Project;
        var item = Describe(project, url);
        var refusals = new List<string>();
        var target = HmiPaths.ToUrl(newUrl.Trim()).TrimEnd('/');
        var config = project.Config;
        var isFunction = item.Kind == HmiLifecycleKind.Function;
        if (!item.IsPage && !isFunction && item.Kind != HmiLifecycleKind.File)
            refusals.Add($"rename_hmi_item renames views, contents, user controls, functions, HTML pages and images; '{item.Url}' is a {item.Kind.ToString().ToLowerInvariant()}. " +
                         "Rename other files in XAE (a script's code and its loaders name it).");
        else if (item.Kind == HmiLifecycleKind.File && FileRenameRefusal(item.Url, config) is { } fileRefusal)
            refusals.Add(fileRefusal);
        var extension = Path.GetExtension(item.Url);
        if (!target.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
            refusals.Add($"The new path must keep the extension '{extension}' (an item cannot change its kind by a rename).");
        var name = Path.GetFileNameWithoutExtension(target);
        if (isFunction ? !HmiFunctionRename.IsFunctionName(name) : !Regex.IsMatch(name, item.IsPage ? "^[A-Za-z_][A-Za-z0-9_\\-]*$" : "^[A-Za-z0-9_][A-Za-z0-9_\\-.]*$"))
            refusals.Add(isFunction
                ? $"'{name}' is not a usable function name: the file name becomes the function's name, so use letters, digits and '_', starting with a letter."
                : $"'{name}' is not a usable {(item.IsPage ? "page" : "file")} name: use letters, digits, '_' and '-', starting with a letter.");
        if (HmiReferenceRewriter.UnsafeUrlReason(target) is { } unsafeReason)
            refusals.Add(unsafeReason);
        if (HmiPathPolicy.WriteRefusal(target, ideMode: true) is { } forbidden)
            refusals.Add(forbidden);
        if (string.Equals(target, item.Url, StringComparison.Ordinal))
            refusals.Add("The new path is the same as the old one.");
        var oldStem = item.Url[..^extension.Length];
        var newStem = target.EndsWith(extension, StringComparison.OrdinalIgnoreCase) ? target[..^extension.Length] : target;
        var newDependents = item.Dependents
            .Select(d => d.StartsWith(item.Url, StringComparison.OrdinalIgnoreCase) ? target + d[item.Url.Length..] : newStem + d[oldStem.Length..])
            .ToList();
        var items = project.Items.Select(i => i.Url).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var caseOnly = string.Equals(target, item.Url, StringComparison.OrdinalIgnoreCase);
        if (caseOnly && !string.Equals(target, item.Url, StringComparison.Ordinal))
            refusals.Add("A rename that changes only upper and lower case is not supported (Windows paths ignore case); rename to another name and back.");
        var newGenerated = isFunction ? item.Generated.Select(g => newStem + g[oldStem.Length..]).ToList() : [];
        foreach (var path in newDependents.Prepend(target).Concat(newGenerated).Where(_ => !caseOnly))
        {
            if (File.Exists(HmiPaths.FullPath(project.Directory, path)) || Directory.Exists(HmiPaths.FullPath(project.Directory, path)))
                refusals.Add($"'{path}' already exists on disk; a rename never overwrites.");
            else if (items.Contains(path))
                refusals.Add($"The .hmiproj already lists '{path}' (missing on disk): remove that stale item in XAE first.");
        }

        string? newFunctionName = null, newQualified = null;
        if (isFunction)
        {
            newFunctionName = name;
            newQualified = item.FunctionNamespace is { Length: > 0 } ns ? ns + "." + name : name;
            if (!string.Equals(newQualified, item.QualifiedFunctionName, StringComparison.OrdinalIgnoreCase)
                && workspace.Catalog.Functions.All.FirstOrDefault(f => f.FullName.Equals(newQualified, StringComparison.OrdinalIgnoreCase)) is { } taken)
                refusals.Add($"A function '{taken.FullName}' already exists ({taken.Source}); two functions cannot share a name.");
        }

        var startup = config?.StartupView is { Length: > 0 } view && HmiPaths.ToUrl(view).TrimStart('/').Equals(item.Url, StringComparison.OrdinalIgnoreCase);
        var login = config?.LoginPage is { Length: > 0 } loginPage && HmiPaths.ToUrl(loginPage).TrimStart('/').Equals(item.Url, StringComparison.OrdinalIgnoreCase);
        var sameFolder = string.Equals(Folder(item.Url), Folder(target), StringComparison.OrdinalIgnoreCase);
        // Verified live: AddExistingItem_2 on the project root copies the file but does not add the item, so a move
        // (or a function rename, which always stages) into the root cannot be done through the IDE.
        if (Folder(target).Length == 0 && (!sameFolder || isFunction))
            refusals.Add("TE2000 does not add an existing item at the project root (AddExistingItem_2 there copies the file but registers nothing), " +
                         "so nothing can be moved into the root folder. Keep it in a folder, or move it in XAE by hand.");

        var edits = new List<HmiRenameEdit>();
        var leftovers = new List<HmiReference>();
        var rewritten = workspace;
        var excluded = new HashSet<string>(item.Files, StringComparer.OrdinalIgnoreCase);
        var plan = new HmiRenamePlan(item, target, newDependents, sameFolder, edits, leftovers, startup, refusals)
        {
            NewStartupView = startup ? Styled(config!.StartupView!, target) : null,
            NewLoginPage = login ? Styled(config!.LoginPage!, target) : null,
            NewFunctionName = newFunctionName,
            NewQualifiedFunctionName = newQualified,
        };
        var renamesFunction = isFunction && !string.Equals(newQualified, item.QualifiedFunctionName, StringComparison.Ordinal);
        if (!isFunction || renamesFunction)
        {
            foreach (var (pageUrl, page) in workspace.Pages.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
            {
                if (excluded.Contains(pageUrl) || !updateReferences)
                    continue;
                var rewrite = RewritePage(plan, page.Text);
                if (rewrite.Rewritten == 0)
                    continue;
                edits.Add(new HmiRenameEdit(pageUrl, rewrite.Rewritten, rewrite.Places));
                rewritten = rewritten.WithPageText(pageUrl, rewrite.Text);
            }
            if (isFunction)
            {
                leftovers.AddRange(HmiReferences.Find(rewritten, HmiReferenceKind.Function, item.QualifiedFunctionName!)
                    .Where(r => !excluded.Contains(r.Page)));
                leftovers.AddRange(FunctionMentions(project, item, excluded));
            }
            else
            {
                var kind = item.Kind == HmiLifecycleKind.UserControl ? HmiReferenceKind.UserControl : HmiReferenceKind.Page;
                leftovers.AddRange(HmiReferences.Find(rewritten, kind, item.Url)
                    .Where(r => !r.Where.StartsWith("tchmiconfig", StringComparison.Ordinal))
                    .Where(r => !excluded.Contains(r.Page)));
                leftovers.AddRange(ScriptMentions(project, item.Url, excluded));
            }
        }
        // A function's compiled script may also be listed as a dependency file, which the IDE resync does not rename.
        if (isFunction && config is not null)
            foreach (var dependency in config.DependencyFiles.Where(d => item.Generated.Concat([oldStem + ".js"]).Any(g => HmiPaths.ToUrl(d.Name).TrimStart('/').Equals(g, StringComparison.OrdinalIgnoreCase))))
                leftovers.Add(new HmiReference("Properties/tchmiconfig.json", null, 0, "tchmiconfig dependencyFiles", dependency.Name));
        return plan with { Refusals = refusals.Distinct().ToList() };
    }

    /// <summary>The page with its references to the planned item rewritten to the new path or function name.</summary>
    public static HmiReferenceRewrite RewritePage(HmiRenamePlan plan, string text)
        => plan.Item.Kind == HmiLifecycleKind.Function
            ? HmiFunctionRename.RewriteReferences(text, plan.Item.QualifiedFunctionName!, plan.NewQualifiedFunctionName!)
            : HmiReferenceRewriter.Rewrite(text, plan.Item.Url, plan.NewUrl);

    /// <summary>The new path spelled like the old setting ("/Pages/Login.html" keeps its leading slash).</summary>
    private static string Styled(string old, string newUrl) => old.TrimStart().StartsWith('/') ? "/" + newUrl : newUrl;

    private static readonly string[] RenamableFileExtensions = [".html", ".htm", ".png", ".jpg", ".jpeg", ".gif", ".svg", ".webp", ".bmp", ".ico", ".pdf"];

    /// <summary>
    /// Why a plain file cannot be renamed here: only HTML pages and images, which pages name by URL, and none that
    /// tchmiconfig registers as a theme resource or dependency file (the IDE resync does not rename those).
    /// </summary>
    private static string? FileRenameRefusal(string url, HmiConfig? config)
    {
        if (!RenamableFileExtensions.Any(e => url.EndsWith(e, StringComparison.OrdinalIgnoreCase)))
            return $"'{url}' is not an HTML page or an image; rename stylesheets, themes, localizations and other files in XAE (tchmiconfig and their loaders name them).";
        bool Same(string? u) => u is { Length: > 0 } && HmiPaths.ToUrl(u).TrimStart('/').Equals(url, StringComparison.OrdinalIgnoreCase);
        if (config is not null && (config.DependencyFiles.Any(d => Same(d.Name)) || config.Themes.Any(t => t.Resources.Any(r => Same(r.Name)))))
            return $"'{url}' is registered in tchmiconfig.json (theme resource or dependency file); rename it in XAE.";
        return null;
    }
    private static string Folder(string url) => url.Contains('/') ? url[..url.LastIndexOf('/')] : "";

    /// <summary>The things to look for: each page, user control, function and file of the item.</summary>
    private static IEnumerable<HmiItemInfo> Targets(HmiItemInfo item, HmiProject project)
    {
        if (item.Kind != HmiLifecycleKind.Folder)
        {
            yield return item;
            yield break;
        }
        foreach (var file in item.Dependents)
        {
            HmiItemInfo? member = null;
            try { member = Describe(project, file); }
            catch (ArgumentException) { }
            if (member is not null)
                yield return member;
        }
    }

    private static void Collect(HmiWorkspace workspace, HmiItemInfo target, HashSet<string> deleted, List<HmiReference> references, List<string> registry)
    {
        IEnumerable<HmiReference> found = target.Kind switch
        {
            HmiLifecycleKind.View or HmiLifecycleKind.Content => HmiReferences.Find(workspace, HmiReferenceKind.Page, target.Url),
            HmiLifecycleKind.UserControl => HmiReferences.Find(workspace, HmiReferenceKind.UserControl, target.Url),
            HmiLifecycleKind.Function => HmiReferences.Find(workspace, HmiReferenceKind.Function, target.QualifiedFunctionName!),
            // Scripts and files are named by URL (image sources, stylesheet links, script paths).
            _ => HmiReferences.Find(workspace, HmiReferenceKind.Page, target.Url),
        };
        var own = new List<HmiReference>();
        foreach (var reference in found)
        {
            if (reference.Where.StartsWith("tchmiconfig", StringComparison.Ordinal))
            {
                if (reference.Where != "tchmiconfig startupView")
                    registry.Add($"{reference.Where["tchmiconfig ".Length..]}: {reference.Text}");
                continue;
            }
            if (deleted.Contains(reference.Page))
                continue;
            own.Add(reference);
        }
        // The page text itself, with the token rule the rename rewriter uses: a URL or function name inside JavaScript
        // actions, script-block JSON or any other attribute text that the structured search does not parse.
        var (pattern, quick) = target.Kind == HmiLifecycleKind.Function
            ? (FunctionNamePattern(target.QualifiedFunctionName!), target.FunctionName!)
            : (HmiReferenceRewriter.UrlPattern(target.Url), target.Url);
        foreach (var mention in PageTextMentions(workspace, pattern, quick, deleted))
            if (!own.Any(r => r.Page.Equals(mention.Page, StringComparison.OrdinalIgnoreCase) && string.Equals(r.ControlId, mention.ControlId, StringComparison.OrdinalIgnoreCase)))
                own.Add(mention);
        references.AddRange(own);
        references.AddRange(target.Kind == HmiLifecycleKind.Function
            ? FunctionMentions(workspace.Project, target, deleted)
            : ScriptMentions(workspace.Project, target.Url, deleted));
    }

    /// <summary>A function's qualified name as a whole identifier ("TcHmi.Functions.HMI.Format", not "…FormatSpeed" or "x.TcHmi…").</summary>
    internal static Regex FunctionNamePattern(string qualifiedName)
        => new($@"(?<![\w$.]){Regex.Escape(qualifiedName)}(?![\w$])", RegexOptions.CultureInvariant);

    /// <summary>Attributes of the pages outside <paramref name="excluded"/> whose raw text matches <paramref name="pattern"/>.</summary>
    internal static IEnumerable<HmiReference> PageTextMentions(HmiWorkspace workspace, Regex pattern, string quick, IReadOnlySet<string> excluded)
    {
        foreach (var (pageUrl, page) in workspace.Pages.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (excluded.Contains(pageUrl) || !page.Text.Contains(quick, StringComparison.OrdinalIgnoreCase))
                continue;
            foreach (var control in page.Controls)
                foreach (var attribute in control.Attributes)
                {
                    if (!attribute.HasValue || attribute.Name is "id" || attribute.Name.Equals(HmiAttributeNames.Type, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (pattern.IsMatch(attribute.RawValue))
                        yield return new HmiReference(pageUrl, control.Id, attribute.Line,
                            attribute.Name.Equals("data-tchmi-trigger", StringComparison.OrdinalIgnoreCase) ? "trigger (action text)" : attribute.Name,
                            Shorten(attribute.Value));
                }
        }
    }

    /// <summary>
    /// Scripts, stylesheets, themes and HTML files outside <paramref name="excluded"/> whose text names
    /// <paramref name="url"/>: as a project URL ("Pages/A.content", "/Pages/A.content"), or relative to the file's own
    /// folder ("../../Images/Logo.png" in Themes/Base/Style.css). Not rewritten by a rename; reported so they can be
    /// fixed by hand, and they count as uses for a delete.
    /// </summary>
    internal static IEnumerable<HmiReference> ScriptMentions(HmiProject project, string url, IReadOnlySet<string> excluded)
    {
        var fileName = url[(url.LastIndexOf('/') + 1)..];
        if (fileName.Length == 0)
            yield break;
        var token = new Regex($@"(?<![\w\-.~/%])(?<path>(?:[\w\-.~]+/|/)*{Regex.Escape(fileName)})(?![\w\-/]|\.\w)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        foreach (var (file, text) in ScriptTexts(project, excluded, fileName))
        {
            var folder = Folder(file);
            var lines = text.Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                if (token.Matches(lines[i]).Any(m => Resolves(m.Groups["path"].Value, folder, url)))
                    yield return Mention(file, i, lines[i]);
            }
        }
    }

    /// <summary>
    /// Scripts and stylesheets outside <paramref name="excluded"/> that call the function: its qualified name as a whole
    /// identifier anywhere, or its bare name followed by "(" inside a file that declares the function's namespace
    /// (TypeScript lets code in the same namespace call it unqualified).
    /// </summary>
    internal static IEnumerable<HmiReference> FunctionMentions(HmiProject project, HmiItemInfo function, IReadOnlySet<string> excluded)
    {
        if (function.FunctionName is not { Length: > 0 } name || function.QualifiedFunctionName is not { } qualified)
            yield break;
        var full = FunctionNamePattern(qualified);
        var bare = new Regex($@"(?<![\w$.]){Regex.Escape(name)}\s*\(", RegexOptions.CultureInvariant);
        var ns = function.FunctionNamespace is { Length: > 0 } n
            ? new Regex($@"\b(?:module|namespace)\s+{Regex.Escape(n)}\s*\{{", RegexOptions.CultureInvariant)
            : null;
        foreach (var (file, text) in ScriptTexts(project, excluded, name))
        {
            var sameNamespace = ns?.IsMatch(text) == true;
            var lines = text.Split('\n');
            for (var i = 0; i < lines.Length; i++)
                if (full.IsMatch(lines[i]) || (sameNamespace && bare.IsMatch(lines[i])))
                    yield return Mention(file, i, lines[i]);
        }
    }

    private static HmiReference Mention(string file, int index, string line)
    {
        var text = line.Trim();
        return new HmiReference(file, null, index + 1, "script text", text.Length > 160 ? text[..157] + "..." : text);
    }

    /// <summary>The text of every script, stylesheet, theme and HTML item that mentions <paramref name="quick"/>.</summary>
    private static IEnumerable<(string Url, string Text)> ScriptTexts(HmiProject project, IReadOnlySet<string> excluded, string quick)
    {
        var items = project.Items.Select(i => i.Url).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var item in project.Items.Where(i => i.Exists && (i.Kind is HmiItemKind.Function or HmiItemKind.Script or HmiItemKind.Stylesheet or HmiItemKind.Theme
                                                                   || i.Url.EndsWith(".html", StringComparison.OrdinalIgnoreCase) || i.Url.EndsWith(".htm", StringComparison.OrdinalIgnoreCase)))
                     .DistinctBy(i => i.Url, StringComparer.OrdinalIgnoreCase))
        {
            if (excluded.Contains(item.Url) || item.Url.EndsWith(".d.ts", StringComparison.OrdinalIgnoreCase))
                continue;
            // Compiled output says what its .ts says.
            if (item.Url.EndsWith(".js", StringComparison.OrdinalIgnoreCase) && items.Contains(item.Url[..^3] + ".ts"))
                continue;
            string text;
            try { text = File.ReadAllText(HmiPaths.FullPath(project.Directory, item.Url)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            if (text.Contains(quick, StringComparison.OrdinalIgnoreCase))
                yield return (item.Url, text);
        }
    }

    /// <summary>True when <paramref name="path"/>, written in a file in <paramref name="folder"/>, names <paramref name="url"/>.</summary>
    internal static bool Resolves(string path, string folder, string url)
    {
        if (path.StartsWith('/'))
            return Same(Normalize(path.TrimStart('/')), url);
        return Same(Normalize(path), url) || (folder.Length > 0 && Same(Normalize(folder + "/" + path), url));

        static bool Same(string? a, string b) => a is not null && a.Equals(b, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>"a/./b/../c" as "a/c"; null when ".." climbs above the project folder.</summary>
    private static string? Normalize(string path)
    {
        var parts = new List<string>();
        foreach (var segment in path.Split('/'))
        {
            if (segment is "" or ".")
                continue;
            if (segment == "..")
            {
                if (parts.Count == 0)
                    return null;
                parts.RemoveAt(parts.Count - 1);
                continue;
            }
            parts.Add(segment);
        }
        return string.Join('/', parts);
    }

    private static string Shorten(string text)
    {
        var flat = string.Join(' ', text.Split(['\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()));
        return flat.Length > 160 ? flat[..157] + "..." : flat;
    }

    private static (string? Name, string? Namespace) ReadFunction(string path)
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path), new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            // The current shape nests the function under "function"; older hand-written files are flat (as the catalog reads them).
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                var function = document.RootElement.TryGetProperty("function", out var nested) && nested.ValueKind == JsonValueKind.Object ? nested : document.RootElement;
                var name = function.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
                var ns = function.TryGetProperty("namespace", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
                return (name, ns);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        return (null, null);
    }

    private static IEnumerable<string> EnumerateFiles(string folder)
    {
        var pending = new Stack<string>();
        pending.Push(folder);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            IEnumerable<string> files, folders;
            try
            {
                files = Directory.EnumerateFiles(current).ToList();
                folders = Directory.EnumerateDirectories(current).ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            foreach (var file in files)
                yield return file;
            foreach (var sub in folders)
            {
                // A junction inside the folder leads elsewhere: its files are not the folder's.
                if (File.GetAttributes(sub).HasFlag(FileAttributes.ReparsePoint))
                    continue;
                pending.Push(sub);
            }
        }
    }
}
