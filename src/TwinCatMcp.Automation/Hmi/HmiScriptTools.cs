using System.ComponentModel;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ModelContextProtocol.Server;
using TwinCatMcp.Hmi;
using TwinCatMcp.Hmi.Analysis;
using TwinCatMcp.Hmi.Authoring;
using TwinCatMcp.Hmi.Catalog;
using TwinCatMcp.Hmi.Project;
using TwinCatMcp.Hmi.Scripts;
using TwinCatMcp.Hmi.UserControls;
using TwinCatMcp.Safety;
using TwinCatMcp.Source;

namespace TwinCatMcp.Automation.Hmi;

/// <summary>
/// TwinCAT HMI user controls and scripts (Phase 4): user control parameters (set_hmi_usercontrol_parameters),
/// functions and code-behind (create_hmi_function) and the TypeScript compiler (compile_hmi_scripts). The write
/// tools work like the page authoring tools: in Ide mode the IDE registers new scripts, in Files mode
/// (ideMode:'files', HmiScriptTools.Files.cs) the registries are written as the IDE writes them; dependent JSON goes
/// through the page write protocol, nothing here answers an IDE dialog.
/// </summary>
[McpServerToolType]
public static partial class HmiScriptTools
{
    private static readonly JsonSerializerOptions Json = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private const string ProjectDescription =
        "HMI project: a .sln, .hmiproj or folder path, or the HMI project name. Omit to use the solution attached in XAE.";

    /// <summary>TcHmiCore.Html.Generator.ModuleFileType.JavascriptModule, the IncludeAs value of an ES module script.</summary>
    private const int ModuleFileTypeJavascriptModule = 1;

    /// <summary>Where create_hmi_function stages files before AddExistingItem_2 copies them into the project.</summary>
    internal static string StageRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TwinCatMcp", "hmi-stage");

    // --- set_hmi_usercontrol_parameters --------------------------------------------------------------------------

    [McpServerTool(Name = "set_hmi_usercontrol_parameters"), Description(
        "Adds, changes or removes the parameters of a TwinCAT HMI user control (its .usercontrol.json, UserControlConfig schema) as span edits, and " +
        "reports what that means for the user control and its hosts. upsert: [{name, type, defaultValue?, description?, displayName?, category?, " +
        "bindable?, visible?, required?, readOnly?, themeable?, heritable?, attributeName?}] (name is the property name used as %pp%name%/pp%; type " +
        "a short name such as String, Number, Boolean, INT, REAL or a tchmi ref; a new parameter's markup name is data-tchmi-<lower-case name> as " +
        "the designer writes it; an existing parameter keeps its other fields); remove: [names]. The result is validated against the " +
        "UserControlConfig.Schema.json of the project's Framework package (new schema errors refuse the change). Write protocol: expectedHash of " +
        "the .usercontrol.json (read_hmi_page format=source of it, or a previous write) is checked, the user control's designer tab is saved and " +
        "closed first and a designer save that changed the file is a Conflict. Reports %pp% references in the user control that no parameter " +
        "declares, and every host (TcHmiUserControlHost on any page) that passes a removed or unknown parameter or lacks a required one. " +
        "updateHosts=true also removes from those hosts, through the edit_hmi_page write protocol, the attributes of parameters removed now and " +
        "data-tchmi-* attributes that are neither a parameter nor a host attribute (unknown ones are only found when the packages are restored); " +
        "a missing required parameter is only reported (no value is invented). Every host edit is planned before the JSON is written, and any " +
        "host that cannot be updated refuses the whole call; if a host write still fails afterwards the result has HostsNotUpdated and a Reason " +
        "starting 'Partly applied'. Removing parameters breaks hosts and bindings that use them: always run with dryRun=true first, show the " +
        "diffs of the JSON and of each host to the user and apply only after the user agrees (also before changing pages they did not mention). Needs " +
        "Mode Ide, or ideMode='files' (Files mode, no IDE; also for scratch:<id> projects).")]
    public static async Task<string> SetHmiUserControlParameters(PlcProjectIndex index, XaeShellSession session, SafetyGate safety,
        [Description("The user control, e.g. 'Controls/Motor.usercontrol' (its .usercontrol.json is written).")] string path,
        [Description("Parameters to add or change: [{\"name\":\"Speed\",\"type\":\"Number\",\"defaultValue\":0,\"description\":\"…\"}]. Fields not given keep their value.")] JsonElement[]? upsert = null,
        [Description("Names of parameters to remove (property, display or attribute name).")] string[]? remove = null,
        [Description("true: also remove the attributes of removed and unknown parameters from every host page (page write protocol per page).")] bool updateHosts = false,
        [Description("Sha256 of the .usercontrol.json as last read. Recommended: without it the edit applies to whatever is on disk.")] string? expectedHash = null,
        [Description("'error' (default): refuse new schema errors (and, with updateHosts, new page validation errors); 'warn': write and report them.")] string validate = "error",
        [Description("Reopen designer tabs the write had to close (default true).")] bool reopen = true,
        [Description("true: show the diffs and the host report, change nothing.")] bool dryRun = false,
        [Description(HmiAuthoringTools.IdeModeDescription)] string? ideMode = null,
        [Description(ProjectDescription)] string? project = null,
        CancellationToken cancellationToken = default)
    {
        var strict = HmiAuthoringTools.Strictness(validate);
        var context = await HmiTools.ResolveAsync(index, session, project, cancellationToken);
        var result = new HmiScriptResult(context);
        var files = HmiAuthoringTools.FilesMode(context, ideMode);
        if (files.Refusal is { } filesRefusal)
            return result.Refuse(filesRefusal);
        var target = HmiAuthoringTools.Target(context);
        var coordinator = HmiAuthoringTools.Coordinator(session, safety, files.Use);
        if (coordinator.Refusal(target) is { } refusal)
            return result.Refuse(refusal);
        if ((upsert is null || upsert.Length == 0) && (remove is null || remove.Length == 0))
            return result.Refuse("Pass upsert (parameters to add or change) and/or remove (names).");

        var directory = context.Project.Directory;
        var url = HmiPaths.ToUrl(path.Trim());
        if (url.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            url = url[..^".json".Length];
        if (!url.EndsWith(".usercontrol", StringComparison.OrdinalIgnoreCase))
            url += ".usercontrol";
        var userControl = HmiPathPolicy.Resolve(directory, url);
        var config = HmiPathPolicy.Resolve(directory, url + ".json");
        if (HmiPathPolicy.WriteRefusal(config.Url, ideMode: true) is { } forbidden)
            return result.Refuse(forbidden);
        if (!File.Exists(userControl.FullPath))
            return result.Refuse($"No user control '{userControl.Url}' in {context.Project.Name}; create it with create_hmi_item kind=usercontrol.");
        if (!File.Exists(config.FullPath))
            return result.Refuse($"'{config.Url}' does not exist; a user control created by TE2000 always has one. Re-create the user control in XAE.");

        var workspace = HmiWorkspace.Load(context.Project.HmiprojPath);
        var isHostAttribute = HostAttributePredicate(workspace);
        var upserts = upsert ?? [];
        var removals = remove ?? [];
        HmiParameterEditResult plan;
        var current = HmiFileText.Read(config.FullPath);
        try { plan = HmiUserControlConfigEditor.Apply(current.Text, upserts, removals, isHostAttribute); }
        catch (Exception ex) when (ex is HmiEditException or ArgumentException) { return result.Refuse(ex.Message); }

        // Host and %pp% report on the planned parameters.
        var page = workspace.Pages.FirstOrDefault(p => p.Key.Equals(userControl.Url, StringComparison.OrdinalIgnoreCase)).Value;
        if (page is not null)
            foreach (var undeclared in HmiUserControlAnalysis.Undeclared(page, plan.After))
                result.Warnings.Add($"{userControl.Url} line {undeclared.Line}{(undeclared.ControlId is { } id ? $" ('{id}')" : "")} uses %pp%{undeclared.Name}%/pp%, which no parameter declares.");
        var removedAttributes = plan.Removed.Select(r => r.AttributeName).ToList();
        var hosts = HmiUserControlAnalysis.Hosts(workspace.Pages, userControl.Url, plan.After, isHostAttribute, removedAttributes);
        if (isHostAttribute is null && hosts.Count > 0)
            result.Warnings.Add("The catalog cannot describe TcHmiUserControlHost (packages not restored), so hosts were checked only for the parameters this call removes, not for other unknown attributes.");
        var hostOps = new Dictionary<string, List<JsonElement>>(StringComparer.OrdinalIgnoreCase);
        foreach (var host in hosts)
        {
            // Attributes updateHosts removes: those of parameters removed now, and data-tchmi-* attributes that are
            // neither a parameter nor a host attribute (a parameter removed earlier or misspelt; the runtime ignores them).
            var stale = host.Removed.Concat(host.Unknown).ToList();
            if (stale.Count > 0)
            {
                var attributes = stale.ToDictionary(a => a, _ => (object?)null);
                (hostOps.TryGetValue(host.PageUrl, out var list) ? list : hostOps[host.PageUrl] = []).Add(
                    JsonSerializer.SerializeToElement(new { op = "set", id = host.HostId, attributes }));
            }
            if (!updateHosts && host.Removed.Count > 0)
                result.Warnings.Add($"{host.PageUrl} '{host.HostId}' still passes removed parameter(s) {string.Join(", ", host.Removed)}; pass updateHosts=true to remove them.");
            foreach (var other in host.Unknown)
                result.Warnings.Add($"{host.PageUrl} '{host.HostId}' passes {other}, which is not a parameter of {userControl.Url}" +
                                    (updateHosts ? "; updateHosts removes it." : "; updateHosts=true removes it, or fix its name with edit_hmi_page."));
            foreach (var missing in host.MissingRequired)
                result.Warnings.Add($"{host.PageUrl} '{host.HostId}' does not set required parameter {missing}; set it with edit_hmi_page (set on the host): updateHosts does not invent values.");
            foreach (var retyped in plan.Retyped.Where(r => host.Passed.ContainsKey(r.AttributeName) && !HmiPageEditor.IsBinding(host.Passed[r.AttributeName])))
                result.Warnings.Add($"{host.PageUrl} '{host.HostId}' passes the literal '{host.Passed[retyped.AttributeName]}' to {retyped.Name}, whose type is now {retyped.Type}; check it fits.");
        }
        result.Hosts = hosts.Select(h => new
        {
            Page = h.PageUrl,
            Host = h.HostId,
            h.Line,
            Passes = h.Passed.Count > 0 ? h.Passed.Keys : null,
            Unknown = h.Unknown.Count > 0 ? h.Unknown : null,
            Removed = h.Removed.Count > 0 ? h.Removed : null,
            MissingRequired = h.MissingRequired.Count > 0 ? h.MissingRequired : null,
        }).ToList();

        HmiTransform Transform(string text)
        {
            var edited = HmiUserControlConfigEditor.Apply(text, upserts, removals, isHostAttribute);
            var warnings = new List<string>(edited.Warnings);
            // Problems are compared per parameter (by its name), not per array index, so removing one parameter does
            // not make an untouched parameter's old problem look new.
            var (before, after, added) = HmiFrameworkSchemas.Compare(text, edited.Text, workspace.Catalog.Packages, HmiFrameworkSchemas.UserControlConfig);
            if (after.SchemaPath is null)
                warnings.Add("The Framework package is not restored, so the file was not checked against UserControlConfig.Schema.json.");
            if (added.Count > 0)
            {
                var message = "The change breaks UserControlConfig.Schema.json: " + string.Join("; ", added.Take(8));
                if (strict)
                    throw new HmiEditException(message + ". Fix the parameters, or pass validate='warn'.");
                warnings.Add(message);
            }
            if (before.Errors.Count > 0)
                warnings.Add($"The file already had {before.Errors.Count} schema problem(s) before this change (left as they are): {string.Join("; ", before.Errors.Take(3))}.");
            warnings.Add("TE2000 refreshes the designer's typing of these parameters (tchmi.project.Schema.json) when the project is loaded again; the runtime reads the file at once.");
            return new HmiTransform(edited.Text, warnings, edited.Changes);
        }

        HmiTransform HostTransform(string pageUrl, string text, IReadOnlyList<JsonElement> ops)
        {
            // The pre-change workspace still declares the removed parameters, so removing their attributes is a known-attribute edit.
            var editor = new HmiPageEditor(HmiAuthoringTools.EditContext(workspace, pageUrl, strict));
            var edited = editor.Apply(text, ops);
            var warnings = edited.Warnings.ToList();
            warnings.AddRange(HmiAuthoringTools.ValidationDelta(workspace, pageUrl, text, edited.Text, strict));
            return new HmiTransform(edited.Text, warnings, edited.Changes);
        }

        var pageHashes = hostOps.Keys.ToDictionary(p => p, p => HmiFileText.Read(HmiPaths.FullPath(directory, p)).Sha256, StringComparer.OrdinalIgnoreCase);
        if (dryRun)
        {
            try
            {
                var write = await coordinator.WriteFileAsync(target, config, expectedHash, Transform, new HmiWriteOptions(DryRun: true), cancellationToken);
                result.Absorb(write);
                if (updateHosts)
                    foreach (var (pageUrl, ops) in hostOps)
                    {
                        var hostWrite = await coordinator.WriteFileAsync(target, HmiPathPolicy.Resolve(directory, pageUrl), pageHashes[pageUrl],
                            text => HostTransform(pageUrl, text, ops), new HmiWriteOptions(DryRun: true), cancellationToken);
                        result.AbsorbExtra(hostWrite);
                    }
            }
            catch (HmiEditException ex) { return result.Refuse(ex.Message); }
            result.DryRun = true;
            return result.Serialize();
        }

        // One lock for the JSON and every host page, so no other write slips in between them.
        using var gate = await HmiWriteCoordinator.LockAsync(directory, cancellationToken);
        var hostWrites = updateHosts ? hostOps : new Dictionary<string, List<JsonElement>>();
        if (hostWrites.Count > 0)
        {
            // Every host edit is planned on the page as it is now before the JSON is written: a host the edit or its
            // validation refuses, or one the write protocol would turn into a conflict, refuses the whole call.
            if (context.Mode == HmiTools.HmiMode.Ide && OperatingSystem.IsWindows())
            {
                var open = await session.ListOpenDocumentsAsync(cancellationToken);
                var dirty = hostWrites.Keys.Where(p => open.Any(d => !d.Saved && XaeShellSession.SameDocument(d.FullPath, HmiPaths.FullPath(directory, p)))).ToList();
                if (dirty.Count > 0)
                    return result.Refuse($"{string.Join(", ", dirty)} {(dirty.Count == 1 ? "is" : "are")} open in XAE with unsaved changes; updating the host there would " +
                                         "save the designer's version and stop half way. Ask the user to save or close it in XAE, then retry. Nothing was written.");
            }
            foreach (var (pageUrl, ops) in hostWrites)
            {
                try
                {
                    var check = await coordinator.WriteFileLockedAsync(target, HmiPathPolicy.Resolve(directory, pageUrl), pageHashes[pageUrl],
                        text => HostTransform(pageUrl, text, ops), new HmiWriteOptions(DryRun: true), cancellationToken);
                    if (check.Conflict || check.Reason is not null)
                        return result.Refuse($"Host page {pageUrl} cannot be updated: {check.Reason} Nothing was written.");
                }
                catch (Exception ex) when (ex is HmiEditException or InvalidOperationException or IOException or ArgumentException)
                {
                    return result.Refuse($"Host page {pageUrl} cannot be updated: {ex.Message} Nothing was written.");
                }
            }
        }

        var collector = files.Use ? HmiErrorCollector.None : await HmiErrorCollector.StartAsync(session, cancellationToken);
        HmiFileWriteResult jsonWrite;
        try { jsonWrite = await coordinator.WriteFileLockedAsync(target, config, expectedHash, Transform, new HmiWriteOptions(false, reopen), cancellationToken); }
        catch (HmiEditException ex) { return result.Refuse(ex.Message); }
        catch (HmiIdeBlockedException blocked) { return result.Block(blocked, mayHaveApplied: false); }
        result.Absorb(jsonWrite);
        if (jsonWrite.ReopenFailure is HmiIdeBlockedException reopenBlocked)
            result.Blocked = HmiAuthoringTools.Dialogs(reopenBlocked);

        if (jsonWrite.Applied && hostWrites.Count > 0)
        {
            var notUpdated = new List<string>();
            string? stop = null;
            foreach (var (pageUrl, ops) in hostWrites)
            {
                if (stop is not null)
                {
                    notUpdated.Add(pageUrl);
                    continue;
                }
                try
                {
                    var hostWrite = await coordinator.WriteFileLockedAsync(target, HmiPathPolicy.Resolve(directory, pageUrl), pageHashes[pageUrl],
                        text => HostTransform(pageUrl, text, ops), new HmiWriteOptions(false, reopen), cancellationToken);
                    result.AbsorbExtra(hostWrite);
                    if (!hostWrite.Applied)
                    {
                        notUpdated.Add(pageUrl);
                        result.Warnings.Add($"{pageUrl} was not updated: {hostWrite.Reason}");
                    }
                    if (hostWrite.ReopenFailure is HmiIdeBlockedException hostReopen)
                        result.Blocked = HmiAuthoringTools.Dialogs(hostReopen);
                }
                catch (Exception ex) when (ex is HmiEditException or InvalidOperationException or IOException or ArgumentException)
                {
                    notUpdated.Add(pageUrl);
                    if (ex is HmiIdeBlockedException blocked)
                    {
                        result.Blocked = HmiAuthoringTools.Dialogs(blocked);
                        stop = $"XAE showed a dialog while updating {pageUrl}";
                    }
                    result.Warnings.Add($"{pageUrl} was not updated: {ex.Message}");
                }
            }
            if (notUpdated.Count > 0)
            {
                // The user control's JSON is already written: say so at the top level, not only in a warning.
                result.HostsNotUpdated = notUpdated;
                result.Reason = $"Partly applied: {config.Url} is written, but host page(s) {string.Join(", ", notUpdated)} were not updated" +
                                (stop is not null ? $" ({stop}; the remaining hosts were not tried)" : "") +
                                ". Their hosts still pass attributes the user control no longer declares; remove them with edit_hmi_page " +
                                "(op set on the host, attribute: null) once the page can be written.";
            }
        }
        result.IdeErrors = await collector.DeltaAsync(cancellationToken);
        return result.Serialize();
    }

    // --- create_hmi_function ---------------------------------------------------------------------------------

    [McpServerTool(Name = "create_hmi_function"), Description(
        "Creates a TwinCAT HMI function (script plus .function.json, usable in %f% bindings and Function trigger actions) or a code-behind script, " +
        "in the style the project compiles: tsconfig module none gives a namespace script (module TcHmi { export module Functions { export module " +
        "<namespace> … } }, then TcHmi.Functions.registerFunctionEx; dependency type JavaScript), an ES20xx module gives TE2000's ES module " +
        "template (import { Functions } from 'Beckhoff.TwinCAT.HMI.Framework/index.esm.js'; dependency type EsModule). The .function.json is " +
        "generated from TE2000's item template and validated against the project's FunctionDescription.Schema.json before anything is written " +
        "(the framework silently drops an invalid one). The files are staged outside the project and added with the IDE's AddExistingItem_2, which " +
        "registers userFunctions/dependencyFiles in tchmiconfig.json and the tsconfig files list; tsconfig.json is never written by this tool. Then " +
        "the TypeScript is compiled (compile=true, outputs checked like compile_hmi_scripts) and the .js fetched from the project's own engineering " +
        "server; an ES module script also gets the item property IncludeAs=JavascriptModule. Refuses an existing target. Previews load scripts " +
        "through engineering.html, which the XAE designer rewrites only when it opens a page: refreshDesigner=true opens one (a .content page not " +
        "edited in the last 10 minutes) in the user's XAE designer and leaves it open; otherwise the result says to open a page. " +
        "The result says how to call the function: %f%TcHmi.Functions.<namespace>.<name>(…)%/f%. This adds items, folders and registry entries " +
        "to the user's project: run with dryRun=true first, show the plan to the user and apply only after the user agrees. Needs Mode Ide, or " +
        "ideMode='files' (Files mode, no IDE; also for scratch:<id> projects): the files are written and registered in the .hmiproj, " +
        "tchmiconfig.json (userFunctions, dependencyFiles) and the tsconfig files lists exactly as TE2000 registers them, then compiled.")]
    public static async Task<string> CreateHmiFunction(PlcProjectIndex index, XaeShellSession session, SafetyGate safety,
        [Description("Project-relative path without extension, e.g. 'Functions/FormatSpeed'. The file name is the function name.")] string path,
        [Description("The function body (without the enclosing braces), e.g. 'return value.toFixed(1) + \" m/min\";'. For codebehind: the code run once at onInitialized.")] string? body = null,
        [Description("function (default) or codebehind.")] string kind = "function",
        [Description("ts (default). js is shown by dryRun only: TE2000 does not register a staged JavaScript file, so it is refused when applying.")] string language = "ts",
        [Description("Arguments: [{\"name\":\"value\",\"type\":\"Number\",\"description\":\"…\"}] (type a short name such as Number, String, Boolean, INT or a tchmi ref).")] JsonElement[]? arguments = null,
        [Description("Return type (short name or tchmi ref), or omit for none.")] string? returnType = null,
        [Description("Namespace below TcHmi.Functions; defaults to the project name (TE2000's default), e.g. 'HMI' gives TcHmi.Functions.HMI.")] string? @namespace = null,
        [Description("Description shown in the designer's function list.")] string? description = null,
        [Description("Compile the TypeScript after adding it (default true).")] bool compile = true,
        [Description("true: open a page in the user's XAE designer (left open) so that it rewrites engineering.html and previews load the new script. Default false: the result says to open a page.")] bool refreshDesigner = false,
        [Description("true: show the generated files and the plan, change nothing.")] bool dryRun = false,
        [Description(HmiAuthoringTools.IdeModeDescription)] string? ideMode = null,
        [Description(ProjectDescription)] string? project = null,
        CancellationToken cancellationToken = default)
    {
        var context = await HmiTools.ResolveAsync(index, session, project, cancellationToken);
        var result = new HmiScriptResult(context);
        var files = HmiAuthoringTools.FilesMode(context, ideMode);
        if (files.Refusal is { } filesRefusal)
            return result.Refuse(filesRefusal);
        var target = HmiAuthoringTools.Target(context);
        var coordinator = HmiAuthoringTools.Coordinator(session, safety, files.Use);
        if (coordinator.Refusal(target) is { } refusal)
            return result.Refuse(refusal);
        var scriptKind = kind.Trim().ToLowerInvariant() switch
        {
            "function" => HmiScriptKind.Function,
            "codebehind" or "code-behind" or "code_behind" => HmiScriptKind.CodeBehind,
            _ => throw new ArgumentException("kind must be function or codebehind."),
        };
        var lang = language.Trim().ToLowerInvariant().TrimStart('.');
        if (lang is not ("ts" or "js"))
            return result.Refuse("language must be ts or js.");
        // Seen live (TE2000 14.19): AddExistingItem_2 copies a staged .js and its .function.json into the project but
        // returns no item and registers nothing, leaving unregistered files behind. Until that is understood, only
        // TypeScript is added this way.
        if (lang == "js" && !dryRun)
            return result.Refuse("language js is not supported when applying yet: TE2000's AddExistingItem_2 copies a JavaScript function into the project " +
                                 "without registering it (so Files mode has no IDE result to reproduce either). Use language ts (the compiled .js is what the runtime " +
                                 "loads), or add the JavaScript function in XAE.");

        var directory = context.Project.Directory;
        var stem = HmiPaths.ToUrl(path.Trim());
        foreach (var extension in new[] { ".function.json", ".ts", ".js" })
            if (stem.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
                stem = stem[..^extension.Length];
        var name = Path.GetFileName(stem);
        HmiProjectPath script, jsonFile, output;
        try
        {
            script = HmiPathPolicy.Resolve(directory, $"{stem}.{lang}");
            jsonFile = HmiPathPolicy.Resolve(directory, stem + ".function.json");
            output = HmiPathPolicy.Resolve(directory, stem + ".js");
        }
        catch (ArgumentException ex) { return result.Refuse(ex.Message); }
        var targets = new List<HmiProjectPath> { script };
        if (scriptKind == HmiScriptKind.Function)
            targets.Add(jsonFile);
        foreach (var t in targets.Append(output))
            if (HmiPathPolicy.WriteRefusal(t.Url, ideMode: true) is { } forbidden)
                return result.Refuse(forbidden);
        var existing = targets.Append(output).Concat([HmiPathPolicy.Resolve(directory, stem + ".d.ts")])
            .Where(t => File.Exists(t.FullPath) || Directory.Exists(t.FullPath)).Select(t => t.Url).Distinct().ToList();
        if (existing.Count > 0)
            return result.Refuse($"{string.Join(", ", existing)} already exist(s); create_hmi_function never overwrites (change a script with write_hmi_file, or choose another path).");

        var model = HmiProject.Load(context.Project.HmiprojPath);
        var packages = HmiPackages.Read(directory);
        var style = HmiScriptTemplates.StyleOf(model.Tsconfig?.Module);
        HmiGeneratedScript generated;
        string ns;
        List<HmiFunctionArgumentSpec> args;
        try
        {
            ns = HmiScriptTemplates.NormalizeNamespace(@namespace, context.Project.Name);
            args = (arguments ?? []).Select(ParseArgument).ToList();
            if (scriptKind == HmiScriptKind.CodeBehind && (args.Count > 0 || returnType is not null))
                return result.Refuse("Code-behind has no arguments or return value; use kind=function for a callable function.");
            var runtime = HmiFrameworkSchemas.RelativeRuntimePath(packages, Path.GetDirectoryName(script.FullPath)!);
            generated = HmiScriptTemplates.Generate(new HmiScriptSpec(scriptKind, name, lang, style, ns, args, returnType, body, description, runtime));
        }
        catch (ArgumentException ex) { return result.Refuse(ex.Message); }
        var fullName = $"{generated.FullNamespace}.{name}";
        var workspace = HmiWorkspace.Load(context.Project.HmiprojPath);
        if (scriptKind == HmiScriptKind.Function && workspace.Catalog.Functions.Find(fullName) is { } clash)
            return result.Refuse($"A function {fullName} already exists ({clash.Source}); choose another name or namespace.");

        if (generated.FunctionJson is { } functionJson)
        {
            var check = HmiFrameworkSchemas.Check(functionJson, packages, HmiFrameworkSchemas.FunctionDescription);
            if (check.SchemaPath is null)
                return result.Refuse("The project's Framework package is not restored, so the .function.json cannot be checked against FunctionDescription.Schema.json " +
                                     "(the framework silently drops an invalid one). Restore NuGet packages in XAE, then retry.");
            if (!check.IsValid)
                return result.Refuse($"The generated .function.json does not follow {check.SchemaPath}: {string.Join("; ", check.Errors.Concat([check.ParseError]).OfType<string>().Take(8))}. Nothing was written.");
            result.Notes.Add($"The .function.json was checked against {Path.GetRelativePath(directory, check.SchemaPath).Replace('\\', '/')}.");
        }
        if (lang == "ts" && style == HmiScriptStyle.Namespace && HmiScriptLint.ModuleSyntax(generated.Script) is { } statement)
            return result.Refuse($"The body uses module syntax ('{statement}'), but the project compiles with module none; such a script fails at load. Remove the import/export.");

        var includes = targets.Select(t => t.Include).ToList();
        IReadOnlyList<string> inTree;
        try { inTree = files.Use ? ListedInProject(context.Project.HmiprojPath, includes) : await session.FindHmiItemsAsync(directory, includes, cancellationToken); }
        catch (HmiIdeBlockedException blocked) { return result.Block(blocked, mayHaveApplied: false); }
        catch (FormatException ex) { return result.Refuse($"The .hmiproj cannot be edited in Files mode: {ex.Message}"); }
        if (inTree.Count > 0)
            return result.Refuse(files.Use
                ? $"The .hmiproj already lists {string.Join(", ", inTree)} (not on disk): remove that stale item first."
                : $"The XAE project tree already has {string.Join(", ", inTree)} (not on disk): remove that stale item in XAE first.");

        var by = files.Use ? "written by Files mode as the IDE writes it" : "added by the IDE";
        var registry = new
        {
            Tchmiconfig = scriptKind == HmiScriptKind.Function
                ? $"userFunctions and dependencyFiles get '{output.Url}' ({generated.DependencyType}), {by}"
                : $"dependencyFiles gets '{output.Url}' ({generated.DependencyType}), {(files.Use ? by : "if the IDE registers code-behind")}",
            Tsconfig = lang == "ts" ? $"files gets '{script.Url}', {by}" : null,
        };
        result.Notes.Add(scriptKind == HmiScriptKind.Function
            ? $"Call it as %f%{fullName}({string.Join(", ", args.Select(a => $"<{a.Name}>"))})%/f% in an attribute, or as a Function action in a trigger."
            : "Code-behind runs once when the HMI starts (onInitialized); check it with inspect_hmi_preview include=['console'].");
        result.Notes.Add(style == HmiScriptStyle.Namespace
            ? "Style: namespace script (tsconfig module none), dependency type JavaScript."
            : $"Style: ES module (tsconfig module {model.Tsconfig?.Module}), dependency type EsModule.");

        if (files.Use)
            return await CreateFunctionInFilesModeAsync(result, context, session, safety, model, packages, script, generated.FunctionJson is null ? null : jsonFile,
                output, generated, scriptKind, registry, compile, dryRun, cancellationToken);

        if (dryRun)
        {
            result.DryRun = true;
            result.Files.Add(new HmiFileChange(script.Url, "create", null, HmiFileText.ForNewFile(generated.Script).Sha256, HmiUnifiedDiff.Create("", generated.Script, script.Url)));
            if (generated.FunctionJson is { } json)
                result.Files.Add(new HmiFileChange(jsonFile.Url, "create", null, HmiFileText.ForNewFile(json).Sha256, HmiUnifiedDiff.Create("", json, jsonFile.Url)));
            if (lang == "ts")
                result.Files.Add(new HmiFileChange(output.Url, compile ? "compile (tsc)" : "not compiled (compile=false)", null, null, null));
            result.Registry = registry;
            result.Notes.Add("Dry run: nothing was created.");
            return result.Serialize();
        }

        var audit = safety.CheckAutomationOperation("HmiCreateItem", $"{context.Project.Name}/{script.Url}");
        if (!audit.IsAllowed)
            return result.Refuse(audit.Reason);

        using var gate = await HmiWriteCoordinator.LockAsync(directory, cancellationToken);
        var watched = HmiAuthoringTools.WatchedFiles(directory);
        var collector = await HmiErrorCollector.StartAsync(session, cancellationToken);
        var stage = Path.Combine(StageRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        var stagedScript = Path.Combine(stage, Path.GetFileName(script.FullPath));
        var stagedDependents = new List<string>();
        try
        {
            File.WriteAllBytes(stagedScript, new UTF8Encoding(false).GetBytes(generated.Script));
            if (generated.FunctionJson is { } json)
            {
                var stagedJson = Path.Combine(stage, Path.GetFileName(jsonFile.FullPath));
                File.WriteAllBytes(stagedJson, new UTF8Encoding(false).GetBytes(json));
                stagedDependents.Add(stagedJson);
            }

            HmiCreatedItem created;
            try
            {
                created = await session.AddExistingHmiItemAsync(directory, script.Include, stagedScript, stagedDependents,
                    targets.Skip(1).Select(t => t.Include).ToList(), cancellationToken);
            }
            catch (HmiIdeBlockedException blocked) { return result.Block(blocked, mayHaveApplied: true); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                result.MayHaveApplied = true;
                result.Reason = $"create_hmi_function failed after asking TE2000 to add '{script.Url}': {ex.Message} The item may be partly added; check list_hmi_items and validate_hmi_project before retrying.";
                result.IdeErrors = await collector.DeltaAsync(cancellationToken);
                return result.Serialize();
            }
            result.MayHaveApplied = true;
            if (created.FoldersAdded.Count > 0)
                result.Changes.Add($"added folder(s) {string.Join(", ", created.FoldersAdded)}");
            if (created.LastError is { } lastError)
                result.Warnings.Add("TE2000 reported: " + lastError);

            if (!await HmiAuthoringTools.WaitForAsync(() => targets.All(t => File.Exists(t.FullPath)), TimeSpan.FromSeconds(15), cancellationToken))
            {
                result.Reason = $"TE2000 accepted the add but {string.Join(", ", targets.Where(t => !File.Exists(t.FullPath)).Select(t => t.Url))} did not appear on disk within 15 s.";
                result.IdeErrors = await collector.DeltaAsync(cancellationToken);
                return result.Serialize();
            }
            foreach (var t in targets)
                result.Files.Add(new HmiFileChange(t.Url, "created", null, HmiFileText.Read(t.FullPath).Sha256, null));
            result.Changes.Add($"add {(scriptKind == HmiScriptKind.Function ? "function " + fullName : "code-behind")} as {string.Join(" + ", targets.Select(t => t.Url))}");

            if (style == HmiScriptStyle.EsModule)
            {
                // AddExistingItem_2 registers the .js as JavaScript (a classic script, which fails at its first
                // import); TE2000's own wizard marks module scripts IncludeAs=JavascriptModule, which makes the IDE
                // register them as EsModule.
                try
                {
                    var propertyAudit = safety.CheckAutomationOperation("HmiSetItemProperty", $"{context.Project.Name}/{script.Url}: IncludeAs=JavascriptModule");
                    if (!propertyAudit.IsAllowed)
                        throw new InvalidOperationException($"the safety gate refused it ({propertyAudit.Reason}).");
                    if (await session.SetHmiItemPropertyAsync(context.Project.HmiprojPath, script.Include, "IncludeAs", ModuleFileTypeJavascriptModule, cancellationToken) is { } problem)
                        result.Warnings.Add($"Could not mark {script.Url} as an ES module (IncludeAs=JavascriptModule): {problem} Set 'Include As' to JavascriptModule in the file's properties in XAE.");
                    else
                        result.Changes.Add($"IncludeAs=JavascriptModule on {script.Url}");
                }
                catch (HmiIdeBlockedException blocked) { return result.Block(blocked, mayHaveApplied: true); }
                catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException || ex.GetType().Name == "RuntimeBinderException")
                {
                    result.Warnings.Add($"Could not mark {script.Url} as an ES module ({ex.Message}); set 'Include As' to JavascriptModule in XAE.");
                }
            }

            try
            {
                if (!await session.SaveDteProjectAsync(context.Project.HmiprojPath, cancellationToken))
                    result.Warnings.Add("The HMI project was not found among the solution's projects to save; save the project in XAE.");
            }
            catch (HmiIdeBlockedException blocked) { return result.Block(blocked, mayHaveApplied: true); }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or ArgumentException or InvalidOperationException or NotSupportedException
                                       || ex.GetType().Name == "RuntimeBinderException")
            {
                result.Warnings.Add($"Saving the HMI project in XAE failed ({ex.Message}); the IDE writes the .hmiproj on its next save (save_project).");
            }

            // Registration, as the runtime will see it.
            string? dependencyType = null;
            (bool Hmiproj, bool Functions, bool Dependencies, bool Tsconfig) Registered()
            {
                var now = HmiProject.Load(context.Project.HmiprojPath);
                var listed = now.Items.Any(i => i.Url.Equals(script.Url, StringComparison.OrdinalIgnoreCase));
                bool Has(IEnumerable<string>? entries) => (entries ?? []).Any(e => HmiPaths.ToUrl(e).Equals(output.Url, StringComparison.OrdinalIgnoreCase));
                var tsconfig = lang != "ts" || (now.Tsconfig?.Files ?? []).Any(f => HmiPaths.ToUrl(f).Equals(script.Url, StringComparison.OrdinalIgnoreCase));
                dependencyType = now.Config?.DependencyFiles.FirstOrDefault(d => HmiPaths.ToUrl(d.Name).Equals(output.Url, StringComparison.OrdinalIgnoreCase))?.Type;
                return (listed, Has(now.Config?.UserFunctions), Has(now.Config?.DependencyFiles.Select(d => d.Name)), tsconfig);
            }
            var state = (Hmiproj: false, Functions: false, Dependencies: false, Tsconfig: false);
            await HmiAuthoringTools.WaitForAsync(() =>
            {
                state = Registered();
                return state.Hmiproj && state.Dependencies && (scriptKind != HmiScriptKind.Function || state.Functions)
                       && string.Equals(dependencyType, generated.DependencyType, StringComparison.Ordinal);
            }, TimeSpan.FromSeconds(20), cancellationToken);

            object? compiled = null;
            if (lang == "ts" && compile)
            {
                var run = await CompileCoreAsync(context, session, safety, model, packages, [script], noEmit: false, cancellationToken);
                compiled = run.Report;
                foreach (var change in run.Files)
                    result.Files.Add(change);
                if (run.Dialogs is { } compileBlocked)
                {
                    result.Blocked = HmiAuthoringTools.Dialogs(compileBlocked);
                    result.Warnings.Add("XAE showed a dialog after tsc wrote the outputs: " + compileBlocked.Message);
                }
                if (run.Problem is { } problem)
                    result.Warnings.Add("Not compiled: " + problem);
                else if (run.Errors > 0)
                    result.Warnings.Add($"tsc reported {run.Errors} error(s); nothing was emitted (noEmitOnError). Fix the script with write_hmi_file and run compile_hmi_scripts.");
            }
            else if (lang == "ts")
            {
                result.Notes.Add("Not compiled (compile=false): run compile_hmi_scripts before using the function; the server serves the .js.");
            }

            if (File.Exists(output.FullPath))
            {
                try
                {
                    if (await RefreshDesignerEntryAsync(context, session, safety, [output.Url], refreshDesigner, cancellationToken) is { } refreshed)
                        result.Notes.Add(refreshed);
                }
                catch (HmiIdeBlockedException blocked)
                {
                    result.Blocked = HmiAuthoringTools.Dialogs(blocked);
                    result.Warnings.Add("XAE showed a dialog while a page was opened to refresh engineering.html; the function itself is added.");
                }
            }
            var origin = HmiPreviewTools.Origin(context);
            var http = !File.Exists(output.FullPath) ? $"not checked ('{output.Url}' does not exist)"
                : origin is null ? "no engineering server listening on a loopback address"
                : await HmiAuthoringTools.HttpStatusAsync(origin, output.Url, cancellationToken);
            result.Registry = new
            {
                Hmiproj = state.Hmiproj ? "listed" : "MISSING (save the project in XAE)",
                UserFunctions = scriptKind == HmiScriptKind.Function ? (state.Functions ? $"lists {output.Url}" : $"MISSING {output.Url}") : null,
                DependencyFiles = state.Dependencies ? $"lists {output.Url} as {dependencyType}" : $"does not list {output.Url}",
                Tsconfig = lang == "ts" ? (state.Tsconfig ? $"files lists {script.Url}" : $"files does not list {script.Url}") : null,
                Http = http,
            };
            if (state.Dependencies && !string.Equals(dependencyType, generated.DependencyType, StringComparison.Ordinal))
                result.Warnings.Add($"tchmiconfig.json loads {output.Url} as {dependencyType}, but the script needs {generated.DependencyType}; the runtime fails to load it. Set 'Include As' of {script.Url} in XAE ({(generated.DependencyType == "EsModule" ? "JavascriptModule" : "the default")}).");
            if (!state.Hmiproj || !state.Dependencies || (scriptKind == HmiScriptKind.Function && !state.Functions))
                result.Warnings.Add(scriptKind == HmiScriptKind.Function
                    ? "The function is not fully registered yet; check it with list_hmi_items and validate_hmi_project."
                    : "TE2000 did not register the code-behind in dependencyFiles; the runtime does not load it until it is registered (add it in XAE).");
            result.Compile = compiled;
            foreach (var side in HmiAuthoringTools.SideEffects(directory, watched))
                result.Files.Add(side);
            result.Applied = true;
            result.MayHaveApplied = null;
            result.Sha256 = HmiFileText.Read(script.FullPath).Sha256;
            result.IdeErrors = await collector.DeltaAsync(cancellationToken);
            return result.Serialize();
        }
        finally
        {
            try { Directory.Delete(stage, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    // --- compile_hmi_scripts ---------------------------------------------------------------------------------

    [McpServerTool(Name = "compile_hmi_scripts"), Description(
        "Compiles a TwinCAT HMI project's TypeScript with the project's own compiler (node + Packages\\Microsoft.TypeScript.MSBuild.<v>\\tools\\tsc\\tsc.js " +
        "-p <HMI folder> --listEmittedFiles, as the IDE build does) without a full build, and returns structured diagnostics (file, line, column, " +
        "code, message), the files written and lints: module syntax in a module:none project, and function descriptions whose name, namespace or " +
        "dependency type do not fit their script (the framework then silently drops the function). files limits the run to some .ts files (with the " +
        "project's compiler options; tsc also compiles the files they import); noEmit=true only type-checks and writes nothing. Before an emit, " +
        "tsc itself lists the program (--listFilesOnly, --showConfig): the run is refused when an output (.js, .d.ts, .js.map next to each source) " +
        "would land outside the project or in a folder the MCP never writes (Server, bin, Packages, node_modules …), when the options redirect outputs " +
        "(outDir, declarationDir, outFile), while an output is open with unsaved changes in XAE, or while another XAE has the project open. Without " +
        "an XAE (Mode Files) it writes the same build outputs, but not while an IDE has the solution open or a live engineering server serves the folder (as Files mode). It opens nothing in XAE unless refreshDesigner=true. Compiling the whole project " +
        "rewrites every script's outputs: ask the user first, and prefer files=[...] or noEmit=true. The engineering server serves the new .js at " +
        "once; reload a preview to see it.")]
    public static async Task<string> CompileHmiScripts(PlcProjectIndex index, XaeShellSession session, SafetyGate safety,
        [Description("Optional .ts files to compile, e.g. ['Functions/FormatSpeed.ts']; all of the project's TypeScript when omitted.")] string[]? files = null,
        [Description("true: type-check only, write nothing.")] bool noEmit = false,
        [Description("true: when engineering.html does not load a newly registered script yet, open a page in the user's XAE designer (left open) so that it rewrites engineering.html. Default false: the result says to open a page.")] bool refreshDesigner = false,
        [Description(ProjectDescription)] string? project = null,
        CancellationToken cancellationToken = default)
    {
        var context = await HmiTools.ResolveAsync(index, session, project, cancellationToken);
        var result = new HmiScriptResult(context);
        var target = HmiAuthoringTools.Target(context);
        if (!noEmit && target.Mode is HmiWriteMode.IdeElsewhere or HmiWriteMode.IdeShared)
            return result.Refuse(HmiAuthoringTools.Coordinator(session, safety).Refusal(target) + " (noEmit=true only type-checks and is allowed.)");
        // Without an attached XAE, tsc writes like Files mode does: never while an IDE (its server crashed, restarting or
        // still loading) or a live engineering server holds the project, whose editor would raise a reload prompt.
        if (!noEmit && context.Mode == HmiTools.HmiMode.Files && HmiAuthoringTools.FilesMode(context, TwinCatMcp.Hmi.Files.HmiFilesModeGuard.Files).Refusal is { } held)
            return result.Refuse(held + " (noEmit=true only type-checks and is allowed.)");
        var directory = context.Project.Directory;
        var ideMode = context.Mode == HmiTools.HmiMode.Ide;
        var selected = new List<HmiProjectPath>();
        foreach (var file in files ?? [])
        {
            HmiProjectPath resolved;
            try { resolved = HmiPathPolicy.Resolve(directory, file); }
            catch (ArgumentException ex) { return result.Refuse(ex.Message); }
            if (!resolved.Url.EndsWith(".ts", StringComparison.OrdinalIgnoreCase) || resolved.Url.EndsWith(".d.ts", StringComparison.OrdinalIgnoreCase))
                return result.Refuse($"'{resolved.Url}' is not a TypeScript source (.ts).");
            if (!noEmit && HmiPathPolicy.WriteRefusal(resolved.Url, ideMode) is { } forbidden)
                return result.Refuse($"Compiling {resolved.Url} would write its outputs there: {forbidden}");
            if (!File.Exists(resolved.FullPath))
                return result.Refuse($"'{resolved.Url}' does not exist.");
            selected.Add(resolved);
        }
        var model = HmiProject.Load(context.Project.HmiprojPath);
        var packages = HmiPackages.Read(directory);
        using var gate = noEmit ? null : await HmiWriteCoordinator.LockAsync(directory, cancellationToken);
        CompileRun run;
        try { run = await CompileCoreAsync(context, session, safety, model, packages, selected.Count > 0 ? selected : null, noEmit, cancellationToken); }
        catch (HmiIdeBlockedException blocked) { return result.Block(blocked, mayHaveApplied: false); }
        if (run.Problem is { } problem && run.Report is null)
            return result.Refuse(problem);
        result.Compile = run.Report;
        result.Files.AddRange(run.Files);
        if (run.Problem is { } warning)
            result.Warnings.Add(warning);
        result.Applied = !noEmit && run.Files.Any(f => f.Action != "unchanged");
        result.DryRun = noEmit;
        if (run.Dialogs is { } dialogs)
        {
            result.Blocked = HmiAuthoringTools.Dialogs(dialogs);
            result.Warnings.Add("XAE showed a dialog after tsc wrote the outputs (e.g. a reload prompt for an open file); answer it in XAE: " + dialogs.Message);
        }
        else if (!noEmit && run.Errors == 0)
        {
            try
            {
                var scripts = run.Files.Select(f => f.Path).Where(p => p.EndsWith(".js", StringComparison.OrdinalIgnoreCase) && !Path.IsPathRooted(p)).ToList();
                if (await RefreshDesignerEntryAsync(context, session, safety, scripts, refreshDesigner, cancellationToken) is { } refreshed)
                    result.Notes.Add(refreshed);
            }
            catch (HmiIdeBlockedException blocked) { result.Blocked = HmiAuthoringTools.Dialogs(blocked); }
        }
        if (run.Errors > 0)
            result.Reason = $"tsc reported {run.Errors} error(s)" + (noEmit ? "." : "; with noEmitOnError nothing was written for the failing program.");
        return result.Serialize();
    }

    /// <param name="Dialogs">A modal dialog XAE showed after tsc wrote its outputs (never answered).</param>
    private sealed record CompileRun(object? Report, IReadOnlyList<HmiFileChange> Files, int Errors, string? Problem, HmiIdeBlockedException? Dialogs = null);

    /// <summary>
    /// Runs tsc for <paramref name="selected"/> (or the whole project) and lints the result; Problem without Report
    /// means it did not run. Before an emit, the program tsc will compile (imports included) is listed by tsc itself
    /// and every output it can write is checked against the never-written paths and the user's unsaved XAE tabs.
    /// </summary>
    private static async Task<CompileRun> CompileCoreAsync(HmiTools.HmiContext context, XaeShellSession session, SafetyGate safety, HmiProject model, HmiPackageSet packages,
        IReadOnlyList<HmiProjectPath>? selected, bool noEmit, CancellationToken ct)
    {
        var directory = context.Project.Directory;
        var ideMode = context.Mode == HmiTools.HmiMode.Ide;
        var tsconfig = Path.Combine(directory, "tsconfig.json");
        if (!File.Exists(tsconfig))
            return new CompileRun(null, [], 0, "The project has no tsconfig.json (TE2000 generates it from tsconfig.tpl.json when the project is opened and built in XAE).");
        var tools = HmiTscRunner.Locate(packages);
        if (tools.Problem is { } missing)
            return new CompileRun(null, [], 0, missing);

        var lintSources = selected?.Select(s => s.FullPath).ToList()
                          ?? CatalogFilesEnumerate(directory, "*.ts").Where(f => !f.EndsWith(".d.ts", StringComparison.OrdinalIgnoreCase)).ToList();
        string? temp = null;
        var config = directory;
        if (selected is not null)
        {
            temp = Path.Combine(StageRoot, "tsc-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(temp);
            config = Path.Combine(temp, "tsconfig.json");
            await File.WriteAllTextAsync(config, HmiTscRunner.SubsetConfig(tsconfig, lintSources), ct);
        }
        try
        {
            var warnings = new List<string>();
            IReadOnlyList<string> sources = lintSources;
            IReadOnlyList<string> outputs = [];
            if (!noEmit)
            {
                var program = await HmiTscRunner.PlanAsync(tools.Node!, tools.Tsc!, directory, config, TimeSpan.FromMinutes(2), ct);
                if (program.WriteRefusal(directory, ideMode) is { } refusal)
                    return new CompileRun(null, [], 0, refusal + " Nothing was compiled.");
                sources = program.Sources;
                outputs = program.Outputs;
                var extra = sources.Where(s => !lintSources.Any(l => string.Equals(l, s, StringComparison.OrdinalIgnoreCase))).ToList();
                if (selected is not null && extra.Count > 0)
                    warnings.Add($"tsc also compiles {string.Join(", ", extra.Take(10).Select(e => HmiTscRunner.ProjectUrl(e, directory) ?? e))} as well (imported by the selected file(s), or matched by an include of tsconfig.json); their outputs are checked and listed too.");
            }

            if (ideMode && OperatingSystem.IsWindows())
            {
                var open = await session.ListOpenDocumentsAsync(ct);
                var dirtyOutputs = open.Where(d => !d.Saved && outputs.Any(o => XaeShellSession.SameDocument(d.FullPath, o))).Select(d => Path.GetFileName(d.FullPath)).ToList();
                if (dirtyOutputs.Count > 0 && !noEmit)
                    return new CompileRun(null, [], 0, $"{string.Join(", ", dirtyOutputs)} is open in XAE with unsaved changes, which tsc would overwrite. Save or close it in XAE (ask the user), then retry.");
                foreach (var dirty in open.Where(d => !d.Saved && sources.Any(s => XaeShellSession.SameDocument(d.FullPath, s))))
                    warnings.Add($"{Path.GetFileName(dirty.FullPath)} has unsaved changes in XAE; tsc compiled the version on disk.");
            }

            if (!noEmit)
            {
                var urls = sources.Select(s => HmiTscRunner.ProjectUrl(s, directory) ?? s).ToList();
                var audit = safety.CheckAutomationOperation("HmiCompile", $"{context.Project.Name}: {string.Join(", ", urls.Take(20))}{(urls.Count > 20 ? $" (+{urls.Count - 20})" : "")}");
                if (!audit.IsAllowed)
                    return new CompileRun(null, [], 0, audit.Reason);
            }

            var before = outputs.Distinct(StringComparer.OrdinalIgnoreCase).ToDictionary(o => o, o => File.Exists(o) ? HmiFileText.Read(o).Sha256 : null, StringComparer.OrdinalIgnoreCase);
            var tsc = await HmiTscRunner.RunAsync(tools.Node!, tools.Tsc!, directory, config, noEmit, TimeSpan.FromMinutes(3), ct);

            var files = new List<HmiFileChange>();
            foreach (var emitted in tsc.Emitted)
            {
                var full = Path.IsPathRooted(emitted) ? emitted : HmiPaths.FullPath(directory, emitted);
                var after = File.Exists(full) ? HmiFileText.Read(full).Sha256 : null;
                if (!before.TryGetValue(full, out var old))
                    warnings.Add($"tsc wrote {emitted}, which its program listing did not predict.");
                files.Add(new HmiFileChange(emitted, old is null ? "compiled (new)" : old == after ? "unchanged" : "compiled", old, after, null));
            }

            // tsc runs outside the IDE: a file it rewrote that XAE has open can raise a modal reload prompt. Report it, never answer it.
            HmiIdeBlockedException? dialogs = null;
            if (ideMode && files.Count > 0 && OperatingSystem.IsWindows() && await session.GetXaeProcessIdAsync(ct) is int pid and > 0)
            {
                await Task.Delay(TimeSpan.FromSeconds(1.5), ct);
                if (HmiIdeGuard.FindModalDialogs(pid) is { Count: > 0 } found)
                    dialogs = new HmiIdeBlockedException(pid, found);
            }

            var lintUrls = lintSources.Select(s => HmiPaths.RelativeUrl(directory, s)).ToList();
            var lint = HmiScriptLint.Check(model, packages, lintUrls);
            var errors = tsc.Diagnostics.Count(d => d.Severity == "error");
            var report = new
            {
                tsc.ExitCode,
                TimedOut = tsc.TimedOut ? true : (bool?)null,
                Errors = errors,
                Diagnostics = tsc.Diagnostics.Take(100).Select(d => new { d.File, d.Line, d.Column, d.Severity, d.Code, d.Message }),
                MoreDiagnostics = tsc.Diagnostics.Count > 100 ? tsc.Diagnostics.Count - 100 : (int?)null,
                Emitted = tsc.Emitted.Count,
                Lint = lint.Count > 0 ? lint.Select(l => new { l.Code, Severity = l.Severity.ToString(), l.Path, l.Message }) : null,
                Sources = selected is null ? $"all {sources.Count} .ts file(s) of tsconfig.json" : string.Join(", ", lintUrls),
                ElapsedMs = (long)tsc.Elapsed.TotalMilliseconds,
                tsc.Node,
                Tsc = Path.GetRelativePath(directory, tsc.Tsc).Replace('\\', '/'),
                Output = tsc.OutputTail,
                Warnings = warnings.Count > 0 ? warnings : null,
            };
            return new CompileRun(report, files, errors, tsc.TimedOut ? "tsc did not finish within 3 minutes and was stopped." : null, dialogs);
        }
        finally
        {
            if (temp is not null)
                try { Directory.Delete(temp, recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static IEnumerable<string> CatalogFilesEnumerate(string directory, string pattern)
    {
        var stack = new Stack<string>();
        stack.Push(directory);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            IEnumerable<string> entries;
            try { entries = Directory.EnumerateFiles(current, pattern).ToList(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            foreach (var entry in entries)
                yield return entry;
            IEnumerable<string> children;
            try { children = Directory.EnumerateDirectories(current).ToList(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            foreach (var child in children)
                if (!HmiPaths.IsIgnoredDirectory(Path.GetFileName(child)) && (File.GetAttributes(child) & FileAttributes.ReparsePoint) == 0)
                    stack.Push(child);
        }
    }

    // --- designer entry page -------------------------------------------------------------------------------------

    /// <summary>Pages written this recently count as being worked on (created or edited in this session) and are never opened.</summary>
    private static readonly TimeSpan RecentlyEdited = TimeSpan.FromMinutes(10);

    /// <summary>
    /// The designer look loads scripts through static &lt;script src&gt; tags in engineering.html, which the XAE
    /// designer writes when it opens a page; a script registered later is not loaded by previews until then (a %f%
    /// binding stays empty with "Function … is not registered"). When <paramref name="scriptUrls"/> are registered
    /// dependency files but missing from engineering.html: without <paramref name="openPage"/> a note says so; with it,
    /// a .content page that is not open and was not written in the last 10 minutes is opened in the designer (audited
    /// as HmiOpenDocument) and left open, because closing a page while the designer still loads it raises TE2000's
    /// modal "The designer is still loading". A dialog seen while it loads is reported as HmiIdeBlockedException.
    /// Returns what happened, or null when nothing was needed.
    /// </summary>
    private static async Task<string?> RefreshDesignerEntryAsync(HmiTools.HmiContext context, XaeShellSession session, SafetyGate safety,
        IReadOnlyList<string> scriptUrls, bool openPage, CancellationToken ct)
    {
        if (context.Mode != HmiTools.HmiMode.Ide || scriptUrls.Count == 0 || !OperatingSystem.IsWindows())
            return null;
        var directory = context.Project.Directory;
        var entry = Path.Combine(directory, "engineering.html");
        if (!File.Exists(entry))
            return "engineering.html does not exist yet (it is written the first time a page is opened in the XAE designer); previews need it.";
        var registered = HmiProject.Load(context.Project.HmiprojPath).Config?.DependencyFiles.Select(d => HmiPaths.ToUrl(d.Name)).ToHashSet(StringComparer.OrdinalIgnoreCase) ?? [];
        var wanted = scriptUrls.Where(registered.Contains).ToList();
        bool Included()
        {
            var html = File.ReadAllText(entry);
            return wanted.All(u => html.Contains("/" + u + "\"", StringComparison.OrdinalIgnoreCase)
                                   || html.Contains("/" + Uri.EscapeDataString(u).Replace("%2F", "/", StringComparison.Ordinal) + "\"", StringComparison.OrdinalIgnoreCase));
        }
        if (wanted.Count == 0 || Included())
            return null;
        var waiting = $"engineering.html does not load {string.Join(", ", wanted)} yet, so previews (screenshot_hmi_page, inspect_hmi_preview) cannot call it " +
                      "until the XAE designer rewrites engineering.html, which it does when it opens a page.";
        if (!openPage)
            return waiting + " Ask the user to open any page in XAE, or call again with refreshDesigner=true (opens a page in the user's XAE designer and leaves it open).";

        var open = await session.ListOpenDocumentsAsync(ct);
        var workspace = HmiWorkspace.Load(context.Project.HmiprojPath);
        var now = DateTime.UtcNow;
        var page = workspace.Pages.Keys
            .Where(k => k.EndsWith(".content", StringComparison.OrdinalIgnoreCase))
            .OrderBy(k => workspace.Pages[k].Controls.Count)
            .Select(k => HmiPaths.FullPath(directory, k))
            .Where(full => File.Exists(full) && now - File.GetLastWriteTimeUtc(full) > RecentlyEdited)
            .FirstOrDefault(full => !open.Any(d => XaeShellSession.SameDocument(d.FullPath, full)));
        if (page is null)
            return waiting + " No .content page qualifies to be opened (every one is open or was edited in the last 10 minutes); ask the user to open a page in XAE.";
        var name = HmiPaths.RelativeUrl(directory, page);
        var audit = safety.CheckAutomationOperation("HmiOpenDocument", $"{context.Project.Name}/{name} (designer refresh of engineering.html)");
        if (!audit.IsAllowed)
            return waiting + $" Opening {name} was refused: {audit.Reason}";
        await session.OpenDocumentAsync(page, ct);

        // The designer keeps loading after OpenFile returns; watch for dialogs while engineering.html is rewritten and a little after.
        var pid = await session.GetXaeProcessIdAsync(ct) ?? 0;
        void ThrowOnDialog()
        {
            if (pid > 0 && HmiIdeGuard.FindModalDialogs(pid) is { Count: > 0 } dialogs)
                throw new HmiIdeBlockedException(pid, dialogs);
        }
        var refreshed = await HmiAuthoringTools.WaitForAsync(() => { ThrowOnDialog(); return Included(); }, TimeSpan.FromSeconds(20), ct);
        for (var i = 0; i < 8; i++)
        {
            await Task.Delay(TimeSpan.FromSeconds(0.5), ct);
            ThrowOnDialog();
        }
        return refreshed
            ? $"Opened {name} in the XAE designer (left open, as the user may be told) so that it wrote engineering.html with the new script; previews load scripts from there. " +
              "Give the designer a few seconds before editing that page."
            : $"Opened {name} in the XAE designer (left open), but engineering.html still does not load {string.Join(", ", wanted)}; the designer may still be loading. " +
              "Wait before editing that page; previews may not call the new script until the designer writes engineering.html.";
    }

    // --- building blocks ---------------------------------------------------------------------------------------

    /// <summary>The user control context of an edit (edit_hmi_page's add_usercontrol).</summary>
    internal static HmiUserControlPlacement Placement(HmiWorkspace workspace, string url)
    {
        var registered = workspace.Project.Config?.UserControls is { } list
            ? new HashSet<string>(list.Select(HmiPaths.ToUrl), StringComparer.OrdinalIgnoreCase)
            : null;
        var usage = new Lazy<IReadOnlyDictionary<string, HmiUserControlUsage>>(() => HmiControlCatalog.UserControlUsage(workspace.Pages.Values));
        var available = new Lazy<List<string>>(() => workspace.Catalog.ControlTypes.Where(t => t.IsUserControl).Select(t => t.FullName).ToList());
        return new HmiUserControlPlacement(url, registered, new LazyList(available), u => usage.Value.GetValueOrDefault(u));
    }

    /// <summary>A list built on first use (the catalog is only loaded when add_usercontrol needs it).</summary>
    private sealed class LazyList(Lazy<List<string>> items) : IReadOnlyList<string>
    {
        public string this[int index] => items.Value[index];
        public int Count => items.Value.Count;
        public IEnumerator<string> GetEnumerator() => items.Value.GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    /// <summary>True for an attribute TcHmiUserControlHost declares (left, width, visibility …); null when the catalog cannot tell.</summary>
    private static Func<string, bool>? HostAttributePredicate(HmiWorkspace workspace)
    {
        if (workspace.Catalog.RestoreNeeded || workspace.Catalog.Describe(HmiControlCatalog.UserControlHostType) is not { MissingBase: null } host)
            return null;
        static string Plain(string s) => s.Replace("-", "", StringComparison.Ordinal).ToLowerInvariant();
        var names = host.Attributes.Select(a => Plain(a.HtmlName)).ToHashSet(StringComparer.Ordinal);
        return attribute => names.Contains(Plain(attribute));
    }

    private static HmiFunctionArgumentSpec ParseArgument(JsonElement argument)
    {
        if (argument.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("each argument is an object {\"name\":\"value\",\"type\":\"Number\"}.");
        string? Str(string name) => argument.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        var name = Str("name") ?? throw new ArgumentException("an argument has no \"name\".");
        var type = Str("type") ?? throw new ArgumentException($"argument '{name}' has no \"type\" (Number, String, Boolean, … or a tchmi ref).");
        _ = HmiScriptTemplates.NormalizeType(type) ?? throw new ArgumentException($"argument '{name}' needs a type other than None.");
        return new HmiFunctionArgumentSpec(name, type, Str("description"));
    }

    /// <summary>The common shape of the HMI write tools (see HmiAuthoringTools), plus the compile report and the hosts of a user control.</summary>
    private sealed class HmiScriptResult(HmiTools.HmiContext context)
    {
        public bool Applied { get; set; }
        public bool DryRun { get; set; }
        public string Mode { get; } = context.Mode.ToString();
        public string Project { get; } = context.Project.Name;
        public string? Reason { get; set; }
        public object? Blocked { get; set; }
        public bool? Conflict { get; set; }
        public string? CurrentHash { get; set; }
        public bool? MayHaveApplied { get; set; }
        public string? Sha256 { get; set; }
        public List<HmiFileChange> Files { get; } = [];
        public object? Registry { get; set; }
        public IReadOnlyList<string>? IdeErrors { get; set; }
        public List<string> Changes { get; } = [];
        public List<string> Warnings { get; } = [.. context.Warnings];
        public List<string> Notes { get; } = [];
        public object? Compile { get; set; }
        public object? Hosts { get; set; }
        public List<string>? HostsNotUpdated { get; set; }

        public string Refuse(string? reason)
        {
            Applied = false;
            Reason = reason;
            return Serialize();
        }

        public string Block(HmiIdeBlockedException blocked, bool mayHaveApplied)
        {
            Applied = false;
            Blocked = HmiAuthoringTools.Dialogs(blocked);
            Reason = blocked.Message;
            MayHaveApplied = mayHaveApplied ? true : null;
            return Serialize();
        }

        /// <summary>The main file's write: its outcome is the result's.</summary>
        public void Absorb(HmiFileWriteResult write)
        {
            Applied = write.Applied;
            DryRun = write.DryRun;
            Reason = write.Reason;
            Conflict = write.Conflict ? true : null;
            CurrentHash = write.CurrentHash;
            if (write.File is { } file)
            {
                Files.Add(file);
                Sha256 = file.Sha256After;
            }
            Changes.AddRange(write.Changes);
            Warnings.AddRange(write.Warnings);
            Notes.AddRange(write.Notes);
        }

        /// <summary>A further file's write (a host page): listed, without changing the result's own outcome.</summary>
        public void AbsorbExtra(HmiFileWriteResult write)
        {
            if (write.File is { } file)
                Files.Add(file);
            if (write.Conflict)
                Warnings.Add($"Conflict: {write.Reason}");
            Changes.AddRange(write.Changes);
            Warnings.AddRange(write.Warnings);
            Notes.AddRange(write.Notes);
        }

        public string Serialize() => JsonSerializer.Serialize(new
        {
            Applied,
            DryRun = DryRun ? true : (bool?)null,
            Mode,
            Project,
            Reason,
            Blocked,
            Conflict,
            CurrentHash,
            MayHaveApplied,
            Sha256,
            Changes = Changes.Count > 0 ? Changes : null,
            Files = Files.Count > 0 ? Files : null,
            Registry,
            Compile,
            Hosts,
            HostsNotUpdated,
            IdeErrors,
            Warnings = Warnings.Count > 0 ? Warnings.Distinct().ToList() : null,
            Notes = Notes.Count > 0 ? Notes.Distinct().ToList() : null,
        }, Json);
    }
}
