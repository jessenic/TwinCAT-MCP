using TwinCatMcp.Hmi;
using TwinCatMcp.Hmi.Authoring;
using TwinCatMcp.Hmi.Catalog;
using TwinCatMcp.Hmi.Files;
using TwinCatMcp.Hmi.Project;
using TwinCatMcp.Hmi.Scripts;
using TwinCatMcp.Safety;

namespace TwinCatMcp.Automation.Hmi;

/// <summary>
/// Files mode of create_hmi_function: the script and its .function.json are written into the project and
/// registered as TE2000's staged AddExistingItem_2 registers them (<see cref="HmiFilesItemRegistry.PlanScript"/>,
/// golden-tested against IDE output), in one transaction that is undone if any write fails. Then the TypeScript is
/// compiled like compile_hmi_scripts does without an IDE.
/// </summary>
public static partial class HmiScriptTools
{
    private static IReadOnlyList<string> ListedInProject(string hmiprojPath, IReadOnlyList<string> includes)
    {
        var project = HmiProjectFileText.Parse(HmiFileText.Read(hmiprojPath).Text);
        return includes.Where(i => project.Find(i) is not null).ToList();
    }

    private static async Task<string> CreateFunctionInFilesModeAsync(HmiScriptResult result, HmiTools.HmiContext context, XaeShellSession session, SafetyGate safety,
        HmiProject model, HmiPackageSet packages, HmiProjectPath script, HmiProjectPath? jsonFile, HmiProjectPath output, HmiGeneratedScript generated,
        HmiScriptKind scriptKind, object registry, bool compile, bool dryRun, CancellationToken ct)
    {
        var directory = context.Project.Directory;
        IReadOnlyList<HmiPlannedFile> Plan()
        {
            var planned = new List<HmiPlannedFile> { new(script.Url, script.FullPath, null, generated.Script) };
            if (jsonFile is not null)
                planned.Add(new HmiPlannedFile(jsonFile.Url, jsonFile.FullPath, null, generated.FunctionJson!));
            planned.AddRange(HmiFilesItemRegistry.PlanScript(directory, context.Project.HmiprojPath, script.Url, jsonFile?.Url, output.Url, generated.DependencyType));
            return planned;
        }

        IReadOnlyList<HmiPlannedFile> plan;
        try { plan = Plan(); }
        catch (FormatException ex) { return result.Refuse($"The registries cannot be edited in Files mode: {ex.Message}"); }
        if (generated.DependencyType == "EsModule")
            result.Warnings.Add("ES module project: Files mode registers the script as EsModule with IncludeAs=JavascriptModule in the .hmiproj. This form was not " +
                                "compared with the IDE's own output (only module none projects were); open the project in XAE once and check the script's 'Include As'.");
        if (dryRun)
        {
            result.DryRun = true;
            foreach (var file in plan.Where(f => f.Changes))
                result.Files.Add(new HmiFileChange(file.Url, file.IsNew ? "create" : "modify", file.Original?.Sha256, file.IsNew ? HmiFileText.ForNewFile(file.NewText).Sha256 : null,
                    HmiUnifiedDiff.Create(file.Before ?? "", file.NewText, file.Url)));
            if (script.Url.EndsWith(".ts", StringComparison.OrdinalIgnoreCase))
                result.Files.Add(new HmiFileChange(output.Url, compile ? "compile (tsc)" : "not compiled (compile=false)", null, null, null));
            result.Registry = registry;
            result.Notes.Add("Dry run: nothing was created. Files mode writes exactly these texts.");
            return result.Serialize();
        }

        var audit = safety.CheckAutomationOperation("HmiCreateItem", $"{context.Project.Name}/{script.Url} (Files mode)");
        if (!audit.IsAllowed)
            return result.Refuse(audit.Reason);

        using (await HmiWriteCoordinator.LockAsync(directory, ct))
        {
            try { plan = Plan(); }
            catch (FormatException ex) { return result.Refuse($"The registries cannot be edited in Files mode: {ex.Message}"); }
            var transaction = new HmiFilesTransaction();
            try
            {
                transaction.Write(plan);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                var left = transaction.RollBack();
                result.MayHaveApplied = left.Count > 0 ? true : null;
                return result.Refuse($"create_hmi_function (Files mode) stopped while writing: {ex.Message} " +
                                     (left.Count == 0 ? "Every file this call had written was put back; nothing changed. Retry."
                                                      : $"These files could not be put back: {string.Join(", ", left)}. Check them with list_hmi_items and validate_hmi_project."));
            }
            foreach (var (url, before, after, diff) in transaction.Written)
            {
                safety.CheckSourceEdit("hmi:" + url);
                result.Files.Add(new HmiFileChange(url, before is null ? "created" : "modified", before, after, diff));
            }
            foreach (var folder in transaction.CreatedDirectories)
                result.Changes.Add($"added folder {HmiPaths.RelativeUrl(directory, folder)}");
        }
        result.MayHaveApplied = true;
        result.Changes.Add($"add {(scriptKind == HmiScriptKind.Function ? "function " + generated.FullNamespace + "." + Path.GetFileNameWithoutExtension(script.Url) : "code-behind")} " +
                           $"as {script.Url}{(jsonFile is null ? "" : " + " + jsonFile.Url)} (Files mode)");

        object? compiled = null;
        if (script.Url.EndsWith(".ts", StringComparison.OrdinalIgnoreCase) && compile)
        {
            var run = await CompileCoreAsync(context, session, safety, model, packages, [script], noEmit: false, ct);
            compiled = run.Report;
            result.Files.AddRange(run.Files);
            if (run.Problem is { } problem)
                result.Warnings.Add("Not compiled: " + problem);
            else if (run.Errors > 0)
                result.Warnings.Add($"tsc reported {run.Errors} error(s); nothing was emitted (noEmitOnError). Fix the script with write_hmi_file and run compile_hmi_scripts.");
        }
        else if (script.Url.EndsWith(".ts", StringComparison.OrdinalIgnoreCase))
        {
            result.Notes.Add("Not compiled (compile=false): run compile_hmi_scripts before using the function.");
        }

        var now = HmiProject.Load(context.Project.HmiprojPath);
        bool Has(IEnumerable<string>? entries) => (entries ?? []).Any(e => HmiPaths.ToUrl(e).Equals(output.Url, StringComparison.OrdinalIgnoreCase));
        var dependency = now.Config?.DependencyFiles.FirstOrDefault(d => HmiPaths.ToUrl(d.Name).Equals(output.Url, StringComparison.OrdinalIgnoreCase));
        var listed = now.Items.Any(i => i.Url.Equals(script.Url, StringComparison.OrdinalIgnoreCase));
        var tsconfig = (now.Tsconfig?.Files ?? []).Any(f => HmiPaths.ToUrl(f).Equals(script.Url, StringComparison.OrdinalIgnoreCase));
        var origin = HmiPreviewTools.Origin(context);
        result.Registry = new
        {
            Hmiproj = listed ? "listed" : "MISSING",
            UserFunctions = scriptKind == HmiScriptKind.Function ? (Has(now.Config?.UserFunctions) ? $"lists {output.Url}" : $"MISSING {output.Url}") : null,
            DependencyFiles = dependency is not null ? $"lists {output.Url} as {dependency.Type}" : $"does not list {output.Url}",
            Tsconfig = script.Url.EndsWith(".ts", StringComparison.OrdinalIgnoreCase) ? (tsconfig ? $"files lists {script.Url}" : $"files does not list {script.Url}") : null,
            Http = !File.Exists(output.FullPath) ? $"not checked ('{output.Url}' does not exist)"
                : origin is null ? null
                : await HmiAuthoringTools.HttpStatusAsync(origin, output.Url, ct),
        };
        result.Compile = compiled;
        result.Applied = true;
        result.MayHaveApplied = null;
        result.Sha256 = HmiFileText.Read(script.FullPath).Sha256;
        result.Notes.Add("Files mode: tchmi.project.Schema.json is not written; TE2000 regenerates it when it next loads the project. Previews of an " +
                         "XAE designer load new scripts only after the designer rewrites engineering.html (open a page there).");
        return result.Serialize();
    }
}
