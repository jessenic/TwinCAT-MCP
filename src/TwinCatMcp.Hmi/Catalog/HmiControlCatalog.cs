using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TwinCatMcp.Hmi.Markup;

namespace TwinCatMcp.Hmi.Catalog;

/// <summary>Default size the designer gives a new instance (Description.json geometry, or a user control's own size).</summary>
public sealed record HmiSize(double Width, double Height);

/// <summary>How the existing instances of a user control are sized, so a new one can match them.</summary>
/// <param name="Path">The user control's project URL, as data-tchmi-target-user-control writes it.</param>
/// <param name="Instances">TcHmiUserControlHost elements that show it.</param>
/// <param name="CommonSize">The most common px width x height among them, or null when none has both in px.</param>
/// <param name="CommonSizeCount">Instances with exactly that size.</param>
public sealed record HmiUserControlUsage(string Path, int Instances, HmiSize? CommonSize, int CommonSizeCount);

/// <summary>A control type that can be placed on a page.</summary>
/// <param name="FullName">
/// The data-tchmi-type value ("TcHmi.Controls.Beckhoff.TcHmiButton"). For a project user control it is the
/// user control's project URL ("Controls/Motor.usercontrol"): instances are TcHmiUserControlHost elements
/// whose data-tchmi-target-user-control names that path.
/// </param>
/// <param name="Package">The package id, or null for a project user control.</param>
/// <param name="Category">The toolbox category ("Common", "Charts", …), or "User Controls".</param>
/// <param name="Visible">False for abstract or internal types the toolbox hides (TcHmiControl, TcHmiPartial).</param>
/// <param name="SourcePath">Full path of the Description.json, or of the .usercontrol.</param>
/// <param name="DefaultSize">
/// Package control: Description.json's geometry. User control: per dimension, the root element's px width or height
/// when it has one (the user control then has a fixed size), else its creator viewport, the size it was designed at
/// and the size the designer gives a new host. 500x500 is the viewport a new user control starts with: when
/// <see cref="DefaultSizeSource"/> says so, the size was never chosen and the existing instances
/// (<see cref="HmiControlCatalog.UserControlUsage"/>) are the better guide.
/// </param>
public sealed record HmiControlType(
    string FullName,
    string ShortName,
    string? Namespace,
    string? Package,
    string? DisplayName,
    string? Category,
    string? Description,
    string? BaseType,
    bool IsUserControl,
    bool Visible,
    HmiSize? DefaultSize,
    string SourcePath)
{
    /// <summary>
    /// Where <see cref="DefaultSize"/> comes from: "Description.json", "root size", "creator viewport", "root size
    /// and creator viewport", or "creator viewport (500x500, the designer's default for a new user control)".
    /// </summary>
    public string? DefaultSizeSource { get; init; }

    /// <summary>
    /// A user control's root layout in the outline's notation (<see cref="HmiOutline"/>), e.g. "W100% HContent": a
    /// root of 100% fills whatever size the host is given; a Content mode makes the host follow the content.
    /// </summary>
    public string? RootLayout { get; init; }
}

/// <summary>An attribute a control accepts, with what is needed to write it in markup.</summary>
/// <param name="HtmlName">The markup name ("data-tchmi-text").</param>
/// <param name="PropertyName">The property name used by bindings (%ctrl%Id::Text%/ctrl%) and scripts.</param>
/// <param name="IsComplex">
/// Object or array values: a literal value goes in a script block, never inline; a single binding is still inline.
/// False for symbol and control attributes (<see cref="IsBindingOnly"/>), which take only an inline binding.
/// </param>
/// <param name="DefaultValue">
/// JSON text of the value the control uses when the attribute is left out (Description.json
/// defaultValueInternal, else defaultValue), or null when there is none.
/// </param>
/// <param name="Themeable">"Standard", "Advanced" or "None": whether a theme may set it.</param>
/// <param name="ReadOnly">
/// A runtime output (rendered-width, selected-value, is-playing): the control sets it and a page only reads or binds
/// it, so it is not written in markup. Description.json also says readOnly for id, data-tchmi-type and
/// data-tchmi-target-user-control, which have no setter but must be written once; those are
/// <see cref="Required"/> instead and not ReadOnly.
/// </param>
/// <param name="DeclaredIn">Full name of the type in the base chain that declares it (or the user control path).</param>
public sealed record HmiControlAttribute(
    string HtmlName,
    string? PropertyName,
    string? DisplayName,
    string? TypeRef,
    string TypeSummary,
    bool IsComplex,
    string? DefaultValue,
    string? Category,
    bool Bindable,
    bool Visible,
    string? Themeable,
    bool ReadOnly,
    bool Heritable,
    string? Description,
    string DeclaredIn)
{
    /// <summary>The kind of <see cref="TypeRef"/>.</summary>
    public HmiTypeKind TypeKind { get; init; }

    /// <summary>Must be written on every instance (Description.json requiredOnCompile): id, data-tchmi-type, target-user-control.</summary>
    public bool Required { get; init; }

    /// <summary>
    /// A symbol or control attribute (<see cref="HmiTypeKind.Symbol"/>, <see cref="HmiTypeKind.Control"/>): it has
    /// no literal value, only a single binding written inline, e.g. data-tchmi-state-symbol="%s%PLC1.MAIN.bRun%/s%"
    /// or data-tchmi-target-region="%ctrl%MainRegion%/ctrl%". Never a script block, though the schema says object.
    /// </summary>
    public bool IsBindingOnly => TypeKind is HmiTypeKind.Symbol or HmiTypeKind.Control;
}

/// <summary>An event a control raises (".onPressed"), for data-tchmi-trigger entries.</summary>
public sealed record HmiControlEvent(string Name, string? DisplayName, string? Description, bool Heritable, string DeclaredIn);

/// <summary>A control type with its base chain merged: everything a page may set on an instance.</summary>
/// <param name="BaseChain">The type, then its base, up to TcHmiControl.</param>
/// <param name="Attributes">The type's own attributes first, then inherited ones; a redeclared attribute appears once, from the most derived type.</param>
/// <param name="MissingBase">A base type that could not be found (its package is not restored), cutting the chain short.</param>
public sealed record HmiControlDescription(
    HmiControlType Type,
    IReadOnlyList<string> BaseChain,
    IReadOnlyList<HmiControlAttribute> Attributes,
    IReadOnlyList<HmiControlEvent> Events,
    string? MissingBase)
{
    /// <summary>
    /// A user control's own parameters (its .usercontrol.json), without the ~60 attributes every host inherits from
    /// TcHmiUserControlHost and TcHmiControl; empty for a package control.
    /// </summary>
    public IReadOnlyList<HmiControlAttribute> Parameters => Type.IsUserControl
        ? Attributes.Where(a => string.Equals(a.DeclaredIn, Type.FullName, StringComparison.OrdinalIgnoreCase)).ToList()
        : [];

    /// <summary>
    /// The start tag of a new instance, e.g.
    /// <c>&lt;div id="Motor_1" data-tchmi-type="TcHmi.Controls.System.TcHmiUserControlHost" data-tchmi-target-user-control="Controls/Motor.usercontrol" data-tchmi-left="0" data-tchmi-top="0" data-tchmi-width="74" data-tchmi-height="28" data-tchmi-motor-name="…"&gt;</c>.
    /// A user control is not a type of its own: an instance is a TcHmiUserControlHost whose
    /// data-tchmi-target-user-control is the user control's path (<see cref="HmiControlType.FullName"/>), and its
    /// parameters are attributes of the host. "…" marks parameter values to fill in; position and id are placeholders.
    /// </summary>
    /// <param name="usage">
    /// How the project's existing instances are sized (<see cref="HmiControlCatalog.UserControlUsage"/>): their most
    /// common size wins over <see cref="HmiControlType.DefaultSize"/>, which for a user control is only the size it
    /// was designed at (e.g. 240x100 designed, 74x28 on the pages), unless only one of several instances has it.
    /// </param>
    public string PlacementHint(HmiUserControlUsage? usage = null)
    {
        var builder = new StringBuilder($"<div id=\"{Type.ShortName}_1\"");
        if (Type.IsUserControl)
            builder.Append($" data-tchmi-type=\"{HmiControlCatalog.UserControlHostType}\" data-tchmi-target-user-control=\"{Type.FullName}\"");
        else
            builder.Append($" data-tchmi-type=\"{Type.FullName}\"");
        builder.Append(" data-tchmi-left=\"0\" data-tchmi-top=\"0\"");
        if ((PreferUsage(usage) ? usage!.CommonSize : Type.DefaultSize) is { } size)
            builder.Append(CultureInfo.InvariantCulture, $" data-tchmi-width=\"{size.Width}\" data-tchmi-height=\"{size.Height}\"");
        foreach (var parameter in Parameters.Where(p => p.Visible))
            builder.Append(' ').Append(parameter.HtmlName).Append("=\"…\"");
        return builder.Append('>').ToString();
    }

    /// <summary>
    /// Whether the instances' common size is a better guide than <see cref="HmiControlType.DefaultSize"/>: when
    /// several instances share it, when every instance has it, or when there is no chosen default (none, or the
    /// untouched 500x500 viewport). One instance out of many is not a convention: a value-field user control seen with 12 hosts of
    /// which no two share a size, and the first of them (325x40) is no better than the 400x30 it was designed at.
    /// </summary>
    private bool PreferUsage(HmiUserControlUsage? usage)
        => usage?.CommonSize is not null
           && (usage.CommonSizeCount >= 2 || usage.CommonSizeCount == usage.Instances
               || Type.DefaultSize is null || Type.DefaultSizeSource?.Contains("designer's default", StringComparison.Ordinal) == true);

    public HmiControlAttribute? FindAttribute(string name)
    {
        var key = name.Trim();
        return Attributes.FirstOrDefault(a => string.Equals(a.HtmlName, key, StringComparison.OrdinalIgnoreCase))
            ?? Attributes.FirstOrDefault(a => string.Equals(a.PropertyName, key, StringComparison.OrdinalIgnoreCase))
            ?? Attributes.FirstOrDefault(a => string.Equals(a.HtmlName, "data-tchmi-" + key, StringComparison.OrdinalIgnoreCase));
    }
}

/// <summary>
/// The control and function catalog for an HMI project's exact package versions, read from the restored NuGet
/// packages, plus the project's own user controls and functions.
///
/// Each client package's runtimes\native1.12-tchmi\Manifest.json lists its controls (modules of type Control:
/// basePath + descriptionFile, toolboxCategory "&lt;PackageId&gt;:&lt;n&gt;" named by some package's
/// provideMetadata.toolbox) and functions. A control's Description.json declares only its own attributes and
/// events; the rest are inherited along "base" down to the Framework's Controls/System/TcHmiControl, which is
/// why <see cref="Describe(string)"/> merges the chain. Attribute types are tchmi:* schema refs resolved by
/// <see cref="HmiSchemaResolver"/>.
///
/// A catalog is cached per project and reused until packages.config, the restore state or a project
/// user-control or function file changes.
/// </summary>
public sealed partial class HmiControlCatalog
{
    public const string UserControlHostType = "TcHmi.Controls.System.TcHmiUserControlHost";
    public const string UserControlCategory = "User Controls";

    /// <summary>
    /// How attribute values are written, as a legend for attribute listings. Checked against the corpus: every
    /// literal value of an IsComplex attribute is a script block and none is inline; the inline values of complex
    /// attributes are all single bindings; every symbol and control attribute is an inline binding.
    /// </summary>
    public const string ValueRules =
        "Any attribute may instead hold one binding, written inline: %s%PLC1.MAIN.x%/s%, %ctrl%Id::Property%/ctrl%, %pp%Param%/pp%, %i%Internal%/i% or %f%expression%/f%. " +
        "Only a literal object or array value ([script block]) goes in <script data-tchmi-target-attribute=\"data-tchmi-…\" type=\"application/json\"> inside the control's div. " +
        "A symbol or control attribute ([binding only]) has no literal value: write one inline binding, e.g. data-tchmi-state-symbol=\"%s%PLC1.MAIN.bRun%/s%\" or data-tchmi-target-region=\"%ctrl%MainRegion%/ctrl%\".";

    private static readonly ConcurrentDictionary<string, (string Fingerprint, HmiControlCatalog Catalog)> Cache = new(StringComparer.OrdinalIgnoreCase);

    private readonly Dictionary<string, Entry> _byFullName;

    private sealed record Entry(HmiControlType Type, IReadOnlyList<HmiControlAttribute> Attributes, IReadOnlyList<HmiControlEvent> Events);

    private HmiControlCatalog(string projectDirectory, HmiPackageSet packages, List<Entry> entries, HmiSchemaResolver schemas, HmiFunctionCatalog functions, List<string> warnings)
    {
        ProjectDirectory = projectDirectory;
        Packages = packages;
        Schemas = schemas;
        Functions = functions;
        Warnings = warnings;
        _byFullName = new(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
            if (!_byFullName.TryAdd(entry.Type.FullName, entry))
                warnings.Add($"Control type {entry.Type.FullName} is declared twice; using the one in {_byFullName[entry.Type.FullName].Type.SourcePath}.");
        ControlTypes = _byFullName.Values.Select(e => e.Type)
            .OrderBy(t => t.IsUserControl).ThenBy(t => t.FullName, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public string ProjectDirectory { get; }
    public HmiPackageSet Packages { get; }

    /// <summary>True when pinned packages are missing: the catalog then lacks their controls (a restore fixes it).</summary>
    public bool RestoreNeeded => Packages.RestoreNeeded;

    /// <summary>Package control types (sorted by full name), then project user controls.</summary>
    public IReadOnlyList<HmiControlType> ControlTypes { get; }

    public HmiFunctionCatalog Functions { get; }
    public HmiSchemaResolver Schemas { get; }

    /// <summary>Files that could not be read or made no sense; the catalog is built from the rest.</summary>
    public IReadOnlyList<string> Warnings { get; }

    /// <summary>Resolves a tchmi:framework, tchmi:general or tchmi:project type ref.</summary>
    public HmiTypeInfo ResolveType(string typeRef) => Schemas.Resolve(typeRef);

    /// <summary>
    /// Finds a type by full name, by short name ("TcHmiButton"; a package type wins over a user control of the same
    /// name), or a user control by its path with or without the .usercontrol extension and in either slash style.
    /// </summary>
    public HmiControlType? FindType(string typeOrShortName) => FindEntry(typeOrShortName)?.Type;

    /// <summary>Attributes and events with the base chain merged, or null for an unknown type.</summary>
    public HmiControlDescription? Describe(string typeOrShortName) => Describe(typeOrShortName, out _);

    /// <summary>As <see cref="Describe(string)"/>; for an unknown type, <paramref name="closeMatches"/> holds the nearest full names.</summary>
    public HmiControlDescription? Describe(string typeOrShortName, out IReadOnlyList<string> closeMatches)
    {
        var entry = FindEntry(typeOrShortName);
        if (entry is null)
        {
            closeMatches = CloseMatches(typeOrShortName);
            return null;
        }
        closeMatches = [];

        var chain = new List<Entry> { entry };
        string? missingBase = null;
        for (var baseName = entry.Type.BaseType; baseName is not null;)
        {
            if (!_byFullName.TryGetValue(baseName, out var next) || chain.Contains(next))
            {
                missingBase = chain.Any(c => string.Equals(c.Type.FullName, baseName, StringComparison.OrdinalIgnoreCase)) ? null : baseName;
                break;
            }
            chain.Add(next);
            baseName = next.Type.BaseType;
        }

        var attributes = new List<HmiControlAttribute>();
        var attributeNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var events = new List<HmiControlEvent>();
        var eventNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < chain.Count; i++)
        {
            // An attribute redeclared lower in the chain (TcHmiButton's width mode) replaces the base declaration;
            // a base attribute marked heritable=false stays with the base.
            foreach (var attribute in chain[i].Attributes)
                if ((i == 0 || attribute.Heritable) && attributeNames.Add(attribute.HtmlName))
                    attributes.Add(attribute);
            foreach (var e in chain[i].Events)
                if ((i == 0 || e.Heritable) && eventNames.Add(e.Name))
                    events.Add(e);
        }
        return new HmiControlDescription(entry.Type, chain.Select(c => c.Type.FullName).ToList(), attributes, events, missingBase);
    }

    /// <summary>"Did you mean" full names for a type name that matched nothing.</summary>
    public IReadOnlyList<string> CloseMatches(string typeOrShortName, int max = 5)
        => CatalogFiles.CloseMatches(typeOrShortName, ControlTypes.Select(t => (t.ShortName, t.FullName)), max);

    private Entry? FindEntry(string typeOrShortName)
    {
        var key = typeOrShortName.Trim();
        if (key.Length == 0)
            return null;
        if (_byFullName.TryGetValue(key, out var exact))
            return exact;

        var url = HmiPaths.ToUrl(key);
        if (_byFullName.TryGetValue(url, out var userControl) || _byFullName.TryGetValue(url + ".usercontrol", out userControl))
            return userControl;

        return _byFullName.Values
            .Where(e => string.Equals(e.Type.ShortName, key, StringComparison.OrdinalIgnoreCase))
            .OrderBy(e => e.Type.IsUserControl)
            .ThenBy(e => e.Type.FullName.StartsWith("TcHmi.Controls.Beckhoff.", StringComparison.Ordinal) ? 0 : 1)
            .FirstOrDefault();
    }

    /// <summary>
    /// The catalog for the project (its folder or .hmiproj path). Never throws for missing or unrestored packages:
    /// those show as <see cref="RestoreNeeded"/> and an emptier catalog.
    /// </summary>
    public static HmiControlCatalog Load(string projectDirectory)
    {
        var directory = HmiPackages.NormalizeProjectDirectory(projectDirectory);
        var packages = HmiPackages.Read(directory);
        var fingerprint = Fingerprint(directory, packages);
        if (Cache.TryGetValue(directory, out var cached) && cached.Fingerprint == fingerprint)
            return cached.Catalog;

        var catalog = Build(directory, packages);
        Cache[directory] = (fingerprint, catalog);
        return catalog;
    }

    /// <summary>
    /// packages.config content, where each package resolved to (a restore changes the catalog without touching
    /// packages.config), and the timestamps of the project files the catalog reads.
    /// </summary>
    private static string Fingerprint(string directory, HmiPackageSet packages)
    {
        var text = new StringBuilder();
        if (packages.PackagesConfigPath is not null && File.Exists(packages.PackagesConfigPath))
            text.Append(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(packages.PackagesConfigPath)))).Append('\n');
        foreach (var package in packages.Packages)
            text.Append(package.Id).Append('|').Append(package.RuntimePath ?? package.Directory ?? "-").Append('\n');
        foreach (var pattern in new[] { "*.usercontrol", "*.usercontrol.json", "*.function.json" })
            foreach (var file in CatalogFiles.EnumerateProjectFiles(directory, pattern))
                text.Append(file).Append('|').Append(File.GetLastWriteTimeUtc(file).Ticks).Append('\n');
        foreach (var schema in new[] { "tchmi.project.Schema.json", "tchmi.framework.Schema.json" })
        {
            var path = Path.Combine(directory, "Properties", schema);
            if (File.Exists(path))
                text.Append(path).Append('|').Append(File.GetLastWriteTimeUtc(path).Ticks).Append('\n');
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }

    private static HmiControlCatalog Build(string directory, HmiPackageSet packages)
    {
        var warnings = new List<string>();
        if (packages.Error is not null)
            warnings.Add(packages.Error);
        var restored = packages.Packages.Where(p => p.RuntimePath is not null)
            // Framework first: its Types.Schema.json is the base of tchmi:framework and its system controls the base of every chain.
            .OrderBy(p => string.Equals(p.Id, HmiPackages.FrameworkId, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ToList();

        var manifests = new List<(HmiPackage Package, JsonElement Manifest)>();
        foreach (var package in restored)
        {
            var path = Path.Combine(package.RuntimePath!, "Manifest.json");
            if (!File.Exists(path))
                continue;
            if (CatalogFiles.TryRead(path, out var manifest, out var error))
                manifests.Add((package, manifest));
            else
                warnings.Add(error!);
        }

        var schemas = BuildSchemas(directory, packages, restored, warnings);
        var toolbox = ToolboxNames(manifests.Select(m => m.Manifest));
        var entries = new List<Entry>();
        foreach (var (package, manifest) in manifests)
            foreach (var module in manifest.Array("modules").Where(m => m.Str("type") == "Control"))
            {
                var file = Path.GetFullPath(Path.Combine(package.RuntimePath!, module.Str("basePath") ?? "", module.Str("descriptionFile") ?? "Description.json"));
                if (!File.Exists(file))
                {
                    warnings.Add($"{package.Id}: control description {file} is missing.");
                    continue;
                }
                if (ReadControl(file, package.Id, CategoryName(module.Str("toolboxCategory"), toolbox), schemas, warnings) is { } entry)
                    entries.Add(entry);
            }

        foreach (var file in CatalogFiles.EnumerateProjectFiles(directory, "*.usercontrol"))
            entries.Add(ReadUserControl(directory, file, schemas, warnings));

        var functions = HmiFunctionCatalog.Build(packages, directory, schemas, warnings);
        return new HmiControlCatalog(directory, packages, entries, schemas, functions, warnings);
    }

    /// <summary>
    /// Schema sources in priority order: the pinned packages' own Types.Schema.json files, the general schema from
    /// the pinned Server.Engineering (or any restored version of it) with the server schema beside it, then the IDE's
    /// merged copies in Properties.
    /// </summary>
    private static HmiSchemaResolver BuildSchemas(string directory, HmiPackageSet packages, List<HmiPackage> restored, List<string> warnings)
    {
        var schemas = new HmiSchemaResolver();
        foreach (var package in restored)
        {
            var root = Path.Combine(package.RuntimePath!, "Schema", "Types.Schema.json");
            if (File.Exists(root))
                schemas.AddFile(HmiSchemaResolver.Framework, root, warnings);
            foreach (var file in SafeFiles(package.RuntimePath!, "Types.Schema.json").Where(f => !string.Equals(f, Path.GetFullPath(root), StringComparison.OrdinalIgnoreCase)))
                schemas.AddFile(HmiSchemaResolver.Framework, file, warnings);
        }

        if (FindGeneralSchema(packages) is { } general)
        {
            schemas.AddFile(HmiSchemaResolver.General, general, warnings);
            // tchmi:server (event filters and other server types a few controls use) sits next to it.
            var server = Path.Combine(Path.GetDirectoryName(general)!, "TcHmiSrv.Schema.json");
            if (File.Exists(server))
                schemas.AddFile(HmiSchemaResolver.Server, server, warnings);
        }

        var merged = Path.Combine(directory, "Properties", "tchmi.framework.Schema.json");
        if (File.Exists(merged))
            schemas.AddFile(HmiSchemaResolver.Framework, merged, warnings);
        var project = Path.Combine(directory, "Properties", "tchmi.project.Schema.json");
        if (File.Exists(project))
            schemas.AddFile(HmiSchemaResolver.Project, project, warnings);
        return schemas;
    }

    /// <summary>
    /// tchmi.general.Schema.json ships only in Beckhoff.TwinCAT.HMI.Server.Engineering (runtimes\&lt;rid&gt;\native).
    /// 1.12-generation projects often do not pin that package, so any restored version in the Packages folder is
    /// used (newest first: the general types only ever gained definitions), then the Framework package.
    /// </summary>
    private static string? FindGeneralSchema(HmiPackageSet packages)
    {
        var directories = new List<string>();
        if (packages.Find(HmiPackages.ServerEngineeringId) is { Directory: { } pinned })
            directories.Add(pinned);
        if (packages.PackagesFolder is { } folder && Directory.Exists(folder))
        {
            try
            {
                directories.AddRange(Directory.GetDirectories(folder, HmiPackages.ServerEngineeringId + ".*")
                    .OrderByDescending(d => ParseVersion(Path.GetFileName(d)[(HmiPackages.ServerEngineeringId.Length + 1)..])));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        if (packages.Find(HmiPackages.FrameworkId) is { Directory: { } framework })
            directories.Add(framework);

        foreach (var dir in directories.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var preferred = Path.Combine(dir, "runtimes", "win-x64", "native", "tchmi.general.Schema.json");
            if (File.Exists(preferred))
                return preferred;
            if (SafeFiles(dir, "tchmi.general.Schema.json").FirstOrDefault() is { } any)
                return any;
        }
        return null;
    }

    private static Version ParseVersion(string text) => Version.TryParse(text.Split('-')[0], out var v) ? v : new Version(0, 0);

    private static IEnumerable<string> SafeFiles(string directory, string pattern)
    {
        try { return Directory.GetFiles(directory, pattern, SearchOption.AllDirectories).Select(Path.GetFullPath).Order(StringComparer.OrdinalIgnoreCase).ToList(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    /// <summary>
    /// provideMetadata.toolbox of every package: { "Beckhoff.TwinCAT.HMI.Controls": { "200": "Common" } }. A name
    /// may also be localized ({ "default": "Vision", "de-DE": "Vision", "en-US": "Vision" }, Vision.Controls), and
    /// the 1.12 Framework names its system category nowhere: its modules say "Beckhoff.TwinCAT.HMI:200", which the
    /// IDE shows as "System" (the 14.x Framework declares exactly that), so that one is built in.
    /// </summary>
    private static Dictionary<string, string> ToolboxNames(IEnumerable<JsonElement> manifests)
    {
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var manifest in manifests)
            if (manifest.Prop("provideMetadata")?.Prop("toolbox") is { ValueKind: JsonValueKind.Object } toolbox)
                foreach (var group in toolbox.EnumerateObject().Where(g => g.Value.ValueKind == JsonValueKind.Object))
                    foreach (var category in group.Value.EnumerateObject())
                        if (ToolboxName(category.Value) is { } name)
                            names.TryAdd($"{group.Name}:{category.Name}", name);
        names.TryAdd("Beckhoff.TwinCAT.HMI:200", "System");
        return names;
    }

    private static string? ToolboxName(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => NullIfEmpty(value.GetString()),
        JsonValueKind.Object => NullIfEmpty(value.Str("default")) ?? NullIfEmpty(value.Str("en-US"))
            ?? value.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.String)
                .Select(p => NullIfEmpty(p.Value.GetString())).FirstOrDefault(n => n is not null),
        _ => null,
    };

    /// <summary>"Beckhoff.TwinCAT.HMI.Controls:200" -> "Common"; an id nobody names stays as written.</summary>
    private static string? CategoryName(string? toolboxCategory, Dictionary<string, string> names)
        => toolboxCategory is null ? null : names.TryGetValue(toolboxCategory, out var name) ? name : toolboxCategory;

    private static Entry? ReadControl(string file, string packageId, string? category, HmiSchemaResolver schemas, List<string> warnings)
    {
        if (!CatalogFiles.TryRead(file, out var description, out var error))
        {
            warnings.Add(error!);
            return null;
        }
        var name = description.Str("name");
        if (string.IsNullOrEmpty(name))
        {
            warnings.Add($"{file}: no control name.");
            return null;
        }
        var ns = description.Str("namespace");
        var fullName = string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}";
        HmiSize? size = null;
        if (description.Prop("properties")?.Prop("geometry") is { } geometry
            && geometry.Number("width") is { } w && geometry.Number("height") is { } h && (w > 0 || h > 0))
            size = new HmiSize(w, h);

        var type = new HmiControlType(fullName, name, ns, packageId, description.Str("displayName"), category,
            NullIfEmpty(description.Str("description")), NullIfEmpty(description.Str("base")), IsUserControl: false,
            description.Bool("visible") ?? true, size, file)
        {
            DefaultSizeSource = size is null ? null : "Description.json",
        };
        var attributes = description.Array("attributes").Select(a => ReadAttribute(a, fullName, schemas)).Where(a => a is not null).Select(a => a!).ToList();
        var events = description.Array("events")
            .Where(e => e.Str("name") is not null)
            .Select(e => new HmiControlEvent(e.Str("name")!, e.Str("displayName"), NullIfEmpty(e.Str("description")), e.Bool("heritable") ?? true, fullName))
            .ToList();
        return new Entry(type, attributes, events);
    }

    /// <summary>
    /// A Description.json attribute or a .usercontrol.json parameter (same shape). The effective default is
    /// defaultValueInternal (what the control uses when the attribute is absent); defaultValue is what the
    /// designer writes into new instances and is usually null for package controls but set for user controls.
    /// </summary>
    private static HmiControlAttribute? ReadAttribute(JsonElement a, string declaredIn, HmiSchemaResolver schemas)
    {
        var name = a.Str("name");
        if (string.IsNullOrEmpty(name))
            return null;
        var typeRef = a.Str("type");
        var type = typeRef is null ? null : schemas.Resolve(typeRef);
        var required = a.Bool("requiredOnCompile") ?? false;
        return new HmiControlAttribute(
            name,
            NullIfEmpty(a.Str("propertyName")),
            a.Str("displayName"),
            typeRef,
            type?.Summary ?? "Any",
            type?.IsComplex ?? false,
            a.Raw("defaultValueInternal") ?? a.Raw("defaultValue"),
            NullIfEmpty(a.Str("category")),
            a.Bool("bindable") ?? true,
            a.Bool("visible") ?? true,
            a.Text("themeable"),
            // readOnly + requiredOnCompile (id, type, target-user-control) means "no setter, written once", not output.
            (a.Bool("readOnly") ?? false) && !required,
            a.Bool("heritable") ?? true,
            NullIfEmpty(a.Str("description")),
            declaredIn)
        {
            TypeKind = type?.Kind ?? HmiTypeKind.Unknown,
            Required = required,
        };
    }

    /// <summary>The creator viewport a new user control gets; a user control still at this size was never sized.</summary>
    private static readonly HmiSize NewUserControlViewport = new(500, 500);

    /// <summary>
    /// A project user control: its parameters (the dependent .usercontrol.json) on top of TcHmiUserControlHost,
    /// which is the type an instance actually has. The default size is read from the root element of the
    /// .usercontrol; see <see cref="HmiControlType.DefaultSize"/>.
    /// </summary>
    private static Entry ReadUserControl(string projectDirectory, string file, HmiSchemaResolver schemas, List<string> warnings)
    {
        var url = HmiPaths.RelativeUrl(projectDirectory, file);
        string? description = null;
        var attributes = new List<HmiControlAttribute>();
        var config = file + ".json";
        if (File.Exists(config))
        {
            if (CatalogFiles.TryRead(config, out var root, out var error))
            {
                description = NullIfEmpty(root.Str("description"));
                attributes.AddRange(root.Array("parameters").Select(p => ReadAttribute(p, url, schemas)).Where(p => p is not null).Select(p => p!));
            }
            else
            {
                warnings.Add(error!);
            }
        }

        HmiSize? size = null;
        string? sizeSource = null, rootLayout = null;
        try
        {
            // The whole file is parsed (not just the first tag) so that a leading comment, an attribute repeated by
            // hand (the first one wins, as in the browser) or a '>' inside a value cannot mislead it.
            var rootNode = HmiMarkupDocument.Load(file).Root;
            (size, sizeSource) = UserControlSize(rootNode);
            rootLayout = NullIfEmpty(HmiOutline.SizeGeometry(rootNode));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or DecoderFallbackException)
        {
            warnings.Add($"{file}: {ex.Message}");
        }

        var name = Path.GetFileNameWithoutExtension(file);
        var type = new HmiControlType(url, name, null, null, name, UserControlCategory, description, UserControlHostType,
            IsUserControl: true, Visible: true, size, Path.GetFullPath(file))
        {
            DefaultSizeSource = sizeSource,
            RootLayout = rootLayout,
        };
        return new Entry(type, attributes, []);
    }

    /// <summary>
    /// Per dimension the root's own px size (mode Value), else the creator viewport. A root of 100% (the designer's
    /// default) fills its host, so the viewport it was designed in is the size it is meant to be shown at.
    /// </summary>
    private static (HmiSize? Size, string? Source) UserControlSize(HmiControlNode root)
    {
        static double? Fixed(HmiLength? length, string? mode)
            => length is { IsPixels: true, Value: > 0 } && (mode is null || mode.Equals("Value", StringComparison.OrdinalIgnoreCase)) ? length.Value : null;
        static double? Number(string? text)
            => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && value > 0 ? value : null;

        var width = Fixed(root.Width, root.WidthMode);
        var height = Fixed(root.Height, root.HeightMode);
        var viewportWidth = Number(root.GetValue("creator-viewport-width"));
        var viewportHeight = Number(root.GetValue("creator-viewport-height"));
        if ((width ?? viewportWidth) is not { } w || (height ?? viewportHeight) is not { } h)
            return (null, null);
        var size = new HmiSize(w, h);
        var source = (width, height) switch
        {
            (not null, not null) => "root size",
            (null, null) when size == NewUserControlViewport => "creator viewport (500x500, the designer's default for a new user control)",
            (null, null) => "creator viewport",
            _ => "root size and creator viewport",
        };
        return (size, source);
    }

    /// <summary>
    /// How each user control is sized where it is used: TcHmiUserControlHost elements of the given pages grouped by
    /// data-tchmi-target-user-control (compared without case and in either slash style). The tool layer passes the
    /// project's pages; the catalog itself does not read pages, so its cache does not depend on them.
    /// </summary>
    public static IReadOnlyDictionary<string, HmiUserControlUsage> UserControlUsage(IEnumerable<HmiMarkupDocument> pages)
    {
        var hosts = pages.SelectMany(p => p.Controls)
            .Where(c => string.Equals(c.Type, UserControlHostType, StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(c.GetValue("target-user-control")))
            .GroupBy(c => HmiPaths.ToUrl(c.GetValue("target-user-control")!.Trim()), StringComparer.OrdinalIgnoreCase);
        var result = new Dictionary<string, HmiUserControlUsage>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in hosts)
        {
            var common = group
                .Where(c => c.Width is { IsPixels: true, Value: > 0 } && c.Height is { IsPixels: true, Value: > 0 }
                            && IsValueMode(c.WidthMode) && IsValueMode(c.HeightMode))
                .GroupBy(c => new HmiSize(c.Width!.Value!.Value, c.Height!.Value!.Value))
                .OrderByDescending(g => g.Count()).FirstOrDefault();
            result[group.Key] = new HmiUserControlUsage(group.Key, group.Count(), common?.Key, common?.Count() ?? 0);
        }
        return result;

        static bool IsValueMode(string? mode) => mode is null || mode.Equals("Value", StringComparison.OrdinalIgnoreCase);
    }

    private static string? NullIfEmpty(string? text) => string.IsNullOrWhiteSpace(text) ? null : text;
}
