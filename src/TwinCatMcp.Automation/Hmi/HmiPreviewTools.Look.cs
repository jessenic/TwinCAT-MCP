using TwinCatMcp.Hmi;
using TwinCatMcp.Hmi.Authoring;
using TwinCatMcp.Hmi.Preview;
using TwinCatMcp.Hmi.Scratch;

namespace TwinCatMcp.Automation.Hmi;

/// <summary>
/// The look of a screenshot (Phase 6). In Ide mode the designer look through <c>engineering.html</c> stays the only
/// one: the runtime look runs triggers and needs a generated entry page, and neither belongs in a real project. On a
/// scratch server (<c>start_hmi_scratch_server</c>) both looks render through a page generated into the copy by
/// <see cref="HmiPreviewPageGenerator"/>, the runtime look by default.
/// </summary>
public static partial class HmiPreviewTools
{
    private const string LookDescription =
        "'designer' (layout as in the XAE designer, no triggers, no live values) or 'runtime' (as the runtime shows it: triggers and bindings " +
        "run against the server, writes still dropped by the guard). Default: designer in Ide mode, runtime on a scratch server. The runtime " +
        "look is only available on a scratch server (start_hmi_scratch_server).";

    internal static HmiPreviewLook ParseLook(string? look, bool scratch) => look?.Trim().ToLowerInvariant() switch
    {
        null or "" => scratch ? HmiPreviewLook.Runtime : HmiPreviewLook.Designer,
        "designer" => HmiPreviewLook.Designer,
        "runtime" => HmiPreviewLook.Runtime,
        _ => throw new ArgumentException("look must be 'designer' or 'runtime'."),
    };

    /// <summary>The target to render in the requested look: unchanged in Ide mode, a generated page on a scratch server.</summary>
    private static PreviewTarget PrepareLook(PreviewTarget target, string? look, PreviewViewport viewport, out HmiPreviewLook chosen)
    {
        var directory = target.Workspace.Project.Directory;
        var scratch = new HmiScratchStore().FindByProjectDirectory(directory);
        chosen = ParseLook(look, scratch is not null);
        if (scratch is null)
        {
            if (chosen == HmiPreviewLook.Runtime)
                throw new InvalidOperationException("look 'runtime' needs a scratch server: it runs the page's triggers and renders through a page generated " +
                                                    "into the project folder, which this MCP only does in a scratch copy. Start one with start_hmi_scratch_server " +
                                                    "and pass project='scratch:<id>', or use look 'designer'.");
            return target;
        }
        // A scratch copy opened in an XAE this MCP launched: its engineering server is the IDE's, so the designer look
        // is the verified engineering.html one.
        if (chosen == HmiPreviewLook.Designer && target.Context.Mode != HmiTools.HmiMode.Files)
            return target;

        var origin = Uri.TryCreate(target.Url, UriKind.Absolute, out var uri) ? $"{uri.Scheme}://{uri.Authority}" : null;
        if (origin is null || uri is null || !PreviewNetworkPolicy.IsLoopbackHost(uri.Host))
            throw new InvalidOperationException($"The scratch server of '{scratch.Id}' is not running on a loopback address; start it with start_hmi_scratch_server.");
        var engineering = Path.Combine(directory, "engineering.html");
        if (!File.Exists(engineering))
            throw new InvalidOperationException("The scratch copy has no engineering.html to take the framework includes from (the original project was never " +
                                                "opened in the XAE designer). Open one page of the original project in XAE once, then start a new scratch copy.");
        var templatePath = Path.Combine(directory, "Properties", "Default.tpl");
        var config = target.Workspace.Project.Config;
        var scripts = (config?.DependencyFiles ?? [])
            .Where(d => d.Type is "JavaScript" or "EsModule")
            .Select(d => (HmiPaths.ToUrl(d.Name), d.Type!))
            .ToList();
        var request = new HmiPreviewPageRequest(
            target.Workspace.Project.Name,
            target.Page,
            target.Document.Text,
            viewport.Width,
            viewport.Height,
            chosen,
            HmiPreviewPageGenerator.ExtractGlobalIncludes(File.ReadAllText(engineering)),
            scripts,
            File.Exists(templatePath) ? File.ReadAllText(templatePath) : null,
            uri.Port);
        var html = HmiPreviewPageGenerator.Generate(request);
        // Only into the scratch copy, and only when changed (a rewrite would force a reload of a warm page).
        if (chosen == HmiPreviewLook.Runtime && HmiPreviewPageGenerator.HostViewFileName(target.Page) is { } hostView)
            WriteIfChanged(Path.Combine(directory, hostView), HmiPreviewPageGenerator.ViewLevel(request) + "\n");
        var fileName = HmiPreviewPageGenerator.FileName(target.Page, chosen);
        WriteIfChanged(Path.Combine(directory, fileName), html);
        var warnings = target.Warnings.ToList();
        warnings.Add($"Rendered on scratch server '{scratch.Id}' through the generated page {fileName} ({chosen.ToString().ToLowerInvariant()} look).");
        return target with { Url = origin + "/" + fileName, Warnings = warnings };
    }

    private static void WriteIfChanged(string path, string text)
    {
        if (!File.Exists(path) || File.ReadAllText(path) != text)
            HmiWriteCoordinator.WriteAtomically(path, new System.Text.UTF8Encoding(false).GetBytes(text));
    }
}
