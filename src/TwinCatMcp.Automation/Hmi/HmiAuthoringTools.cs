using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using TwinCatMcp.Hmi;
using TwinCatMcp.Hmi.Analysis;
using TwinCatMcp.Hmi.Authoring;
using TwinCatMcp.Hmi.Markup;
using TwinCatMcp.Hmi.Preview;
using TwinCatMcp.Hmi.Project;
using TwinCatMcp.Safety;
using TwinCatMcp.Source;

namespace TwinCatMcp.Automation.Hmi;

/// <summary>
/// TwinCAT HMI page authoring in Ide mode: create pages through TE2000's own item templates, edit them as span edits
/// through the page write protocol (<see cref="HmiWriteCoordinator"/>), write whole files, and change project
/// settings through the IDE. Every tool takes dryRun and returns what it did per file, with hashes and diffs.
/// Projects open in another XAE are refused (attach to it); projects open in no XAE are written only in Files mode
/// (ideMode:'files' or a scratch copy, HmiAuthoringTools.Files.cs). Nothing here answers or closes an IDE dialog.
/// </summary>
[McpServerToolType]
public static partial class HmiAuthoringTools
{
    private static readonly JsonSerializerOptions Json = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private const string ProjectDescription =
        "HMI project: a .sln, .hmiproj or folder path, or the HMI project name. Omit to use the solution attached in XAE.";

    private const string OpsDescription =
        "Operations, applied in order, all or nothing. Each is an object with \"op\":\n" +
        "- add: {op,type,id?,parent?,before?|after?,left?,top?,width?,height?,attributes?} places a control (type as in list_hmi_control_types; " +
        "parent defaults to the page root; before/after a sibling id; size defaults to the catalog's; id defaults to the project's id style).\n" +
        "- set: {op,id,attributes:{name:value|null}} sets or removes attributes (null removes).\n" +
        "- move: {op,id,left?,top?,right?,bottom?,parent?,before?|after?} moves within the parent or into another one.\n" +
        "- resize: {op,id,width?,height?}.\n" +
        "- remove: {op,id} removes the control and its children.\n" +
        "- rename: {op,id,newId} renames the id and its references on this page (%ctrl%, trigger events and targets).\n" +
        "- duplicate: {op,id,newId?,left?,top?,parent?,before?|after?} copies a control with fresh ids.\n" +
        "- set_trigger: {op,id,event,actions:[...]|null} sets one event's actions (event 'onPressed' means '<id>.onPressed'; " +
        "'%s%PLC1.MAIN.x%/s%' for a symbol change); null removes the event. Action format: describe_hmi_control_type filter='trigger'.\n" +
        "- replace_markup: {op,id,markup} replaces the control's whole element (escape hatch).\n" +
        "- add_usercontrol: {op,userControl,id?,parent?,before?|after?,left?,top?,width?,height?,parameters?:{name:value},attributes?} places a user control " +
        "(path as 'Controls/Motor.usercontrol') as a TcHmiUserControlHost; parameters by property name, type-checked against its .usercontrol.json " +
        "(unknown ones are refused with the closest names, required ones must be given, defaults are written as the designer does); size defaults to " +
        "the size its other instances use. Its parameters are listed by describe_hmi_control_type type='<path>'. Set a parameter later with set on the host id.\n" +
        "Attribute names may be property names (TextColor), kebab (text-color) or data-tchmi-text-color; they are checked against the " +
        "control's catalog description. Values: strings, numbers, true/false, or a JSON object/array for complex attributes (written as the " +
        "designer's script block). A binding string (%s%PLC1.MAIN.x%/s%, %ctrl%Id::Prop%/ctrl%, %f%…%/f%, %pp%P%/pp%) fits any bindable attribute. " +
        "Lengths take a number (px) or '50%' / '40px'.";

    // --- create_hmi_item -----------------------------------------------------------------------------------

    [McpServerTool(Name = "create_hmi_item"), Description(
        "Creates a TwinCAT HMI view, content or user control with TE2000's own template (AddView/AddContent/AddUserControl in the attached XAE), " +
        "so the IDE registers it in the .hmiproj and tchmiconfig.json, then applies width/height, copyFrom and ops through the page write protocol. " +
        "Never overwrites: it refuses when the file, its dependents or the project item already exist (adding over a file would raise XAE's modal " +
        "overwrite prompt). Verifies the file on disk, the .hmiproj item, the tchmiconfig entry and HTTP 200 from the project's engineering server, " +
        "and returns PreviewUrl and the new page's Sha256 for edit_hmi_page. Needs the project open in the attached XAE (Mode Ide), or ideMode='files' " +
        "(Files mode: no IDE; the template and the .hmiproj/tchmiconfig.json entries are written as TE2000 writes them). Run with " +
        "dryRun=true first: it checks everything and shows the planned markup (on an approximate template) without creating anything.")]
    public static async Task<string> CreateHmiItem(PlcProjectIndex index, XaeShellSession session, SafetyGate safety,
        [Description("view, content or usercontrol.")] string kind,
        [Description("Project-relative path WITHOUT extension, e.g. 'Pages/Motors' (content), 'Controls/Motor' (user control). Missing folders are created.")] string path,
        [Description("Design width in px: the page's creator viewport (and for a user control also its fixed root width).")] int? width = null,
        [Description("Design height in px, like width.")] int? height = null,
        [Description("Optional edit_hmi_page operations to apply to the new page (see edit_hmi_page ops).")] JsonElement[]? ops = null,
        [Description("Optional existing page whose controls are copied into the new page with fresh ids, e.g. 'Pages/Pumps.content'.")] string? copyFrom = null,
        [Description("'error' (default): refuse ops that add validation errors; 'warn': apply and report them.")] string validate = "error",
        [Description("true: check and show the plan, change nothing.")] bool dryRun = false,
        [Description(IdeModeDescription)] string? ideMode = null,
        [Description(ProjectDescription)] string? project = null,
        CancellationToken cancellationToken = default)
    {
        var (itemKind, extension) = kind.Trim().ToLowerInvariant() switch
        {
            "view" => (XaeShellSession.HmiNewItemKind.View, ".view"),
            "content" => (XaeShellSession.HmiNewItemKind.Content, ".content"),
            "usercontrol" or "user_control" or "user-control" => (XaeShellSession.HmiNewItemKind.UserControl, ".usercontrol"),
            _ => throw new ArgumentException("kind must be view, content or usercontrol."),
        };
        var strict = Strictness(validate);
        if (width is < 1 or > 16384 || height is < 1 or > 16384)
            throw new ArgumentException("width and height must be 1 to 16384 px.");
        var trimmed = HmiPaths.ToUrl(path.Trim());
        if (trimmed.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[..^extension.Length];
        if (Path.GetExtension(trimmed) is { Length: > 0 } other && HmiWorkspace.IsPage("x" + other))
            throw new ArgumentException($"'{path}' has the extension of another page kind; pass the path without extension for a {kind}.");

        var context = await HmiTools.ResolveAsync(index, session, project, cancellationToken);
        var result = new Result(context);
        var files = FilesMode(context, ideMode);
        if (files.Refusal is { } filesRefusal)
            return result.Refuse(filesRefusal);
        if (files.Use)
            return await CreateInFilesModeAsync(result, context, safety, itemKind, extension, trimmed, width, height, ops, copyFrom, strict, dryRun, cancellationToken);
        var target = Target(context);
        var coordinator = Coordinator(session, safety);
        if (coordinator.Refusal(target) is { } refusal)
            return result.Refuse(refusal);

        var directory = context.Project.Directory;
        var page = HmiPathPolicy.Resolve(directory, trimmed + extension);
        if (HmiPathPolicy.WriteRefusal(page.Url, ideMode: true) is { } forbidden)
            return result.Refuse(forbidden);
        var name = Path.GetFileName(trimmed);
        if (!System.Text.RegularExpressions.Regex.IsMatch(name, "^[A-Za-z_][A-Za-z0-9_\\-]*$"))
            return result.Refuse($"'{name}' is not a usable page name: the IDE uses it as the root control's id, so use letters, digits, '_' and '-', starting with a letter.");
        var dependents = itemKind == XaeShellSession.HmiNewItemKind.UserControl ? new[] { page.Url + ".json" } : [];
        var existing = new[] { page.Url }.Concat(dependents).Where(u => File.Exists(HmiPaths.FullPath(directory, u)) || Directory.Exists(HmiPaths.FullPath(directory, u))).ToList();
        if (existing.Count > 0)
            return result.Refuse($"{string.Join(", ", existing)} already exists; create_hmi_item never overwrites (edit the page with edit_hmi_page, or choose another path).");

        var workspace = HmiWorkspace.Load(context.Project.HmiprojPath);
        if (workspace.Pages.Keys.Any(k => string.Equals(Path.GetFileNameWithoutExtension(k), name, StringComparison.OrdinalIgnoreCase)
                                          && !k.EndsWith(".usercontrol", StringComparison.OrdinalIgnoreCase) && itemKind != XaeShellSession.HmiNewItemKind.UserControl))
            result.Warnings.Add($"Another page is also called '{name}'; the new page's root id '{name}' may collide with it.");
        string? sourceText = null;
        if (copyFrom is not null)
        {
            var source = workspace.FindPage(copyFrom) ?? throw new ArgumentException($"copyFrom: no page '{copyFrom}' in {workspace.Project.Name}.");
            sourceText = source.Text;
        }

        IReadOnlyList<string> inTree;
        try { inTree = await session.FindHmiItemsAsync(directory, [page.Include, .. dependents.Select(HmiPaths.ToInclude)], cancellationToken); }
        catch (HmiIdeBlockedException blocked) { return result.Block(blocked, mayHaveApplied: false); }
        if (inTree.Count > 0)
            return result.Refuse($"The XAE project tree already has {string.Join(", ", inTree)} (not on disk): remove that stale item in XAE first; adding over it would raise the overwrite prompt.");

        // Plan on an approximate template first, so bad ops are refused before anything is created.
        string Transform(string template, out List<string> warnings, out List<string> changes)
            => BuildNewPage(workspace, page.Url, itemKind, template, width, height, sourceText, copyFrom, ops, strict, out warnings, out changes);
        var approximate = ApproximateTemplate(itemKind, name);
        string planned;
        try { planned = Transform(approximate, out var w, out var c); result.Warnings.AddRange(w); result.Changes.AddRange(c); }
        catch (HmiEditException ex) { return result.Refuse(ex.Message); }

        if (dryRun)
        {
            result.DryRun = true;
            result.Files.Add(new HmiFileChange(page.Url, "create", null, null, HmiUnifiedDiff.Create("", planned, page.Url)));
            foreach (var dependent in dependents)
                result.Files.Add(new HmiFileChange(dependent, "create (by the IDE template)", null, null, null));
            result.Registry = new { Hmiproj = "Content item added by the IDE on project save", Tchmiconfig = RegistryKey(itemKind) + " entry added by the IDE" };
            result.Notes.Add("Dry run: nothing was created. The diff is built on an approximate template; the real run uses the IDE's template, so the root line may differ.");
            return result.Serialize();
        }

        var audit = safety.CheckAutomationOperation("HmiCreateItem", $"{context.Project.Name}/{page.Url}");
        if (!audit.IsAllowed)
            return result.Refuse(audit.Reason);

        using var gate = await HmiWriteCoordinator.LockAsync(directory, cancellationToken);
        var watched = WatchedFiles(directory);
        var collector = await HmiErrorCollector.StartAsync(session, cancellationToken);
        var registryKey = RegistryKey(itemKind);
        (bool Hmiproj, bool Config) Registered()
        {
            var model = HmiProject.Load(context.Project.HmiprojPath);
            var listed = model.Items.Any(i => string.Equals(i.Url, page.Url, StringComparison.OrdinalIgnoreCase));
            var list = itemKind switch
            {
                XaeShellSession.HmiNewItemKind.View => model.Config?.Views,
                XaeShellSession.HmiNewItemKind.Content => model.Config?.Content,
                _ => model.Config?.UserControls,
            } ?? [];
            return (listed, list.Any(u => string.Equals(HmiPaths.ToUrl(u), page.Url, StringComparison.OrdinalIgnoreCase)));
        }

        try
        {
            return await CreateAfterAddAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not HmiIdeBlockedException)
        {
            // The IDE add may have run: never report a bare error, which would make the agent retry into "already exists".
            result.Applied = false;
            result.MayHaveApplied = true;
            result.Reason = $"create_hmi_item failed after asking TE2000 to add '{page.Url}': {ex.Message} The item may be partly created; " +
                            "check it with list_hmi_items and validate_hmi_project before retrying.";
            try
            {
                if (!await session.SaveDteProjectAsync(context.Project.HmiprojPath, cancellationToken))
                    result.Warnings.Add("The HMI project was not found among the solution's projects to save; save the project in XAE.");
            }
            catch (Exception saveError) when (saveError is not OperationCanceledException)
            {
                result.Warnings.Add($"Saving the HMI project in XAE failed ({saveError.Message}); save it in XAE (save_project).");
            }
            try
            {
                var (hmiproj, config) = Registered();
                result.Registry = new
                {
                    File = File.Exists(page.FullPath) ? "on disk" : "not on disk",
                    Hmiproj = hmiproj ? "listed" : "not listed",
                    Tchmiconfig = config ? $"listed in {registryKey}" : $"not listed in {registryKey}",
                };
            }
            catch (Exception readError) when (readError is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
            {
                result.Warnings.Add($"The project files could not be read to check the item: {readError.Message}");
            }
            try { result.IdeErrors = await collector.DeltaAsync(cancellationToken); }
            catch (Exception collectError) when (collectError is not OperationCanceledException) { }
            return result.Serialize();
        }

        async Task<string> CreateAfterAddAsync()
        {
            HmiCreatedItem created;
            try
            {
                created = await session.CreateHmiItemAsync(directory, itemKind, HmiPaths.ToInclude(trimmed), extension, cancellationToken);
            }
            catch (HmiIdeBlockedException blocked)
            {
                return result.Block(blocked, mayHaveApplied: true);
            }
            result.MayHaveApplied = true;
            if (created.FoldersAdded.Count > 0)
                result.Changes.Add($"added folder(s) {string.Join(", ", created.FoldersAdded)}");
            if (created.LastError is { } lastError)
                result.Warnings.Add("TE2000 reported: " + lastError);

            if (!await WaitForAsync(() => File.Exists(page.FullPath), TimeSpan.FromSeconds(15), cancellationToken))
            {
                result.Reason = $"TE2000 accepted the add but '{page.Url}' did not appear on disk within 15 s.";
                result.IdeErrors = await collector.DeltaAsync(cancellationToken);
                return result.Serialize();
            }
            var template = HmiFileText.Read(page.FullPath);
            result.Files.Add(new HmiFileChange(page.Url, "created", null, template.Sha256, null));
            foreach (var dependent in dependents)
                if (File.Exists(HmiPaths.FullPath(directory, dependent)))
                    result.Files.Add(new HmiFileChange(dependent, "created", null, HmiFileText.Read(HmiPaths.FullPath(directory, dependent)).Sha256, null));

            // Size, copied controls and ops through the page protocol, on the IDE's real template.
            if (planned != approximate)
            {
                try
                {
                    var write = await coordinator.WriteFileLockedAsync(target, page, template.Sha256, text =>
                    {
                        var next = Transform(text, out var w, out var c);
                        return new HmiTransform(next, w, c);
                    }, new HmiWriteOptions(DryRun: false), cancellationToken);
                    if (write.Conflict)
                        result.Warnings.Add($"The new page changed before the ops were applied ({write.Reason}); apply them with edit_hmi_page.");
                    if (write.File is { Action: "modified" } changed)
                        result.Files[0] = changed with { Action = "created", Sha256Before = null };
                    result.Notes.AddRange(write.Notes);
                }
                catch (HmiEditException ex)
                {
                    result.Warnings.Add($"The page was created, but its markup was not applied: {ex.Message} Apply the ops with edit_hmi_page.");
                }
                catch (HmiIdeBlockedException blocked)
                {
                    return result.Block(blocked, mayHaveApplied: true);
                }
            }

            try
            {
                if (!await session.SaveDteProjectAsync(context.Project.HmiprojPath, cancellationToken))
                    result.Warnings.Add("The HMI project was not found among the solution's projects to save; save the project in XAE.");
            }
            catch (HmiIdeBlockedException blocked)
            {
                return result.Block(blocked, mayHaveApplied: true);
            }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or ArgumentException or InvalidOperationException or NotSupportedException
                                       || ex.GetType().Name == "RuntimeBinderException")
            {
                result.Warnings.Add($"Saving the HMI project in XAE failed ({ex.Message}); the IDE writes the .hmiproj on its next save (save_project).");
            }

            // Verify from disk, as the runtime will see it.
            var hmiprojOk = false;
            var configOk = false;
            await WaitForAsync(() =>
            {
                (hmiprojOk, configOk) = Registered();
                return hmiprojOk && configOk;
            }, TimeSpan.FromSeconds(20), cancellationToken);
            var origin = HmiPreviewTools.Origin(context);
            var http = origin is null ? "no engineering server listening on a loopback address" : await HttpStatusAsync(origin, page.Url, cancellationToken);
            result.Registry = new
            {
                Hmiproj = hmiprojOk ? "listed" : "MISSING (save the project in XAE)",
                Tchmiconfig = configOk ? $"listed in {registryKey}" : $"MISSING from {registryKey}",
                Http = http,
            };
            if (!hmiprojOk || !configOk)
                result.Warnings.Add("The item is not fully registered yet; check it with list_hmi_items and validate_hmi_project.");
            foreach (var side in SideEffects(directory, watched))
                result.Files.Add(side);
            result.Applied = true;
            result.MayHaveApplied = null;
            result.Sha256 = HmiFileText.Read(page.FullPath).Sha256;
            result.PreviewUrl = origin is null ? null : origin + "/engineering.html?TargetPartial=" + Uri.EscapeDataString(page.Url).Replace("%2F", "/", StringComparison.Ordinal);
            result.IdeErrors = await collector.DeltaAsync(cancellationToken);
            return result.Serialize();
        }
    }

    // --- edit_hmi_page -------------------------------------------------------------------------------------

    [McpServerTool(Name = "edit_hmi_page"), Description(
        "The main TwinCAT HMI design tool: applies a batch of operations to a view, content or user control, all or nothing, as span edits that " +
        "rewrite only the controls and attributes the operations name (the rest of the file stays byte for byte, in the designer's format). " +
        "Write protocol: the file must still have expectedHash (from read_hmi_page or the last edit); its designer tab in XAE is saved and closed, " +
        "and if that save changed the file the edit is refused with Conflict and CurrentHash (read the page again and redo the edit); the result " +
        "is validated against the control catalog (validate='error' refuses new errors), written atomically, read back, and the tab reopened. " +
        "Returns the diff and the new Sha256 for the next edit; dryRun=true returns the diff only. preview=true also renders the page " +
        "(as screenshot_hmi_page: PNG plus layout findings). Needs the project open in the attached XAE (Mode Ide), or ideMode='files' (Files " +
        "mode, no IDE; also for scratch:<id> projects).")]
    public static async Task<CallToolResult> EditHmiPage(PlcProjectIndex index, XaeShellSession session, SafetyGate safety, HmiPreviewBrowser browser,
        [Description("Page path, e.g. 'Pages/Motors.content', 'Desktop.view', 'Controls/Motor.usercontrol'.")] string path,
        [Description(OpsDescription)] JsonElement[] ops,
        [Description("Sha256 of the page as last read (read_hmi_page or the previous edit). Strongly recommended: without it the edit applies to whatever is on disk.")] string? expectedHash = null,
        [Description("'error' (default): refuse when the edit adds validation errors (unknown attribute, wrong value type, duplicate id …); 'warn': apply and report them.")] string validate = "error",
        [Description("Render the page after the edit and return the image and layout findings.")] bool preview = false,
        [Description("Reopen the page's designer tab in XAE when the edit had to close it (default true).")] bool reopen = true,
        [Description("true: return the diff, change nothing.")] bool dryRun = false,
        [Description(IdeModeDescription)] string? ideMode = null,
        [Description(ProjectDescription)] string? project = null,
        CancellationToken cancellationToken = default)
    {
        var strict = Strictness(validate);
        var context = await HmiTools.ResolveAsync(index, session, project, cancellationToken);
        var result = new Result(context);
        var files = FilesMode(context, ideMode);
        if (files.Refusal is { } filesRefusal)
            return Text(result.Refuse(filesRefusal));
        var target = Target(context);
        var coordinator = Coordinator(session, safety, files.Use);
        if (coordinator.Refusal(target) is { } refusal)
            return Text(result.Refuse(refusal));
        if (ops is null || ops.Length == 0)
            return Text(result.Refuse("ops is empty: pass at least one operation."));

        var page = HmiPathPolicy.Resolve(context.Project.Directory, path);
        if (page.Class != HmiFileClass.Page)
            return Text(result.Refuse($"'{page.Url}' is not a page (.view, .content or .usercontrol); use write_hmi_file for other files."));
        if (!File.Exists(page.FullPath))
            return Text(result.Refuse($"No page '{page.Url}' in {context.Project.Name}; create it with create_hmi_item."));
        var workspace = HmiWorkspace.Load(context.Project.HmiprojPath);

        var collector = dryRun || files.Use ? null : await HmiErrorCollector.StartAsync(session, cancellationToken);
        HmiFileWriteResult write;
        try
        {
            write = await coordinator.WriteFileAsync(target, page, expectedHash, text =>
            {
                var editor = new HmiPageEditor(EditContext(workspace, page.Url, strict));
                var edited = editor.Apply(text, ops);
                var warnings = edited.Warnings.ToList();
                warnings.AddRange(ValidationDelta(workspace, page.Url, text, edited.Text, strict));
                return new HmiTransform(edited.Text, warnings, edited.Changes);
            }, new HmiWriteOptions(dryRun, reopen), cancellationToken);
        }
        catch (HmiEditException ex) { return Text(result.Refuse(ex.Message)); }
        catch (HmiIdeBlockedException blocked) { return Text(result.Block(blocked, mayHaveApplied: false)); }

        result.Absorb(write);
        if (write.ReopenFailure is HmiIdeBlockedException reopenBlocked)
            result.Blocked = Dialogs(reopenBlocked);
        if (collector is not null)
            result.IdeErrors = await collector.DeltaAsync(cancellationToken);
        if (!preview || !write.Applied)
        {
            if (preview && !write.Applied)
                result.Notes.Add("No preview: nothing was written.");
            return Text(result.Serialize());
        }
        return await WithPreviewAsync(result, index, session, safety, browser, page.Url, project, cancellationToken);
    }

    // --- write_hmi_file ------------------------------------------------------------------------------------

    [McpServerTool(Name = "write_hmi_file"), Description(
        "Whole-text escape hatch for one existing TwinCAT HMI file: a page (.view/.content/.usercontrol, parse-checked and validated), a script " +
        "(.ts/.js), a stylesheet, theme or localization file, or a dependent .usercontrol.json/.function.json (JSON-checked). expectedHash is " +
        "required (from read_hmi_page or a previous write); the same write protocol as edit_hmi_page runs (designer tab saved and closed, conflict " +
        "when that changed the file, atomic write keeping encoding and line endings, tab reopened). Refuses server configuration, packages, build " +
        "output and the files the IDE owns (tchmiconfig.json, tsconfig*.json, the .hmiproj, schemas). Prefer edit_hmi_page for pages: it rewrites " +
        "only what changes. TypeScript is not compiled here.")]
    public static async Task<string> WriteHmiFile(PlcProjectIndex index, XaeShellSession session, SafetyGate safety,
        [Description("Project-relative path of an existing file, e.g. 'Pages/Motors.content' or 'Themes/Base/Style.css'.")] string path,
        [Description("The complete new text of the file. Line endings are converted to the file's own style (kept as sent when the file mixes CRLF and LF).")] string content,
        [Description("Sha256 of the current file (required).")] string expectedHash,
        [Description("'error' (default) or 'warn', for pages: whether new validation errors refuse the write.")] string validate = "error",
        [Description("Reopen the file's tab in XAE when the write had to close it (default true).")] bool reopen = true,
        [Description("true: return the diff, change nothing.")] bool dryRun = false,
        [Description(IdeModeDescription)] string? ideMode = null,
        [Description(ProjectDescription)] string? project = null,
        CancellationToken cancellationToken = default)
    {
        var strict = Strictness(validate);
        var context = await HmiTools.ResolveAsync(index, session, project, cancellationToken);
        var result = new Result(context);
        var files = FilesMode(context, ideMode);
        if (files.Refusal is { } filesRefusal)
            return result.Refuse(filesRefusal);
        var target = Target(context);
        var coordinator = Coordinator(session, safety, files.Use);
        if (coordinator.Refusal(target) is { } refusal)
            return result.Refuse(refusal);
        if (string.IsNullOrWhiteSpace(expectedHash))
            return result.Refuse("expectedHash is required: read the file first (read_hmi_page format=source, for pages and the other files this tool writes) and pass its Sha256.");
        var file = HmiPathPolicy.Resolve(context.Project.Directory, path);
        if (HmiPathPolicy.WriteRefusal(file.Url, ideMode: true) is { } forbidden)
            return result.Refuse(forbidden);
        if (file.Class == HmiFileClass.Other)
            return result.Refuse($"'{file.Url}' is not a file write_hmi_file writes: pages, .ts/.js scripts, .css/.theme/.localization and .usercontrol.json/.function.json only.");
        if (!File.Exists(file.FullPath))
            return result.Refuse($"'{file.Url}' does not exist; write_hmi_file only replaces existing files (create_hmi_item makes new pages).");
        var workspace = file.Class == HmiFileClass.Page ? HmiWorkspace.Load(context.Project.HmiprojPath) : null;

        var collector = dryRun || files.Use ? null : await HmiErrorCollector.StartAsync(session, cancellationToken);
        HmiFileWriteResult write;
        try
        {
            write = await coordinator.WriteFileAsync(target, file, expectedHash, text =>
            {
                var warnings = new List<string>();
                string next;
                if (HmiFileText.HasMixedNewLines(text))
                {
                    // A file with both CRLF and LF has no one style to convert to: the content is written as sent.
                    next = content;
                }
                else
                {
                    var newLine = HmiFileText.NewLineOf(text);
                    next = HmiFileText.NormalizeNewLines(content, newLine);
                    if (next != content)
                        warnings.Add($"Line endings were converted to the file's own ({(newLine == "\r\n" ? "CRLF" : "LF")}).");
                }
                switch (file.Class)
                {
                    case HmiFileClass.Page:
                        CheckPage(text, next);
                        warnings.AddRange(ValidationDelta(workspace!, file.Url, text, next, strict));
                        break;
                    case HmiFileClass.DependentJson:
                        try { using var _ = JsonDocument.Parse(next, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }); }
                        catch (JsonException ex) { throw new HmiEditException($"'{file.Url}' is not valid JSON: {ex.Message}"); }
                        warnings.Add("The IDE refreshes tchmi.project.Schema.json from this file only when the project is loaded again.");
                        break;
                    case HmiFileClass.Script when file.Url.EndsWith(".ts", StringComparison.OrdinalIgnoreCase):
                        warnings.Add("TypeScript is not compiled by this tool; build the project in XAE before the change shows in a preview.");
                        break;
                }
                return new HmiTransform(next, warnings, [$"write {file.Url}"]);
            }, new HmiWriteOptions(dryRun, reopen), cancellationToken);
        }
        catch (HmiEditException ex) { return result.Refuse(ex.Message); }
        catch (HmiIdeBlockedException blocked) { return result.Block(blocked, mayHaveApplied: false); }

        result.Absorb(write);
        if (write.ReopenFailure is HmiIdeBlockedException reopenBlocked)
            result.Blocked = Dialogs(reopenBlocked);
        if (collector is not null)
            result.IdeErrors = await collector.DeltaAsync(cancellationToken);
        return result.Serialize();
    }

    // --- set_hmi_project_config ----------------------------------------------------------------------------

    [McpServerTool(Name = "set_hmi_project_config"), Description(
        "Changes TwinCAT HMI project settings through the attached XAE (ITcHmiProject ChangeStartupView, ChangeTheme, ChangeLocale, " +
        "ChangeLoginPage), never by writing tchmiconfig.json, then reads tchmiconfig.json back from disk to verify. Each target must exist: " +
        "startupView a registered .view, theme a theme of the project, locale a configured language, loginPage a file of the project. " +
        "Only the fields passed change. dryRun=true shows the current and requested values. With ideMode='files' (no IDE) startupView, theme and " +
        "loginPage are written into tchmiconfig.json in place, as the IDE writes them; locale is refused there.")]
    public static async Task<string> SetHmiProjectConfig(PlcProjectIndex index, XaeShellSession session, SafetyGate safety,
        [Description("Startup view, e.g. 'Desktop.view'.")] string? startupView = null,
        [Description("Active theme name, e.g. 'Base' or 'Base-Dark'.")] string? theme = null,
        [Description("Locale (language key of the project), e.g. 'en' or 'de'.")] string? locale = null,
        [Description("Login page file, e.g. 'Login.html'.")] string? loginPage = null,
        [Description("true: show the change, apply nothing.")] bool dryRun = false,
        [Description(IdeModeDescription)] string? ideMode = null,
        [Description(ProjectDescription)] string? project = null,
        CancellationToken cancellationToken = default)
    {
        var context = await HmiTools.ResolveAsync(index, session, project, cancellationToken);
        var result = new Result(context);
        var files = FilesMode(context, ideMode);
        if (files.Refusal is { } filesRefusal)
            return result.Refuse(filesRefusal);
        var target = Target(context);
        if (Coordinator(session, safety, files.Use).Refusal(target) is { } refusal)
            return result.Refuse(refusal);
        if (startupView is null && theme is null && locale is null && loginPage is null)
            return result.Refuse("Pass at least one of startupView, theme, locale, loginPage.");

        var model = HmiProject.Load(context.Project.HmiprojPath);
        var config = model.Config ?? throw new InvalidOperationException("Properties/tchmiconfig.json cannot be read; open the project in XAE once.");
        var problems = new List<string>();
        if (startupView is not null)
        {
            startupView = HmiPaths.ToUrl(startupView.Trim());
            if (!startupView.EndsWith(".view", StringComparison.OrdinalIgnoreCase))
                problems.Add($"startupView '{startupView}' is not a .view.");
            else if (!config.Views.Any(v => HmiPaths.ToUrl(v).Equals(startupView, StringComparison.OrdinalIgnoreCase)))
                problems.Add($"startupView '{startupView}' is not a registered view (views: {string.Join(", ", config.Views)}).");
            else
                startupView = config.Views.Select(HmiPaths.ToUrl).First(v => v.Equals(startupView, StringComparison.OrdinalIgnoreCase));
        }
        if (theme is not null && !config.Themes.Any(t => t.Name.Equals(theme, StringComparison.Ordinal)))
            problems.Add($"theme '{theme}' is not a theme of the project (themes: {string.Join(", ", config.Themes.Select(t => t.Name))}).");
        if (locale is not null && config.Languages.Count > 0 && !config.Languages.ContainsKey(locale))
            problems.Add($"locale '{locale}' is not a configured language (languages: {string.Join(", ", config.Languages.Keys)}).");
        if (loginPage is not null)
        {
            var login = HmiPathPolicy.Resolve(context.Project.Directory, loginPage);
            if (!File.Exists(login.FullPath))
                problems.Add($"loginPage '{login.Url}' does not exist in the project.");
            loginPage = login.Url;
        }
        if (problems.Count > 0)
            return result.Refuse(string.Join(" ", problems));

        var before = ReadConfigKeys(context.Project.Directory);
        var requested = new Dictionary<string, string?>
        {
            ["startupView"] = startupView,
            ["activeTheme"] = theme,
            ["locale"] = locale,
            ["loginPage"] = loginPage,
        }.Where(p => p.Value is not null).ToDictionary(p => p.Key, p => p.Value);
        result.Changes.AddRange(requested.Select(p => $"{p.Key}: {before.GetValueOrDefault(p.Key) ?? "(unset)"} -> {p.Value}"));
        if (files.Use)
            return await SetConfigInFilesModeAsync(result, context, safety, requested, dryRun, cancellationToken);
        if (dryRun)
        {
            result.DryRun = true;
            result.Notes.Add("Dry run: nothing was changed.");
            return result.Serialize();
        }

        var audit = safety.CheckAutomationOperation("HmiConfig", $"{context.Project.Name}: {string.Join(", ", requested.Select(p => $"{p.Key}={p.Value}"))}");
        if (!audit.IsAllowed)
            return result.Refuse(audit.Reason);
        var configPath = Path.Combine(context.Project.Directory, "Properties", "tchmiconfig.json");
        var hashBefore = File.Exists(configPath) ? HmiFileText.Read(configPath).Sha256 : null;
        var collector = await HmiErrorCollector.StartAsync(session, cancellationToken);
        HmiConfigValues ide;
        using (await HmiWriteCoordinator.LockAsync(context.Project.Directory, cancellationToken))
        {
            try { ide = await session.SetHmiConfigAsync(context.Project.Directory, new HmiConfigChange(startupView, theme, locale, loginPage), cancellationToken); }
            catch (HmiIdeBlockedException blocked) { return result.Block(blocked, mayHaveApplied: true); }
        }

        Dictionary<string, string?> after = before;
        var verified = await WaitForAsync(() =>
        {
            after = ReadConfigKeys(context.Project.Directory);
            return requested.All(p => string.Equals(after.GetValueOrDefault(p.Key), p.Value, StringComparison.OrdinalIgnoreCase));
        }, TimeSpan.FromSeconds(15), cancellationToken);
        result.Applied = true;
        result.Registry = new
        {
            Tchmiconfig = requested.ToDictionary(p => p.Key, p => after.GetValueOrDefault(p.Key)),
            Ide = ide,
            Verified = verified,
        };
        if (!verified)
            result.Warnings.Add("tchmiconfig.json on disk does not show every requested value yet; the IDE may write it on the next save (save_project).");
        var hashAfter = File.Exists(configPath) ? HmiFileText.Read(configPath).Sha256 : null;
        if (hashAfter != hashBefore)
            result.Files.Add(new HmiFileChange("Properties/tchmiconfig.json", "ide-updated", hashBefore, hashAfter, null));
        result.IdeErrors = await collector.DeltaAsync(cancellationToken);
        return result.Serialize();
    }

    // --- building blocks -----------------------------------------------------------------------------------

    internal static HmiWriteTarget Target(HmiTools.HmiContext context) => new(
        context.Project.Name, context.Project.Directory,
        context.Mode switch
        {
            HmiTools.HmiMode.Ide when context.SharedWithXaeProcessIds is { Count: > 0 } => HmiWriteMode.IdeShared,
            HmiTools.HmiMode.Ide => HmiWriteMode.Ide,
            HmiTools.HmiMode.IdeElsewhere => HmiWriteMode.IdeElsewhere,
            _ => HmiWriteMode.Files,
        },
        context.SharedWithXaeProcessIds is { Count: > 0 } shared ? shared[0] : context.Server?.ParentProcessId);

    /// <summary>Ide mode writes through the attached XAE; Files mode (only when <paramref name="files"/>) has no tabs.</summary>
    internal static HmiWriteCoordinator Coordinator(XaeShellSession session, SafetyGate safety, bool files = false)
        => new(files
                ? new Dictionary<HmiWriteMode, IHmiEditorHost> { [HmiWriteMode.Files] = TwinCatMcp.Hmi.Files.HmiFilesEditorHost.Instance }
                : new Dictionary<HmiWriteMode, IHmiEditorHost> { [HmiWriteMode.Ide] = new HmiIdeEditorHost(session) },
            (operation, subject) =>
            {
                if (operation == "EditSource")
                    safety.CheckSourceEdit(subject);
                else
                    safety.CheckAutomationOperation(operation, subject);
            });

    internal static bool Strictness(string validate) => validate.Trim().ToLowerInvariant() switch
    {
        "error" => true,
        "warn" => false,
        _ => throw new ArgumentException("validate must be 'error' or 'warn'."),
    };

    internal static HmiPageEditContext EditContext(HmiWorkspace workspace, string url, bool strict)
    {
        var catalog = workspace.Catalog;
        var isUserControl = url.EndsWith(".usercontrol", StringComparison.OrdinalIgnoreCase);
        var others = workspace.Pages.Where(p => !p.Key.Equals(url, StringComparison.OrdinalIgnoreCase)).ToList();
        // Views and contents share one id space; a user control's ids are its own.
        var otherIds = isUserControl
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(others.Where(p => !p.Key.EndsWith(".usercontrol", StringComparison.OrdinalIgnoreCase))
                .SelectMany(p => p.Value.Nodes.Select(n => n.Id).OfType<string>()), StringComparer.OrdinalIgnoreCase);
        return new HmiPageEditContext
        {
            Describe = type => catalog.Describe(type),
            EnumValues = typeRef => catalog.ResolveType(typeRef).EnumValues,
            OtherIds = otherIds,
            OtherPages = others.ToDictionary(p => p.Key, p => p.Value.Text, StringComparer.OrdinalIgnoreCase),
            IdStyle = HmiConventions.IdStyle(HmiConventions.Digest(workspace)),
            StrictAttributes = strict,
            CatalogUnavailable = catalog.RestoreNeeded || HmiPageValidator.IsLegacy(workspace),
            UserControls = HmiScriptTools.Placement(workspace, url),
        };
    }

    /// <summary>
    /// Validation issues the edit adds to the page (compared with the page before it, so known problems elsewhere on
    /// the page do not block an edit). With <paramref name="strict"/>, new errors refuse the edit.
    /// </summary>
    internal static List<string> ValidationDelta(HmiWorkspace workspace, string url, string before, string after, bool strict)
    {
        static string Key(HmiValidationIssue i) => $"{i.Code}|{i.ControlId}|{System.Text.RegularExpressions.Regex.Replace(i.Message, @"line \d+", "line #")}";
        var old = HmiPageValidator.Validate(workspace.WithPageText(url, before), [url], includeProject: false)
            .GroupBy(Key).ToDictionary(g => g.Key, g => g.Count());
        var added = new List<HmiValidationIssue>();
        foreach (var issue in HmiPageValidator.Validate(workspace.WithPageText(url, after), [url], includeProject: false))
        {
            var key = Key(issue);
            if (old.TryGetValue(key, out var count) && count > 0)
                old[key] = count - 1;
            else if (issue.Severity != HmiIssueSeverity.Info)
                added.Add(issue);
        }
        var errors = added.Where(i => i.Severity == HmiIssueSeverity.Error).ToList();
        if (strict && errors.Count > 0)
            throw new HmiEditException("The edit adds validation errors: " + string.Join("; ", errors.Take(10).Select(Describe)) +
                                       ". Fix the operations, or pass validate='warn' to write anyway.");
        return added.Select(i => $"{i.Severity} {Describe(i)}").ToList();

        static string Describe(HmiValidationIssue i) => $"{i.Code}{(i.ControlId is { } id ? $" '{id}'" : "")}: {i.Message}";
    }

    /// <summary>A whole-text page write must still be one page with the same root type.</summary>
    private static void CheckPage(string before, string after)
    {
        HmiMarkupDocument next;
        try { next = HmiMarkupDocument.Parse(after); }
        catch (InvalidDataException ex) { throw new HmiEditException(ex.Message); }
        if (!next.Root.IsControl)
            throw new HmiEditException("The new text has no root control (<div id=\"…\" data-tchmi-type=\"…\">).");
        if (next.TopLevel.Count(n => n.IsControl) != 1)
            throw new HmiEditException("A page has exactly one root control; the new text has several top-level controls.");
        var old = HmiMarkupDocument.Parse(before).Root;
        if (!string.Equals(old.Type, next.Root.Type, StringComparison.Ordinal))
            throw new HmiEditException($"The root control must stay a {old.Type}.");
    }

    /// <summary>The new page's text from its template: design size, copied controls, then the ops.</summary>
    private static string BuildNewPage(HmiWorkspace workspace, string url, XaeShellSession.HmiNewItemKind kind, string template,
        int? width, int? height, string? sourceText, string? sourceName, JsonElement[]? ops, bool strict,
        out List<string> warnings, out List<string> changes)
    {
        warnings = [];
        changes = [];
        var text = template;
        var root = HmiMarkupDocument.Parse(text).Root;
        if (width is not null || height is not null)
        {
            var size = new Dictionary<string, object?>();
            if (width is { } w)
                size["data-tchmi-creator-viewport-width"] = w;
            if (height is { } h)
                size["data-tchmi-creator-viewport-height"] = h;
            if (kind == XaeShellSession.HmiNewItemKind.Content)
            {
                // TE2000's content template has a fixed px root (800x640): that is the page's size.
                if (width is { } cw)
                {
                    size["data-tchmi-width"] = cw;
                    size["data-tchmi-width-mode"] = null;
                    if (root.GetAttribute("data-tchmi-width-unit") is not null)
                        size["data-tchmi-width-unit"] = "px";
                }
                if (height is { } ch)
                {
                    size["data-tchmi-height"] = ch;
                    size["data-tchmi-height-mode"] = null;
                    if (root.GetAttribute("data-tchmi-height-unit") is not null)
                        size["data-tchmi-height-unit"] = "px";
                }
            }
            // A view and a user control keep their template root (content-sized, or 100% of the host): the creator
            // viewport is the size they are designed at, and the size a new user control host gets.
            // Only attributes the root has or needs: removing an absent one is a no-op.
            foreach (var key in size.Where(p => p.Value is null && root.GetAttribute(p.Key) is null).Select(p => p.Key).ToList())
                size.Remove(key);
            var sizeOp = JsonSerializer.SerializeToElement(new object[] { new { op = "set", id = root.Id, attributes = size } });
            // Size attributes are framework attributes of every page root; they are not checked against the catalog.
            var sized = new HmiPageEditor(new HmiPageEditContext { CatalogUnavailable = true, StrictAttributes = false })
                .Apply(text, sizeOp.EnumerateArray().ToList());
            text = sized.Text;
            changes.Add($"design size {width?.ToString() ?? "-"}x{height?.ToString() ?? "-"}");
        }
        var context = EditContext(workspace, url, strict);
        if (sourceText is not null)
        {
            var copied = new HmiPageEditor(context).CopyChildren(text, sourceText, sourceName!);
            text = copied.Text;
            warnings.AddRange(copied.Warnings);
            changes.AddRange(copied.Changes);
        }
        if (ops is { Length: > 0 })
        {
            var edited = new HmiPageEditor(context).Apply(text, ops);
            text = edited.Text;
            warnings.AddRange(edited.Warnings);
            changes.AddRange(edited.Changes);
        }
        if (text != template)
            warnings.AddRange(ValidationDelta(workspace, url, template, text, strict));
        return text;
    }

    /// <summary>
    /// The page TE2000 will write for a new item, to plan a dry run before anything is created: the installed item
    /// template when it can be read, else the TE2000 14.x template as built in here. The real run always works on the
    /// file the IDE wrote.
    /// </summary>
    internal static string ApproximateTemplate(XaeShellSession.HmiNewItemKind kind, string name)
    {
        var (folder, file, builtIn) = kind switch
        {
            XaeShellSession.HmiNewItemKind.View => ("View_Hmi", "View.view",
                "<div\r\n  id=\"$TargetIdentifier$\"\r\n  data-tchmi-type=\"TcHmi.Controls.System.TcHmiView\"\r\n  data-tchmi-top=\"0\"\r\n  data-tchmi-left=\"0\"\r\n" +
                "  data-tchmi-width-mode=\"Content\"\r\n  data-tchmi-min-width=\"100\"\r\n  data-tchmi-min-width-unit=\"%\"\r\n  data-tchmi-height-mode=\"Content\"\r\n" +
                "  data-tchmi-min-height=\"100\"\r\n  data-tchmi-min-height-unit=\"%\"\r\n  data-tchmi-background-image-height=\"100\"\r\n  data-tchmi-background-image-width=\"100\"\r\n" +
                "  data-tchmi-background-image-height-unit=\"%\"\r\n  data-tchmi-background-image-width-unit=\"%\"\r\n></div>\r\n"),
            XaeShellSession.HmiNewItemKind.Content => ("Content_Hmi", "Partial.content",
                "<div\r\n  id=\"$TargetIdentifier$\"\r\n  data-tchmi-type=\"TcHmi.Controls.System.TcHmiContent\"\r\n  data-tchmi-top=\"0\"\r\n  data-tchmi-left=\"0\"\r\n" +
                "  data-tchmi-width=\"800\"\r\n  data-tchmi-height=\"640\"\r\n></div>\r\n"),
            _ => ("UserControl_Hmi", "UserControl.usercontrol",
                "<div\r\n  id=\"$TargetIdentifier$\"\r\n  data-tchmi-type=\"TcHmi.Controls.System.TcHmiUserControl\"\r\n  data-tchmi-top=\"0\"\r\n  data-tchmi-left=\"0\"\r\n" +
                "  data-tchmi-width=\"100\"\r\n  data-tchmi-height=\"100\"\r\n  data-tchmi-width-unit=\"%\"\r\n  data-tchmi-height-unit=\"%\"\r\n" +
                "  data-tchmi-creator-viewport-width=\"500\"\r\n  data-tchmi-creator-viewport-height=\"500\"\r\n></div>\r\n"),
        };
        var template = builtIn;
        try
        {
            var installed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                @"Beckhoff\TwinCAT\Functions\TE2000-HMI-Engineering\Templates\ItemTemplates\TwinCAT HMI", folder, file);
            if (File.Exists(installed))
                template = File.ReadAllText(installed);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return template.Replace("$TargetIdentifier$", name, StringComparison.Ordinal);
    }

    private static string RegistryKey(XaeShellSession.HmiNewItemKind kind) => kind switch
    {
        XaeShellSession.HmiNewItemKind.View => "views",
        XaeShellSession.HmiNewItemKind.Content => "content",
        _ => "userControls",
    };

    /// <summary>Files the IDE changes on its own when items are added (registries, schema, tsconfig).</summary>
    internal static Dictionary<string, string?> WatchedFiles(string directory)
    {
        var files = new[] { "Properties/tchmiconfig.json", "Properties/tchmi.project.Schema.json", "tsconfig.json", "tsconfig.tpl.json" }
            .Concat(Directory.EnumerateFiles(directory, "*.hmiproj").Select(f => Path.GetFileName(f)!));
        return files.ToDictionary(f => f, f => File.Exists(Path.Combine(directory, f)) ? HmiFileText.Read(Path.Combine(directory, f)).Sha256 : null);
    }

    internal static IEnumerable<HmiFileChange> SideEffects(string directory, Dictionary<string, string?> before)
    {
        foreach (var (file, hash) in before)
        {
            var full = Path.Combine(directory, file);
            var now = File.Exists(full) ? HmiFileText.Read(full).Sha256 : null;
            if (now != hash)
                yield return new HmiFileChange(file, "ide-updated", hash, now, null);
        }
    }

    private static Dictionary<string, string?> ReadConfigKeys(string directory)
    {
        var path = Path.Combine(directory, "Properties", "tchmiconfig.json");
        var values = new Dictionary<string, string?>();
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            foreach (var key in new[] { "startupView", "activeTheme", "locale", "loginPage" })
                values[key] = document.RootElement.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
        return values;
    }

    internal static async Task<bool> WaitForAsync(Func<bool> condition, TimeSpan timeout, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                if (condition())
                    return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { }
            if (watch.Elapsed > timeout)
                return false;
            await Task.Delay(500, ct);
        }
    }

    /// <summary>GET of the new page from the project's own engineering server (loopback origin from the locator only).</summary>
    internal static async Task<string> HttpStatusAsync(string origin, string url, CancellationToken ct)
    {
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri) || !PreviewNetworkPolicy.IsLoopbackHost(uri.Host))
            return "not checked (the server is not on a loopback address)";
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false }) { Timeout = TimeSpan.FromSeconds(10) };
        var address = origin.TrimEnd('/') + "/" + Uri.EscapeDataString(url).Replace("%2F", "/", StringComparison.Ordinal);
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                using var response = await http.GetAsync(address, HttpCompletionOption.ResponseHeadersRead, ct);
                var status = (int)response.StatusCode;
                if (status == 200 || attempt >= 4)
                    return status == 200 ? "200" : $"{status} (expected 200)";
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                if (attempt >= 4)
                    return $"failed: {ex.Message}";
            }
            await Task.Delay(1000, ct);
        }
    }

    private static async Task<CallToolResult> WithPreviewAsync(Result result, PlcProjectIndex index, XaeShellSession session, SafetyGate safety,
        HmiPreviewBrowser browser, string url, string? project, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
        {
            result.Notes.Add("No preview: rendering needs Windows.");
            return Text(result.Serialize());
        }
        try
        {
            var shot = await HmiPreviewTools.ScreenshotHmiPage(index, session, safety, browser, url, reload: true, project: project, cancellationToken: ct);
            var summary = shot.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text;
            if (summary is not null)
                result.Preview = JsonDocument.Parse(summary).RootElement.Clone();
            return new CallToolResult
            {
                Content = [new TextContentBlock { Text = result.Serialize() }, .. shot.Content.OfType<ImageContentBlock>()],
            };
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or TimeoutException or IOException)
        {
            result.Notes.Add($"The edit was written, but the preview failed: {ex.Message}");
            return Text(result.Serialize());
        }
    }

    internal static CallToolResult Text(string json) => new() { Content = [new TextContentBlock { Text = json }] };

    internal static object Dialogs(HmiIdeBlockedException blocked) => new
    {
        XaeProcessId = blocked.ProcessId,
        Dialogs = blocked.Dialogs.Select(d => new { d.Title, d.Text, d.Buttons }),
        Action = "XAE shows a dialog. Tell the user its title and text and let them answer it in XAE (the MCP server never answers IDE dialogs), then retry.",
    };

    /// <summary>The shape every mutating HMI tool returns.</summary>
    internal sealed class Result(HmiTools.HmiContext context)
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
        public string? PreviewUrl { get; set; }
        public JsonElement? Preview { get; set; }

        public string Refuse(string reason)
        {
            Applied = false;
            Reason = reason;
            return Serialize();
        }

        public string Block(HmiIdeBlockedException blocked, bool mayHaveApplied)
        {
            Applied = false;
            Blocked = Dialogs(blocked);
            Reason = blocked.Message;
            MayHaveApplied = mayHaveApplied ? true : null;
            return Serialize();
        }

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
            IdeErrors,
            Warnings = Warnings.Count > 0 ? Warnings.Distinct().ToList() : null,
            Notes = Notes.Count > 0 ? Notes.Distinct().ToList() : null,
            PreviewUrl,
            Preview,
        }, Json);
    }
}
