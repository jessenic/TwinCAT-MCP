using System.ComponentModel;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ModelContextProtocol.Server;
using TwinCatMcp.Hmi;
using TwinCatMcp.Hmi.Analysis;
using TwinCatMcp.Hmi.Authoring;
using TwinCatMcp.Hmi.Catalog;
using TwinCatMcp.Hmi.Markup;
using TwinCatMcp.Hmi.Project;
using TwinCatMcp.Hmi.Symbols;
using TwinCatMcp.Source;

namespace TwinCatMcp.Automation.Hmi;

/// <summary>
/// Read-only TwinCAT HMI (TE2000) tools: project orientation, pages, the control and function catalog of the
/// project's package versions, symbols, references and validation. They read files only (and, for the mode, the
/// attached XAE's solution and the running engineering servers); nothing here changes a project.
/// </summary>
[McpServerToolType]
public static class HmiTools
{
    private static readonly JsonSerializerOptions Json = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
        // Non-ASCII text (accented letters, umlauts, ...) stays readable (and shorter) instead of JSON \u escapes.
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private const string ProjectDescription =
        "HMI project: a .sln, .hmiproj or folder path, or the HMI project name. Omit to use the solution attached in XAE, else the server's project folder.";

    [McpServerTool(Name = "get_hmi_project"), Description(
        "One-call orientation for a TwinCAT HMI (TE2000) project: where it is, how it is open (Mode: Ide = in the attached XAE, " +
        "IdeElsewhere = another XAE has it, Files = no IDE), the running engineering server and preview base URL, settings, packages, " +
        "script style (tsconfig module), registry counts, consistency issue counts, ADS runtimes, and the house conventions " +
        "(folders, common control types and sizes, fonts) to follow when designing pages. Start here.")]
    public static async Task<string> GetHmiProject(PlcProjectIndex index, XaeShellSession session,
        [Description(ProjectDescription)] string? project = null, CancellationToken cancellationToken = default)
    {
        var context = await ResolveAsync(index, session, project, cancellationToken);
        var workspace = HmiWorkspace.Load(context.Project.HmiprojPath);
        var model = workspace.Project;
        var config = model.Config;
        var issues = model.CheckConsistency();
        var serverConfig = HmiServerConfigReader.Read(model.Directory);
        var packages = workspace.Catalog.Packages;

        return Serialize(new
        {
            model.Name,
            Directory = model.Directory,
            model.HmiprojPath,
            Solution = context.Project.SolutionPath,
            context.Mode,
            ModeDetail = context.ModeDetail,
            Server = context.Server is { } server ? new { server.Endpoint, server.ProcessId, XaeProcessId = server.ParentProcessId, server.Listening } : null,
            PreviewUrl = context.Server?.Endpoint is { } endpoint ? endpoint.TrimEnd('/') + "/engineering.html?TargetPartial=" + (config?.StartupView ?? "Desktop.view") : null,
            model.Generation,
            Properties = new
            {
                model.Properties.Title,
                model.Properties.DefaultLanguage,
                ConfiguredPort = model.Properties.CommunicationServerPort,
                TmcFiles = model.Properties.TmcFiles.Select(t => new { t.FileName, t.RootNamespace, t.Exists }),
            },
            Registries = config is null ? null : new
            {
                config.StartupView,
                config.LoginPage,
                config.ActiveTheme,
                Languages = config.Languages.Keys,
                Views = config.Views.Count,
                Contents = config.Content.Count,
                UserControls = config.UserControls.Count,
                UserFunctions = config.UserFunctions.Count,
                InternalSymbols = config.InternalSymbols.Count,
                Viewport = config.ViewportWidth is { } w ? $"{w}x{config.ViewportHeight}" : null,
            },
            Scripts = new
            {
                TsconfigModule = model.Tsconfig?.Module ?? "(none)",
                Style = IsModuleNone(model.Tsconfig?.Module) ? "namespace (module TcHmi.Functions.<ns> + registerFunctionEx, dependency type JavaScript)" : "ES module (import from Beckhoff.TwinCAT.HMI.Framework, dependency type EsModule)",
            },
            Packages = packages.Packages.Select(p => $"{p.Id} {p.Version}{(p.Restored ? "" : " (not restored)")}"),
            packages.RestoreNeeded,
            AdsRuntimes = serverConfig.AdsRuntimes.Select(r => new { r.Name, r.NetId, r.Port, r.ReadOnly, r.Enabled }),
            Issues = issues.GroupBy(i => i.Code).ToDictionary(g => g.Key, g => g.Count()),
            Conventions = HmiConventions.Digest(workspace),
            Warnings = model.LoadIssues.Select(i => i.Message)
                .Concat(serverConfig.Issues.Select(i => i.Message))
                .Concat(workspace.Symbols.Issues.Select(i => i.Message))
                .Concat(workspace.ScanWarnings)
                .Concat(context.Warnings).Distinct().ToList(),
        });
    }

    [McpServerTool(Name = "list_hmi_items"), Description(
        "Lists a TwinCAT HMI project's items (views, contents, user controls, functions, scripts, themes, …) from the .hmiproj, " +
        "with whether each exists on disk and is registered in tchmiconfig.json, plus page files that are on disk only.")]
    public static async Task<string> ListHmiItems(PlcProjectIndex index, XaeShellSession session,
        [Description(ProjectDescription)] string? project = null,
        [Description("Optional kind filter: View, Content, UserControl, Function, Script, Theme, Stylesheet, Localization, Image, …")] string? kind = null,
        [Description("Optional folder prefix, e.g. 'Pages'.")] string? folder = null,
        CancellationToken cancellationToken = default)
    {
        var context = await ResolveAsync(index, session, project, cancellationToken);
        var workspace = HmiWorkspace.Load(context.Project.HmiprojPath);
        var model = workspace.Project;
        var registered = Registered(model.Config);
        var items = model.Items
            .Where(i => kind is null || i.Kind.ToString().Equals(kind, StringComparison.OrdinalIgnoreCase))
            .Where(i => folder is null || i.Url.StartsWith(HmiPaths.ToUrl(folder).TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase))
            .Select(i => new
            {
                i.Url,
                Kind = i.Kind.ToString(),
                i.Exists,
                Registered = RegistrationOf(i, registered),
                i.DependentUpon,
                i.IncludeAs,
            }).ToList();
        var listed = new HashSet<string>(model.Items.Select(i => i.Url), StringComparer.OrdinalIgnoreCase);
        var diskOnly = workspace.Pages.Keys.Where(u => !listed.Contains(u) && (folder is null || u.StartsWith(HmiPaths.ToUrl(folder), StringComparison.OrdinalIgnoreCase))).ToList();
        return Serialize(new { Project = model.Name, context.Mode, Count = items.Count, Items = items, OnDiskOnly = diskOnly.Count > 0 ? diskOnly : null });
    }

    [McpServerTool(Name = "read_hmi_page"), Description(
        "Reads a TwinCAT HMI view, content or user control. format=outline (default): one line per control, indented by nesting: " +
        "'id Type geometry [row,col]' then attributes that differ from the catalog default, bindings, and events with their actions. " +
        "Geometry tokens are the layout attributes as written: L T R B (distance from the parent's left/top/right/bottom edge), W H " +
        "(size; WContent/WParent for width modes), minW maxW minH maxH; px is omitted, other units follow the number (W100%). " +
        "[row,col] is the TcHmiGrid cell (missing index = 0). A value that is a binding is shown as written and may contain spaces. " +
        "format=model: controls with all attributes as JSON. format=source: the file text. Use control= to read one control's subtree, " +
        "depth= to limit nesting. Returns Sha256 of the file for later edits. format=source also reads the other files write_hmi_file " +
        "writes (.ts/.js, .css/.theme/.localization, .usercontrol.json/.function.json), for the expectedHash of write_hmi_file and " +
        "set_hmi_usercontrol_parameters. Reads the file on disk: unsaved designer changes are not included.")]
    public static async Task<string> ReadHmiPage(PlcProjectIndex index, XaeShellSession session,
        [Description("Page path or URL, e.g. 'Pages/Overview.content' or 'Desktop.view'; with format=source also e.g. 'Controls/Motor.usercontrol.json' or 'Functions/FormatSpeed.ts'.")] string path,
        [Description("outline (default), model or source.")] string format = "outline",
        [Description("Optional control id: return only this control and its children.")] string? control = null,
        [Description("Optional maximum nesting depth below the starting control.")] int? depth = null,
        [Description(ProjectDescription)] string? project = null,
        CancellationToken cancellationToken = default)
    {
        var context = await ResolveAsync(index, session, project, cancellationToken);
        var workspace = HmiWorkspace.Load(context.Project.HmiprojPath);
        var page = workspace.FindPage(path);
        if (page is null)
        {
            // Scripts, stylesheets, themes, localizations and the .usercontrol.json/.function.json are read whole
            // (format=source), so write_hmi_file and set_hmi_usercontrol_parameters get their expectedHash here.
            if (format.Equals("source", StringComparison.OrdinalIgnoreCase) && control is null
                && ReadableFile(workspace.Project.Directory, path) is { } file)
            {
                var text = HmiFileText.Read(file.FullPath);
                return Serialize(new { File = file.Url, Kind = file.Class.ToString(), text.Sha256, Source = text.Text });
            }
            throw new ArgumentException(
                $"No page '{path}' in {workspace.Project.Name}. Pages: {string.Join(", ", workspace.Pages.Keys.Take(30))}{(workspace.Pages.Count > 30 ? ", …" : "")}." +
                " Other files (.ts/.js, .css/.theme/.localization, .usercontrol.json/.function.json) are read with format=source.");
        }
        var url = HmiPaths.RelativeUrl(workspace.Project.Directory, page.Path!);
        var hash = Convert.ToHexString(SHA256.HashData(page.ToBytes())).ToLowerInvariant();
        if (control is not null && page.FindById(control) is null)
            throw new ArgumentException($"Page '{url}' has no control '{control}'.");

        switch (format.ToLowerInvariant())
        {
            case "source":
                return Serialize(new { Page = url, Sha256 = hash, Source = control is null ? page.Text : page.Text.Substring(page.FindById(control)!.Span.Start, page.FindById(control)!.Span.Length) });
            case "model":
            {
                var start = control is null ? page.Controls.Where(c => c.Depth == 0) : [page.FindById(control)!];
                var catalog = workspace.Catalog;
                var defaults = new Dictionary<string, HmiControlDescription?>(StringComparer.OrdinalIgnoreCase);
                bool Hide(string type, string name, string value) => IsDefault(catalog, defaults, type, name, value);
                return Serialize(new { Page = url, Sha256 = hash, Note = "Attributes equal to the catalog default are left out.", Controls = start.Select(c => Model(c, depth ?? int.MaxValue, Hide)) });
            }
            case "outline":
            {
                var catalog = workspace.Catalog;
                var defaults = new Dictionary<string, HmiControlDescription?>(StringComparer.OrdinalIgnoreCase);
                var outline = HmiOutline.Render(page, new HmiOutlineOptions
                {
                    ControlId = control,
                    MaxDepth = depth,
                    // Reading one control is for editing it: show its values and actions in full.
                    MaxValueLength = control is null ? 60 : 4000,
                    IsDefault = (type, attribute, value) => IsDefault(catalog, defaults, type, attribute, value),
                });
                return Serialize(new { Page = url, Sha256 = hash, Controls = page.Controls.Count, Outline = outline });
            }
            default:
                throw new ArgumentException("format must be outline, model or source.");
        }
    }

    /// <summary>
    /// An existing project file that write_hmi_file writes and that is not a page (script, resource, dependent JSON),
    /// inside the project and outside every never-written path (Server/**, Packages, bin …); else null.
    /// </summary>
    internal static HmiProjectPath? ReadableFile(string projectDirectory, string path)
    {
        HmiProjectPath file;
        try { file = HmiPathPolicy.Resolve(projectDirectory, path); }
        catch (ArgumentException) { return null; }
        if (file.Class is not (HmiFileClass.Script or HmiFileClass.Resource or HmiFileClass.DependentJson))
            return null;
        if (HmiPathPolicy.WriteRefusal(file.Url, ideMode: false) is not null || !File.Exists(file.FullPath))
            return null;
        return file;
    }

    [McpServerTool(Name = "find_hmi_references"), Description(
        "Finds where something is used across a TwinCAT HMI project's pages before changing it: kind=Page (region targets, " +
        "navigation, tchmiconfig; whole path matches), UserControl (hosts placing it), Control (%ctrl% bindings, trigger event sources " +
        "and trigger actions on an id), Symbol (%s% bindings anywhere in attributes and trigger JSON, including members, indexes and " +
        "conditions), Parameter (%pp% inside user controls, including indexed or member uses), Function (whole function names in %f% " +
        "expressions and Function actions). One row per attribute or trigger event that matches.")]
    public static async Task<string> FindHmiReferences(PlcProjectIndex index, XaeShellSession session,
        [Description("Page, UserControl, Control, Symbol, Parameter or Function.")] string kind,
        [Description("The page URL, user control path, control id, symbol path (e.g. PLC1.MAIN.bStart), parameter name or function name.")] string target,
        [Description(ProjectDescription)] string? project = null,
        [Description("Maximum results (default 200).")] int limit = 200,
        CancellationToken cancellationToken = default)
    {
        if (!Enum.TryParse<HmiReferenceKind>(kind, ignoreCase: true, out var referenceKind))
            throw new ArgumentException("kind must be Page, UserControl, Control, Symbol, Parameter or Function.");
        var context = await ResolveAsync(index, session, project, cancellationToken);
        var workspace = HmiWorkspace.Load(context.Project.HmiprojPath);
        var max = Math.Clamp(limit, 1, 2000);
        var references = HmiReferences.Find(workspace, referenceKind, target, max + 1);
        return Serialize(new
        {
            Kind = referenceKind.ToString(),
            Target = target,
            Count = Math.Min(references.Count, max),
            Truncated = references.Count > max ? true : (bool?)null,
            References = references.Take(max),
        });
    }

    [McpServerTool(Name = "validate_hmi_project"), Description(
        "Static checks of a TwinCAT HMI project, also usable as a CI gate (Errors = 0). Codes: UNKNOWN_TYPE, UNKNOWN_ATTRIBUTE, " +
        "COMPLEX_INLINE, DUPLICATE_ID, DUPLICATE_ATTRIBUTE, INVALID_TRIGGER, MISSING_USERCONTROL, UNREGISTERED_USERCONTROL, UNKNOWN_PARAMETER, " +
        "REQUIRED_PARAMETER_MISSING, " +
        "UNKNOWN_CONTROL (%ctrl% or trigger target id on no page), UNKNOWN_SYMBOL (an unmapped %s% symbol under a PLC runtime of the " +
        "project, or a dotted symbol under a root that is neither a runtime nor a server extension; extension symbols and server " +
        "built-ins are not checked), UNKNOWN_FUNCTION (trigger Function actions and TcHmi.Functions calls in %f%), PAGE_UNREADABLE, " +
        "PAGE_NOT_FOUND (a requested path), PAGE_SCAN_LIMITED, RESTORE_NEEDED (package checks skipped), LEGACY_PROJECT (1.10: catalog " +
        "checks skipped), and project consistency: UNREGISTERED_FILE, MISSING_FILE, STALE_REGISTRY_ENTRY, TS_NOT_COMPILED, " +
        "ORPHAN_SCRIPT, ESM_IN_MODULE_NONE, UNREGISTERED_FUNCTION, INVALID_FUNCTION_JSON (the framework drops the function), " +
        "FUNCTION_DEPENDENCY_TYPE, FUNCTION_NAMESPACE_MISMATCH, CONTENT_NOT_REGISTERED, and MISSING_CONFIG/INVALID_CONFIG/INVALID_TSCONFIG " +
        "for unreadable project files. Every issue has Path (and Line/ControlId for page issues): filter by your own paths to tell new " +
        "issues from pre-existing ones. Info issues count as neither errors nor warnings.")]
    public static async Task<string> ValidateHmiProject(PlcProjectIndex index, XaeShellSession session,
        [Description(ProjectDescription)] string? project = null,
        [Description("Optional page URLs to check; all pages when omitted.")] string[]? paths = null,
        [Description("Include project consistency checks (default true).")] bool includeProject = true,
        [Description("Maximum issues listed (default 100); counts always cover all.")] int limit = 100,
        CancellationToken cancellationToken = default)
    {
        var context = await ResolveAsync(index, session, project, cancellationToken);
        var workspace = HmiWorkspace.Load(context.Project.HmiprojPath);
        var issues = HmiPageValidator.Validate(workspace, paths is { Length: > 0 } ? paths : null, includeProject);
        var ordered = issues.OrderBy(i => i.Severity).ThenBy(i => i.Path, StringComparer.OrdinalIgnoreCase).ThenBy(i => i.Line).ToList();
        return Serialize(new
        {
            Project = workspace.Project.Name,
            Errors = issues.Count(i => i.Severity == HmiIssueSeverity.Error),
            Warnings = issues.Count(i => i.Severity == HmiIssueSeverity.Warning),
            Infos = issues.Count(i => i.Severity == HmiIssueSeverity.Info) is > 0 and var infos ? infos : (int?)null,
            Counts = issues.GroupBy(i => i.Code).ToDictionary(g => g.Key, g => g.Count()),
            Issues = ordered.Take(Math.Clamp(limit, 1, 2000)),
            Truncated = ordered.Count > limit ? ordered.Count - limit : (int?)null,
        });
    }

    [McpServerTool(Name = "list_hmi_control_types"), Description(
        "Lists the control types a TwinCAT HMI project can place with its installed package versions (and its user controls), " +
        "with toolbox category, package and default size. Filter with category or search.")]
    public static async Task<string> ListHmiControlTypes(PlcProjectIndex index, XaeShellSession session,
        [Description("Optional toolbox category, e.g. Common, Charts, User Controls.")] string? category = null,
        [Description("Optional text in the type or display name, e.g. 'Button'.")] string? search = null,
        [Description("Include hidden base types such as TcHmiControl (default false).")] bool includeHidden = false,
        [Description(ProjectDescription)] string? project = null,
        CancellationToken cancellationToken = default)
    {
        var context = await ResolveAsync(index, session, project, cancellationToken);
        var catalog = HmiControlCatalog.Load(context.Project.HmiprojPath);
        var types = catalog.ControlTypes
            .Where(t => includeHidden || t.Visible)
            .Where(t => category is null || string.Equals(t.Category, category, StringComparison.OrdinalIgnoreCase))
            .Where(t => search is null || t.FullName.Contains(search, StringComparison.OrdinalIgnoreCase) || (t.DisplayName?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false))
            .OrderBy(t => t.Category).ThenBy(t => t.ShortName)
            .Select(t => new { Type = t.FullName, t.DisplayName, t.Category, t.Package, DefaultSize = t.DefaultSize is { } s ? $"{s.Width}x{s.Height}" : null, SizeSource = t.IsUserControl ? t.DefaultSizeSource : null })
            .ToList();
        return Serialize(new { Count = types.Count, catalog.RestoreNeeded, Types = types, Warnings = catalog.Warnings.Count > 0 ? catalog.Warnings : null });
    }

    [McpServerTool(Name = "describe_hmi_control_type"), Description(
        "Describes a TwinCAT HMI control type (or a project user control by path) for the project's package versions: every attribute " +
        "with the base chain merged (markup name data-tchmi-…, property name, type, whether it must be a JSON script block, default, " +
        "category, bindable) and its events. Or pass typeRef to resolve a tchmi:framework/general/project type (enum values, schema).")]
    public static async Task<string> DescribeHmiControlType(PlcProjectIndex index, XaeShellSession session,
        [Description("Type, e.g. TcHmiButton or TcHmi.Controls.Beckhoff.TcHmiButton, or a user control path 'Controls/Motor.usercontrol'.")] string? type = null,
        [Description("Alternatively a type reference, e.g. tchmi:framework#/definitions/HorizontalAlignment.")] string? typeRef = null,
        [Description("Optional text that attribute or event names must contain, e.g. 'Color' or 'Text'.")] string? filter = null,
        [Description(ProjectDescription)] string? project = null,
        CancellationToken cancellationToken = default)
    {
        var context = await ResolveAsync(index, session, project, cancellationToken);
        var workspace = HmiWorkspace.Load(context.Project.HmiprojPath);
        var catalog = workspace.Catalog;
        if (typeRef is not null)
        {
            var info = catalog.ResolveType(typeRef);
            return Serialize(new { info.TypeRef, info.Found, info.Kind, info.Summary, info.IsComplex, info.EnumValues, Schema = info.SchemaJson });
        }
        if (type is null)
            throw new ArgumentException("Pass type or typeRef.");
        var description = catalog.Describe(type, out var close) ?? throw new ArgumentException(
            $"Unknown control type '{type}'." + (close.Count > 0 ? $" Did you mean {string.Join(", ", close)}?" : "") + (catalog.RestoreNeeded ? " Some packages are not restored." : ""));
        bool Keep(string name) => filter is null || name.Contains(filter, StringComparison.OrdinalIgnoreCase);
        var usage = description.Type.IsUserControl
            ? HmiControlCatalog.UserControlUsage(workspace.Pages.Values).GetValueOrDefault(description.Type.FullName)
            : null;
        return Serialize(new
        {
            Type = description.Type.FullName,
            description.Type.DisplayName,
            description.Type.Package,
            description.BaseChain,
            DefaultSize = description.Type.DefaultSize is { } s ? $"{s.Width}x{s.Height}" : null,
            SizeSource = description.Type.IsUserControl ? description.Type.DefaultSizeSource : null,
            description.Type.RootLayout,
            UsedSize = usage is { Instances: > 0, CommonSize: { } used } ? $"{used.Width}x{used.Height} ({usage.CommonSizeCount} of {usage.Instances} instances)" : null,
            Markup = description.PlacementHint(usage),
            ValueRules = HmiControlCatalog.ValueRules,
            Parameters = description.Type.IsUserControl
                ? description.Attributes.Where(a => string.Equals(a.DeclaredIn, description.Type.FullName, StringComparison.OrdinalIgnoreCase)).Where(a => Keep(a.HtmlName)).Select(Line)
                : null,
            Attributes = description.Attributes
                .Where(a => !description.Type.IsUserControl || !string.Equals(a.DeclaredIn, description.Type.FullName, StringComparison.OrdinalIgnoreCase))
                .Where(a => Keep(a.HtmlName) || Keep(a.PropertyName ?? "")).Select(Line),
            Events = description.Events.Where(e => Keep(e.Name)).Select(e => $"{e.Name}{(e.Description is { } d ? " - " + Trim(d, 80) : "")}"),
            Triggers = filter is null || "trigger".Contains(filter, StringComparison.OrdinalIgnoreCase) ? TriggerGuide : null,
            description.MissingBase,
        });

        string Line(HmiControlAttribute a) =>
            $"{a.HtmlName} ({a.PropertyName}) : {a.TypeSummary}{(a.IsComplex ? " [script block]" : "")}{(a.IsBindingOnly ? " [binding only]" : "")}{(a.Required ? " [required]" : "")}{(a.DefaultValue is { } d ? " = " + Trim(d, 60) : "")}" +
            $"{(a.Bindable ? "" : " [not bindable]")}" +
            $"{(a.HtmlName.Equals("data-tchmi-target-user-control", StringComparison.OrdinalIgnoreCase) ? " [required on user control hosts, set once]" : a.ReadOnly ? " [read-only]" : "")}" +
            $"{(a.Visible ? "" : " [hidden in the designer]")} | {a.Category}{(a.DeclaredIn != description.Type.FullName ? " | from " + Short(a.DeclaredIn) : "")}";
    }

    [McpServerTool(Name = "list_hmi_functions"), Description(
        "Lists functions usable in TwinCAT HMI triggers and %f% expressions (framework, packages and the project's own), with " +
        "arguments and return type. Use search to filter or name to get one function in full.")]
    public static async Task<string> ListHmiFunctions(PlcProjectIndex index, XaeShellSession session,
        [Description("Optional text in the name, category or description.")] string? search = null,
        [Description("Optional exact function name (full or short) for one function in full.")] string? name = null,
        [Description(ProjectDescription)] string? project = null,
        CancellationToken cancellationToken = default)
    {
        var context = await ResolveAsync(index, session, project, cancellationToken);
        var functions = HmiControlCatalog.Load(context.Project.HmiprojPath).Functions;
        if (name is not null)
        {
            var function = functions.Find(name) ?? throw new ArgumentException(
                $"Unknown function '{name}'." + (functions.CloseMatches(name) is { Count: > 0 } close ? $" Did you mean {string.Join(", ", close)}?" : ""));
            return Serialize(function);
        }
        var list = (search is null ? functions.All : functions.Search(search)).Where(f => f.Visible || search is not null)
            .Select(f => $"{f.FullName}({string.Join(", ", f.Arguments.Select(a => $"{a.Name}: {a.TypeSummary}{(a.Required ? "" : "?")}"))}) -> {f.ReturnType} | {f.Category}{(f.IsProjectFunction ? " | project" : "")}")
            .ToList();
        return Serialize(new { Count = list.Count, Functions = list });
    }

    [McpServerTool(Name = "list_hmi_symbols"), Description(
        "Lists symbols a TwinCAT HMI page can bind with %s%Name%/s%: symbols mapped in the HMI server configuration (Mapped), " +
        "PLC variables from the project's TMC files that are not mapped yet (map them before use), and optionally the live list from " +
        "the running engineering server. Search with a substring or wildcard (e.g. 'PLC1.MAIN.*Motor*').")]
    public static async Task<string> ListHmiSymbols(PlcProjectIndex index, XaeShellSession session,
        [Description("Substring or wildcard pattern.")] string? search = null,
        [Description("auto (mapped and TMC, default), mapped (mapped in the server itself), unmapped (PLC variables not bindable yet), tmc (everything from the TMC files), or live (asks the running engineering server, read-only).")] string source = "auto",
        [Description("Maximum results (default 50).")] int limit = 50,
        [Description(ProjectDescription)] string? project = null,
        CancellationToken cancellationToken = default)
    {
        var context = await ResolveAsync(index, session, project, cancellationToken);
        var workspace = HmiWorkspace.Load(context.Project.HmiprojPath);
        HmiSymbolIndex symbols;
        if (source.Equals("live", StringComparison.OrdinalIgnoreCase))
        {
            var endpoint = context.Server?.Endpoint ?? throw new InvalidOperationException("No running engineering server for this project; live symbols need the project open in XAE.");
            var live = await new HmiServerSymbolClient(endpoint).ListSymbolsAsync(cancellationToken);
            symbols = HmiSymbolIndex.Build(live: live);
        }
        else
            symbols = workspace.Symbols;

        Func<HmiSymbolEntry, bool> keep = source.ToLowerInvariant() switch
        {
            "auto" or "live" => _ => true,
            "mapped" => e => e.Mapped,
            "unmapped" => e => !e.Bindable,
            "tmc" => e => e.Sources.HasFlag(HmiSymbolSources.Tmc),
            _ => throw new ArgumentException("source must be auto, mapped, unmapped, tmc or live."),
        };
        // Filter before limiting: mapped symbols sort first and would otherwise crowd out the requested ones.
        var matches = symbols.Search(search, int.MaxValue).Where(keep).ToList();
        var max = Math.Clamp(limit, 1, 1000);
        var entries = matches.Take(max).Select(e => new
        {
            e.Name,
            Binding = e.Binding is { } binding ? $"%s%{binding}%/s%" : null,
            e.Mapped,
            ViaMappedParent = e.ViaMappedParent ? true : (bool?)null,
            e.Type,
            e.PlcPath,
            e.Comment,
            Sources = e.Sources.ToString(),
        }).ToList();
        return Serialize(new
        {
            Source = source,
            Total = symbols.Entries.Count,
            MappedTotal = symbols.Entries.Count(e => e.Mapped),
            Matches = matches.Count,
            Count = entries.Count,
            Truncated = matches.Count > max ? true : (bool?)null,
            Symbols = entries,
            Hint = matches.Take(max).Any(e => e.ViaMappedParent)
                ? "Members of a mapped struct bind through the parent with '::' (use Binding as given); they need no mapping of their own."
                : matches.Take(max).Any(e => !e.Bindable) ? "Entries without Binding must be mapped in the HMI server before a %s% binding to them works." : null,
            Warnings = symbols.Issues.Select(i => i.Message).Concat(symbols.Entries.Count == 0 ? ["No symbols found: the server configuration or the TMC files could not be read."] : []).ToList() is { Count: > 0 } w ? w : null,
        });
    }

    /// <summary>How events and actions are written: the format the designer writes into data-tchmi-trigger.</summary>
    private static readonly string[] TriggerGuide =
    [
        "Events go in one <script data-tchmi-target-attribute=\"data-tchmi-trigger\" type=\"application/json\"> block on the control: a JSON array of { \"event\": ..., \"actions\": [...] }.",
        "Event strings: \"<controlId>.onPressed\" (any event listed above), \"%s%PLC1.X%/s%\" for a symbol change, \"%pp%Param%/pp%\" for a user control parameter change. Copy the spelling used by existing pages of the project (read_hmi_page control=<id>).",
        "WriteToSymbol: { \"objectType\": \"WriteToSymbol\", \"active\": true, \"symbolExpression\": \"%s%PLC1.MAIN.bStart%/s%\", \"value\": { \"objectType\": \"StaticValue\", \"valueType\": \"tchmi:general#/definitions/Boolean\", \"value\": true }, \"asyncWait\": true }",
        "Function: { \"objectType\": \"Function\", \"active\": true, \"fn\": \"TcHmi.Functions.Beckhoff.<Name>\", \"fnParams\": [ { \"objectType\": \"StaticValue\", \"valueType\": \"...\", \"value\": ... } ], \"asyncWait\": true } (names from list_hmi_functions).",
        "Condition: { \"objectType\": \"Condition\", \"active\": true, \"ifThenElse\": { \"if\": [ { \"compare1\": { \"objectType\": \"Symbol\", \"valueType\": \"...\", \"symbolExpression\": \"%s%...%/s%\" }, \"compare2\": { \"objectType\": \"StaticValue\", ... }, \"compareOperator\": \"==\", \"logic\": null } ], \"then\": [ ...actions ], \"else\": [ ...actions ] }, \"asyncWait\": true }",
        "Other action types seen in projects: JavaScript, SwitchCase, ControlApiFunction, Comment, ActionTemplate. Bindings inside values use the same %s%, %ctrl%Id::Prop%/ctrl% and %pp% syntax as attributes.",
    ];

    // --- project resolution -------------------------------------------------------------------------------------

    internal enum HmiMode { Ide, IdeElsewhere, Files }

    /// <param name="Server">In Ide mode only the attached XAE's own engineering server, never another XAE's.</param>
    /// <param name="SharedWithXaeProcessIds">
    /// Ide mode: other XAE processes whose engineering server also serves this folder. A disk write would raise
    /// their blocking reload prompt, so the write tools refuse while this is not empty.
    /// </param>
    internal sealed record HmiContext(HmiProjectRef Project, HmiMode Mode, string ModeDetail, HmiEngineeringServer? Server, IReadOnlyList<string> Warnings,
        IReadOnlyList<int>? SharedWithXaeProcessIds = null);

    /// <summary>
    /// Finds the HMI project and how it is open. Ide: the attached XAE's solution lists it. IdeElsewhere: a live
    /// engineering server for its folder belongs to another XAE (edits must go through that XAE; attach to it).
    /// Files: no IDE has it, so files are the only source of truth.
    /// </summary>
    internal static async Task<HmiContext> ResolveAsync(PlcProjectIndex index, XaeShellSession session, string? project, CancellationToken ct)
    {
        // "scratch:<id>": the scratch copy's project (Phase 6), resolved like any other path.
        if (new TwinCatMcp.Hmi.Scratch.HmiScratchStore().TryResolveProject(project, out var scratchProject))
            project = scratchProject;
        var connection = await session.GetXaeShellConnectionAsync(ct);
        var candidates = FindProjects(project, connection.SolutionPath, index.ProjectRoot);
        var chosen = candidates.Count switch
        {
            1 => candidates[0],
            0 => throw new ArgumentException(project is null
                ? $"No TwinCAT HMI project found in {connection.SolutionPath ?? index.ProjectRoot}. Pass project= (a .sln, .hmiproj or folder)."
                : $"No TwinCAT HMI project matches '{project}'."),
            _ => throw new ArgumentException($"Several TwinCAT HMI projects match: {string.Join(", ", candidates.Select(c => $"{c.Name} ({c.HmiprojPath})"))}. Pass project= with one of the paths."),
        };

        var warnings = new List<string>();
        var servers = HmiEngineeringServerLocator.FindRecent(chosen.Directory, TimeSpan.FromMinutes(2)).Where(s => !s.Stale).ToList();
        var inAttached = connection.SolutionPath is { } solution
            && SafeFind(solution).Any(r => HmiPathIdentity.Same(r.HmiprojPath, chosen.HmiprojPath));

        if (servers.Count > 1)
            warnings.Add($"{servers.Count} engineering servers serve this folder (processes {string.Join(", ", servers.Select(s => s.ProcessId))}); the project is open in more than one XAE, which also rewrites its configured port.");

        if (inAttached)
        {
            // The connected XAE's process (attached or launched by this server). Only its own engineering server is
            // used for HTTP checks and previews; another XAE's server may be wired to a real PLC.
            var xaePid = connection.Instance?.ProcessId ?? await session.GetXaeProcessIdAsync(ct);
            var own = xaePid is { } pid ? servers.FirstOrDefault(s => s.ParentProcessId == pid) : null;
            if (xaePid is null && servers.Count > 0)
                warnings.Add("The connected XAE's process id is unknown, so its engineering server cannot be told apart from another XAE's: no server is used for previews.");
            var shared = servers.Where(s => s.ParentIsXae && s.ParentProcessId is { } parent && parent != xaePid)
                .Select(s => s.ParentProcessId!.Value).Distinct().ToList();
            if (shared.Count > 0)
                warnings.Add($"The project is also open in another XAE (process {string.Join(", ", shared)}); writes are refused while it is.");
            return new HmiContext(chosen, HmiMode.Ide, "Open in the attached XAE.", own, warnings, shared);
        }
        if (servers.FirstOrDefault(s => s.ParentIsXae) is { } other)
            return new HmiContext(chosen, HmiMode.IdeElsewhere,
                $"Open in another XAE (process {other.ParentProcessId}). Reading works; edits must go through that XAE: attach_xae_shell to it first.", other, warnings);
        return new HmiContext(chosen, HmiMode.Files, "No XAE has the project open; files are the source of truth and there is no engineering server for previews.", servers.FirstOrDefault(), warnings);
    }

    private static IReadOnlyList<HmiProjectRef> FindProjects(string? project, string? attachedSolution, string projectRoot)
    {
        // A path is searched as a path only: a typo or an unreachable share fails instead of turning into a search of
        // the whole project root for a project by that "name".
        if (project is not null && HmiProjectLocator.LooksLikePath(project))
            return Search(project, throwOnMissing: true);
        var scope = SafeFind(attachedSolution ?? projectRoot);
        if (scope.Count == 0 && attachedSolution is not null)
            scope = SafeFind(projectRoot);
        return project is null ? scope : scope.Where(r => r.Name.Equals(project, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTime At, IReadOnlyList<HmiProjectRef> Projects)> FindCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Project discovery under a folder walks the tree, which takes seconds on a big repository; every tool call
    /// resolves the project again, so folder scans are reused for a minute. Files (.sln, .hmiproj) are read each time.
    /// </summary>
    private static IReadOnlyList<HmiProjectRef> SafeFind(string path) => Search(path, throwOnMissing: false);

    private static IReadOnlyList<HmiProjectRef> Search(string path, bool throwOnMissing)
    {
        var key = Path.GetFullPath(path);
        if (FindCache.TryGetValue(key, out var cached) && DateTime.UtcNow - cached.At < TimeSpan.FromMinutes(1))
            return cached.Projects;
        HmiProjectSearch search;
        try { search = HmiProjectLocator.Search(path); }
        catch (Exception ex) when (ex is HmiPathUnreachableException or FileNotFoundException or DirectoryNotFoundException)
        {
            if (throwOnMissing)
                throw new ArgumentException(ex is HmiPathUnreachableException ? ex.Message : $"'{path}' does not exist.", ex);
            return [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            if (throwOnMissing)
                throw new ArgumentException($"'{path}' cannot be searched: {ex.Message}", ex);
            return [];
        }
        if (search.Projects.Count == 0 && search.Capped && throwOnMissing)
            throw new ArgumentException($"No TwinCAT HMI project found in '{path}' ({search.CapReason}). Pass the folder that holds the .sln or the HMI project.");
        if (Directory.Exists(key))
            FindCache[key] = (DateTime.UtcNow, search.Projects);
        return search.Projects;
    }


    // --- helpers -------------------------------------------------------------------------------------------------

    private static bool IsModuleNone(string? module) => module is null || module.Equals("none", StringComparison.OrdinalIgnoreCase);

    private static HashSet<string> Registered(HmiConfig? config)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (config is null)
            return set;
        foreach (var url in config.Views.Concat(config.Content).Concat(config.UserControls).Concat(config.UserFunctions).Concat(config.DependencyFiles.Select(d => d.Name)))
            set.Add(HmiPaths.ToUrl(url));
        return set;
    }

    private static bool? RegistrationOf(HmiProjectItem item, HashSet<string> registered) => item.Kind switch
    {
        HmiItemKind.View or HmiItemKind.Content or HmiItemKind.UserControl => registered.Contains(item.Url),
        HmiItemKind.Function or HmiItemKind.Script => registered.Contains(Path.ChangeExtension(item.Url, ".js")),
        _ => null,
    };

    private static bool IsDefault(HmiControlCatalog catalog, Dictionary<string, HmiControlDescription?> cache, string type, string attribute, string value)
    {
        if (!cache.TryGetValue(type, out var description))
            cache[type] = description = catalog.Describe(type);
        var declared = description?.FindAttribute(attribute);
        if (declared?.DefaultValue is not { } defaultJson)
            return false;
        try
        {
            using var parsed = JsonDocument.Parse(defaultJson);
            var root = parsed.RootElement;
            switch (root.ValueKind)
            {
                case JsonValueKind.True or JsonValueKind.False:
                    // The designer writes "True"/"False".
                    return bool.TryParse(value, out var flag) && flag == (root.ValueKind == JsonValueKind.True);
                case JsonValueKind.Number:
                    return double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var number)
                           && root.TryGetDouble(out var expectedNumber) && number == expectedNumber;
                case JsonValueKind.String:
                    return string.Equals(root.GetString(), value, StringComparison.Ordinal);
                case JsonValueKind.Object or JsonValueKind.Array:
                    return JsonEquals(defaultJson, value);
                default:
                    return string.Equals(root.GetRawText(), value, StringComparison.Ordinal);
            }
        }
        catch (JsonException) { return false; }
    }

    private static bool JsonEquals(string a, string b)
    {
        try
        {
            using var x = JsonDocument.Parse(a);
            using var y = JsonDocument.Parse(b);
            return JsonElement.DeepEquals(x.RootElement, y.RootElement);
        }
        catch (JsonException) { return false; }
    }

    private static object Model(HmiControlNode node, int depth, Func<string, string, string, bool> isDefault)
    {
        // The designer sometimes writes an attribute twice on one element; the browser keeps the first.
        var attributes = node.Attributes.Where(a => a.Name is not ("id" or "data-tchmi-type")).GroupBy(a => a.Name, StringComparer.OrdinalIgnoreCase).ToList();
        var type = node.Type ?? "";
        return new
        {
            node.Id,
            node.Type,
            node.Line,
            Attributes = attributes.Select(g => g.First())
                .Where(a => !isDefault(type, a.Name, a.IsScriptBlock ? a.Value.Trim() : a.Value))
                .ToDictionary(a => a.Name, a => a.IsScriptBlock ? a.Value.Trim() : a.Value),
            Repeated = attributes.Where(g => g.Count() > 1).Select(g => g.Key).ToList() is { Count: > 0 } repeated ? repeated : null,
            Children = depth > 0 && node.Children.Count > 0 ? node.Children.Where(c => c.IsControl).Select(c => Model(c, depth - 1, isDefault)).ToList() : null,
        };
    }

    private static string Short(string type) => type.Contains('.') ? type[(type.LastIndexOf('.') + 1)..] : type;

    private static string Trim(string text, int max)
    {
        var flat = string.Join(' ', text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()));
        return flat.Length > max ? flat[..(max - 1)] + "…" : flat;
    }

    private static string Serialize(object value) => JsonSerializer.Serialize(value, Json);
}
