using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using TwinCatMcp.Safety;
using TwinCatMcp.Source;

namespace TwinCatMcp.Automation;

/// <summary>One property change in a visualization.</summary>
public sealed record VisuChange(
    [property: Description("Element identifier (e.g. 'ResetStepperButton', 'GenElemInst_12') or numeric element id.")] string Element,
    [property: Description("Property alias (Text, Tooltip, X, Y, Width, Height, Variable, FillColor, ...), member path (m_StaticPosition.iX) or Id (#390574330).")] string Property,
    [property: Description("New value: plain text for text properties (no quotes), a number, true/false, or a PLC variable path for variable properties.")] string Value);

/// <summary>
/// Visualizations (.TcVIS): list, read and edit element properties. XAE exposes no visualization content through
/// its automation interface, so edits are made in the file. While the project is open in XAE, the visualization is
/// saved, edited in a staged copy, then deleted from the tree and imported back from that copy: the IDE reloads it
/// and its project registration (GUID, folder) stays the same. Without XAE the file is written directly.
/// </summary>
[McpServerToolType]
public static class VisuTools
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    [McpServerTool(Name = "list_visualizations"), Description("Lists the TwinCAT visualizations (.TcVIS) in the PLC projects of the current solution, with their element counts.")]
    public static string ListVisualizations(PlcProjectIndex index)
    {
        var result = FindFiles(index).Select(path =>
        {
            try
            {
                var doc = VisuDocument.Load(path);
                return (object)new { doc.Name, RelativePath = Relative(index, path), Elements = doc.Elements.Count };
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or System.Xml.XmlException)
            {
                return new { Name = Path.GetFileNameWithoutExtension(path), RelativePath = Relative(index, path), Error = ex.Message };
            }
        }).ToList();
        return JsonSerializer.Serialize(result, Json);
    }

    [McpServerTool(Name = "read_visualization"), Description(
        "Reads a visualization's elements. Without 'element': every element with its type, text, position and the PLC variables it uses. " +
        "With 'element': all of that element's properties (Id, member path Name, Alias, Value, Editable). Property names come from TwinCAT's " +
        "element descriptions; properties without a known name are listed by Id (#n) and can still be edited by Id. Reads the file on disk: " +
        "unsaved changes in an open XAE editor are not included.")]
    public static string ReadVisualization(PlcProjectIndex index,
        [Description("Visualization name (e.g. 'Visualization') or its path relative to the project.")] string visualization,
        [Description("Optional element identifier or id: returns all of its properties.")] string? element = null)
    {
        var path = Resolve(index, visualization);
        var doc = VisuDocument.Load(path);
        if (element is not null)
        {
            var e = doc.FindElement(element);
            return JsonSerializer.Serialize(new
            {
                Visualization = doc.Name,
                e.Identifier,
                Type = e.TypeName,
                e.ElementId,
                Group = e.Parent?.Identifier,
                Properties = e.Properties.Select(p => new { p.Id, p.Name, p.Alias, p.Value, Editable = p.IsEditable }),
            }, Json);
        }

        return JsonSerializer.Serialize(new
        {
            Visualization = doc.Name,
            RelativePath = Relative(index, path),
            Elements = doc.Elements.Select(Summary),
        }, Json);
    }

    [McpServerTool(Name = "render_visualization"), Description(
        "Draws a visualization to PNG for checking its layout, and returns the image. With annotated=true (default) every element is " +
        "outlined and numbered; the numbers match 'Items'. Elements whose text doesn't fit or that reach outside the display are outlined " +
        "in red and listed in 'Issues'. A static preview from the file on disk, not the runtime: variables have no values, text fields " +
        "show their format ('%d mm') unless sampleValues=true, frames and some complex elements are hatched placeholders, and styles " +
        "are approximate. Save the project first to include unsaved editor changes. The PNGs and a layout JSON are kept in outputDirectory.")]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public static CallToolResult RenderVisualization(PlcProjectIndex index,
        [Description("Visualization name or project-relative path.")] string visualization,
        [Description("Return the numbered layout image (true) or the plain image (false).")] bool annotated = true,
        [Description("Image scale, 0.25 to 4.")] double scale = 1,
        [Description("Show sample numbers in text fields instead of their format, to judge how wide runtime values are.")] bool sampleValues = false,
        [Description("Folder for the PNGs and layout JSON; a new temporary folder when omitted.")] string? outputDirectory = null)
    {
        var path = Resolve(index, visualization);
        var doc = VisuDocument.Load(path);
        var output = outputDirectory ?? Path.Combine(Path.GetTempPath(), "TwinCatMcp", "visu-render",
            $"{doc.Name}-{DateTime.Now:yyyyMMdd-HHmmss}");
        var result = VisuRenderer.Render(doc, VisuProject.For(path), new VisuRenderOptions(output, scale, SampleValues: sampleValues));

        var summary = new
        {
            result.Visualization,
            RelativePath = Relative(index, path),
            Size = $"{result.Width}x{result.Height}",
            result.Image,
            result.AnnotatedImage,
            result.Report,
            Issues = result.Items.Where(i => i.TextOverflow || i.OutsideCanvas)
                .Select(i => new { i.Id, i.Identifier, Problem = i.TextOverflow ? "text does not fit" : "outside the display", i.Text }),
            Items = result.Items.Select(i => $"{i.Id} {i.Identifier} {i.Type.Replace("VisuFb", "", StringComparison.OrdinalIgnoreCase)} {string.Join(",", i.Bounds)}{(i.Text is null ? "" : " \"" + i.Text + "\"")}"),
            result.Warnings,
        };
        return new CallToolResult
        {
            Content =
            [
                new TextContentBlock { Text = JsonSerializer.Serialize(summary, Json) },
                ImageContentBlock.FromBytes(File.ReadAllBytes(annotated ? result.AnnotatedImage : result.Image), "image/png"),
            ],
        };
    }

    [McpServerTool(Name = "set_visualization_properties"), Description(
        "Sets scalar properties of visualization elements (texts, tooltips, positions and sizes, variables, flags, numbers) in one batch. " +
        "Values keep their type: text is written as given (no quotes), numbers are checked against the property's type. Colors from styles, " +
        "lists and new elements are not supported. Use read_visualization first to find element identifiers and properties. " +
        "When the project is open in an attached XAE session, all documents are saved first, then the visualization is replaced in the " +
        "project from an edited copy, so the IDE shows the change; otherwise the file is edited directly (close it in any IDE first). " +
        "Build afterwards to check the variables. Audited; dryRun=true validates and shows the changes without writing.")]
    public static async Task<string> SetVisualizationProperties(PlcProjectIndex index, XaeShellSession session, SafetyGate safety,
        [Description("Visualization name or project-relative path.")] string visualization,
        [Description("The changes to make.")] VisuChange[] changes,
        bool dryRun = false, CancellationToken cancellationToken = default)
    {
        if (changes is not { Length: > 0 })
            throw new ArgumentException("Specify at least one change.");

        var path = Resolve(index, visualization);
        var relative = Relative(index, path);
        var preview = Apply(VisuDocument.Load(path), changes);
        var warnings = new List<string>();
        if (preview.HasTextId)
            warnings.Add("A changed text's element also has a text-list id (TextId). If the project uses visualization languages, check that text's entry in the GlobalTextList.");
        if (preview.Unchanged > 0)
            warnings.Add($"{preview.Unchanged} change(s) set the value the property already has.");
        if (preview.Unchanged == changes.Length)
            return Serialize(new { Applied = false, Reason = "Nothing to change.", Visualization = preview.Name, RelativePath = relative, preview.Changes, Warnings = warnings });

        var decision = safety.CheckSourceEdit(relative);
        if (decision.IsAllowed)
            decision = safety.CheckAutomationOperation("SetVisualizationProperties", relative);
        if (!decision.IsAllowed || dryRun)
            return Serialize(new { Applied = false, Allowed = decision.IsAllowed, DryRun = dryRun, decision.Reason, Visualization = preview.Name, RelativePath = relative, Changes = preview.Changes, Warnings = warnings });

        var status = await session.GetProjectStatusAsync(cancellationToken);
        var treePath = status.Open ? await FindTreePathAsync(session, path, preview.Name, cancellationToken) : null;
        if (treePath is null)
        {
            if (status.Open)
                warnings.Add($"'{relative}' is not part of the PLC projects open in XAE; the file was edited directly.");
            if (await session.CloseIfOpenAsync(path, cancellationToken) is { } closed)
                warnings.Add(closed);
            var doc = VisuDocument.Load(path);
            Apply(doc, changes);
            doc.Save(path);
            return Serialize(new { Applied = true, Mode = "File", decision.Reason, Visualization = doc.Name, RelativePath = relative, preview.Changes, Warnings = warnings });
        }

        var replaced = await ReplaceInXaeAsync(session, path, treePath, changes, decision.Reason, cancellationToken);
        return Serialize(new { replaced.Applied, Succeeded = replaced.Error is null, Mode = "XaeReplace", decision.Reason, Visualization = preview.Name, RelativePath = relative, TreePath = treePath,
            Changes = replaced.Changes ?? preview.Changes, replaced.Error, Warnings = warnings });
    }

    private sealed record Applied(string Name, IReadOnlyList<object> Changes, bool HasTextId, int Unchanged);

    private static Applied Apply(VisuDocument doc, IEnumerable<VisuChange> changes)
    {
        var list = new List<object>();
        var hasTextId = false;
        var unchanged = 0;
        foreach (var change in changes)
        {
            var element = doc.FindElement(change.Element);
            var property = element.FindProperty(change.Property);
            var before = property.Value;
            property.SetValue(change.Value);
            if (property.Value == before)
            {
                unchanged++;
                continue;
            }
            list.Add(new { Element = element.Identifier, Property = property.Alias ?? property.Name ?? $"#{property.Id}", property.Id, Before = before, After = property.Value });
            hasTextId |= property.Alias == "Text" && element.Properties.Any(p => p.Alias == "TextId" && p.Value is { Length: > 0 });
        }
        return new Applied(doc.Name, list, hasTextId, unchanged);
    }

    private sealed record ReplaceResult(bool Applied, IReadOnlyList<object>? Changes, string? Error);

    /// <summary>
    /// Save → edit a staged copy → delete the tree item → import the copy into the same folder → save. If the import
    /// fails, the original file is imported back so the project never loses the visualization.
    /// </summary>
    private static async Task<ReplaceResult> ReplaceInXaeAsync(XaeShellSession session, string path, string treePath, VisuChange[] changes, string reason, CancellationToken ct)
    {
        var parent = treePath[..treePath.LastIndexOf('^')];
        var work = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "TwinCatMcp", "visu-" + Guid.NewGuid().ToString("N")[..8]));
        var staged = Path.Combine(Directory.CreateDirectory(Path.Combine(work.FullName, "edited")).FullName, Path.GetFileName(path));
        var backup = Path.Combine(Directory.CreateDirectory(Path.Combine(work.FullName, "original")).FullName, Path.GetFileName(path));

        // Save first so edits still open in the IDE are on disk, and the change applies on top of them.
        var saved = await session.SaveAllAsync(reason, ct);
        if (!saved.Succeeded)
            return new ReplaceResult(false, null, $"Saving the project failed, nothing was changed: {saved.Error}");

        File.Copy(path, backup, overwrite: true);
        var doc = VisuDocument.Load(path);
        var applied = Apply(doc, changes);
        doc.Save(staged);

        var deleted = await session.DeletePlcObjectAsync(treePath, reason, ct);
        if (!deleted.Succeeded)
            return new ReplaceResult(false, applied.Changes, $"Could not remove '{treePath}' for replacing, nothing was changed: {deleted.Error}");

        try
        {
            await session.ImportPlcFilesAsync(parent, [staged], ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var restore = "";
            try { await session.ImportPlcFilesAsync(parent, [backup], ct); restore = " The original visualization was imported back."; }
            catch (Exception restoreError) when (restoreError is not OperationCanceledException)
            { restore = $" Importing the original back also failed ({restoreError.Message}); import it from '{backup}' with import_plc_source_files into '{parent}'."; }
            return new ReplaceResult(true, applied.Changes, $"Importing the edited visualization failed: {ex.Message}.{restore}");
        }

        saved = await session.SaveAllAsync(reason, ct);
        if (!saved.Succeeded)
            return new ReplaceResult(true, applied.Changes, $"The visualization was replaced but saving failed: {saved.Error}. Save the project in XAE.");

        // The IDE wrote the file back: confirm each change is there.
        var check = VisuDocument.Load(path);
        var missing = changes.Where(c =>
        {
            var expected = doc.FindElement(c.Element).FindProperty(c.Property).Value;
            return check.FindElement(c.Element).FindProperty(c.Property).Value != expected;
        }).Select(c => $"{c.Element}.{c.Property}").ToList();
        if (missing.Count > 0)
            return new ReplaceResult(true, applied.Changes, $"After saving, these values are not in '{path}': {string.Join(", ", missing)}. The original is at '{backup}'.");

        try { work.Delete(recursive: true); } catch (IOException) { }
        return new ReplaceResult(true, applied.Changes, null);
    }

    /// <summary>The visualization's tree path in the open project, or null when it isn't part of it.</summary>
    private static async Task<string?> FindTreePathAsync(XaeShellSession session, string path, string name, CancellationToken ct)
    {
        var plcNames = new List<string>();
        var root = await session.GetProjectTreeAsync("TIPC", 1, ct);
        if (root is not null)
            plcNames.AddRange(root.Children.Select(c => c.Name));

        // The PLC named like the .plcproj is tried first and wins; otherwise exactly one other PLC may match,
        // since replacing the wrong visualization would delete it.
        var found = new List<string>();
        var candidates = VisuTreePaths.Candidates(path, name, plcNames);
        for (var i = 0; i < candidates.Count; i++)
        {
            var check = await session.ValidateTreePathAsync(candidates[i], ct);
            if (check is not { Exists: true, Kind: "Visualization" })
                continue;
            if (i == 0)
                return check.TreePath ?? candidates[i];
            found.Add(check.TreePath ?? candidates[i]);
        }
        return found.Count switch
        {
            0 => null,
            1 => found[0],
            _ => throw new InvalidOperationException($"'{path}' matches several visualizations in the open project ({string.Join(", ", found)})."),
        };
    }

    private static object Summary(VisuElement e)
    {
        string? Get(string alias) => e.Properties.FirstOrDefault(p => p.Alias == alias)?.Value;
        var text = Get("Text");
        var variables = e.Properties.Where(p => p.LooksLikeVariable)
            .Select(p => $"{p.Alias ?? p.Name ?? "#" + p.Id}={p.Value}").ToList();
        return new
        {
            e.Identifier,
            Type = e.TypeName,
            Group = e.Parent?.Identifier,
            Text = string.IsNullOrEmpty(text) ? null : text,
            Position = Get("X") is { } x ? $"{x},{Get("Y")} {Get("Width")}x{Get("Height")}" : null,
            Variables = variables.Count > 0 ? variables : null,
        };
    }

    private static IEnumerable<string> FindFiles(PlcProjectIndex index)
        => index.ScanRoots
            .Where(Directory.Exists)
            // Skip build output and TwinCAT's own folders (_Boot, _CompileInfo, ...) below each PLC project.
            .SelectMany(root => Directory.EnumerateFiles(root, "*.TcVIS", SearchOption.AllDirectories)
                .Where(p => !Path.GetRelativePath(root, p).Split(Path.DirectorySeparatorChar).SkipLast(1)
                    .Any(part => part.StartsWith('_') || part is "bin" or "obj")))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase);

    private static string Resolve(PlcProjectIndex index, string visualization)
    {
        var key = visualization.Trim().Replace('/', Path.DirectorySeparatorChar);
        var files = FindFiles(index).ToList();
        var matches = files.Where(p =>
                string.Equals(Path.GetFileNameWithoutExtension(p), key, StringComparison.OrdinalIgnoreCase)
                || string.Equals(Path.GetFileName(p), key, StringComparison.OrdinalIgnoreCase)
                || Relative(index, p).Equals(key, StringComparison.OrdinalIgnoreCase)
                || p.EndsWith(Path.DirectorySeparatorChar + key, StringComparison.OrdinalIgnoreCase))
            .ToList();
        return matches.Count switch
        {
            1 => matches[0],
            0 => throw new ArgumentException($"No visualization '{visualization}'. Found: {(files.Count == 0 ? "none" : string.Join(", ", files.Select(f => Relative(index, f))))}."),
            _ => throw new ArgumentException($"'{visualization}' matches {matches.Count} visualizations ({string.Join(", ", matches.Select(f => Relative(index, f)))}); give the relative path."),
        };
    }

    private static string Relative(PlcProjectIndex index, string path) => Path.GetRelativePath(index.ProjectRoot, path);

    private static string Serialize(object value) => JsonSerializer.Serialize(value, Json);
}

/// <summary>Tree paths a visualization file can have in the open project.</summary>
public static class VisuTreePaths
{
    /// <summary>
    /// The nested PLC project is "TIPC^&lt;plc&gt;^&lt;plc&gt; Project" and its folders follow the directories below the
    /// .plcproj. The PLC named like the .plcproj comes first; the other PLC names follow in case it was renamed.
    /// </summary>
    public static IReadOnlyList<string> Candidates(string visuPath, string visuName, IEnumerable<string> plcNames)
    {
        var (plcproj, folders) = Locate(visuPath);
        if (plcproj is null)
            return [];
        var suffix = string.Concat(folders.Select(f => "^" + f)) + "^" + visuName;
        var preferred = Path.GetFileNameWithoutExtension(plcproj);
        return new[] { preferred }.Concat(plcNames)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(plc => $"TIPC^{plc}^{plc} Project{suffix}")
            .ToList();
    }

    private static (string? Plcproj, IReadOnlyList<string> Folders) Locate(string visuPath)
    {
        var folders = new List<string>();
        for (var dir = new DirectoryInfo(Path.GetDirectoryName(Path.GetFullPath(visuPath))!); dir is not null; dir = dir.Parent)
        {
            var plcproj = dir.EnumerateFiles("*.plcproj").FirstOrDefault();
            if (plcproj is not null)
            {
                folders.Reverse();
                return (plcproj.FullName, folders);
            }
            folders.Add(dir.Name);
        }
        return (null, []);
    }
}
