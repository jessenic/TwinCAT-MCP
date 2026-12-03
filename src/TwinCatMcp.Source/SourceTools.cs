using System.ComponentModel;
using ModelContextProtocol.Server;
using TwinCatMcp.Safety;
using TwinCatMcp.Source.Models;

namespace TwinCatMcp.Source;

/// <summary>
/// MCP tools for browsing, searching, reading, and editing TwinCAT PLC project source — POUs, GVLs, and
/// DUTs stored as XML on disk. Read/browse/search tools are always available; anything that writes a file
/// is routed through <see cref="SafetyGate.CheckSourceEdit"/> first (see that type and <c>SAFETY.md</c> for
/// the policy this enforces).
///
/// Division of labor with the Automation tools: these file-based tools are for <b>headless</b> work — no
/// XAE Shell session holding the project. While a session is open (OpenXaeProject), the IDE caches
/// documents in memory: disk reads can be stale against unsaved edits, and disk writes are invisible to
/// the IDE and get overwritten on its next save. In that mode the Automation tools
/// (GetProjectTree/ReadPlcObjectCode/WritePlcObjectDeclaration/WritePlcObjectImplementation) are the
/// source of truth; the tool descriptions below steer agents accordingly.
/// </summary>
[McpServerToolType]
public static class SourceTools
{
    [McpServerTool, Description("Lists POUs/GVLs/DUTs in the configured PLC project, optionally filtered by a name substring and/or object kind (Pou, Gvl, Dut). " +
        "The index follows the solution opened via OpenXaeProject (else the server's working directory); while an XAE session is open, on-disk files can lag the IDE's unsaved state — prefer GetProjectTree there.")]
    public static string ListPlcObjects(
        PlcProjectIndex index,
        [Description("Case-insensitive substring to match against object names. Omit to list everything.")] string? namePattern = null,
        [Description("Restrict to one kind: Pou, Gvl, or Dut. Omit to include all kinds.")] string? kind = null)
    {
        var parsedKind = ParseKind(kind);
        IEnumerable<PlcObjectSummary> objects = index.All();

        if (parsedKind is { } k)
            objects = objects.Where(o => o.Kind == k);
        if (!string.IsNullOrWhiteSpace(namePattern))
            objects = objects.Where(o => o.Name.Contains(namePattern, StringComparison.OrdinalIgnoreCase));

        return Serialize(objects.OrderBy(o => o.RelativePath, StringComparer.OrdinalIgnoreCase).ToArray());
    }

    [McpServerTool, Description("Reads the full declaration (and, for POUs, implementation) source text of a PLC object, identified by name or GUID, from its file on disk. " +
        "For FBD, LD, SFC and CFC bodies, ImplementationLanguage names the language and ImplementationView renders the logic as ST-like text " +
        "(networks as statements, S=/R= for set/reset coils, NOT for negated inputs, outputs and coils, CFC as statements in execution order); pass includeGraphicalXml=true for the stored XML. " +
        "A value the view does not show is listed in a closing (* NOT RENDERED: ... *) line with its field and network, and NotRenderedCount counts them; " +
        "Edges are R_EDGE(...)/F_EDGE(...), a jump coil is IF ... THEN JMP label; END_IF; and a return coil IF ... THEN RETURN; END_IF; (flag meanings measured on TwinCAT 3.1.4024 and 3.1.4026). " +
        "Every graphical read returns Body: BodyHash (SHA-256 of the canonical form), BodyChars, MinifiedChars, NetworkCount and per network Id, Hash, Chars and Title. " +
        "Large diagrams: minifyGraphicalXml=true drops the layout whitespace (about half the size), toFile=true writes declaration and implementation to files and " +
        "returns path, size and SHA-256, listNetworks=true lists an FBD/LD body's networks and network='3' (number, title or label) returns one network only. " +
        "Whole-body XML above 50,000 characters is not inlined (Notice says why) unless inlineLargeBody=true. " +
        "The result is JSON with relaxed escaping: < > & ' appear as they are; only quotes, backslashes and control characters are escaped. " +
        "While an XAE session has the project open, the on-disk file can lag the IDE's unsaved state — prefer ReadPlcObjectCode there.")]
    public static string ReadPouSource(
        PlcProjectIndex index,
        [Description("The object's name (e.g. 'MAIN') or GUID (with or without braces).")] string nameOrGuid,
        [Description("Disambiguation hint when multiple objects share a name: Pou, Gvl, or Dut.")] string? kind = null,
        [Description("For a graphical body, also return its XML in Implementation. Default false.")] bool includeGraphicalXml = false,
        [Description("Return graphical XML without whitespace between elements (values are untouched). Default false.")] bool minifyGraphicalXml = false,
        [Description("FBD/LD only: return just this network (1-based number, or its title or label) in Implementation and ImplementationView.")] string? network = null,
        [Description("FBD/LD only: also return the list of networks (number, title, label, comment, size). Default false.")] bool listNetworks = false,
        [Description("Write Declaration and Implementation (graphical XML included) to new files instead of returning them; the result has ImplementationFile/DeclarationFile with Path, Bytes and Sha256. Default false.")] bool toFile = false,
        [Description("With toFile: absolute path of the directory for the files (created if missing). Default: %TEMP%\\TwinCatMcp\\plc-code. Existing files are never overwritten.")] string? outputDirectory = null,
        [Description("Return ImplementationView for graphical bodies. Default true.")] bool includeView = true,
        [Description("Return whole-body graphical XML inline even when it is longer than the inline limit (50,000 characters). Default false: Notice then says how to read it by network or as a file.")] bool inlineLargeBody = false)
    {
        var summary = ResolveSingle(index, nameOrGuid, ParseKind(kind));
        var doc = TcPlcObjectDocument.Load(index.ResolvePath(summary));
        var graphical = doc.GetGraphicalImplementationXml();
        var shaped = PlcCodeOutput.Shape(doc.Name, doc.GetDeclarationText(), graphical ?? doc.GetImplementationText(),
            new CodeReadOptions(includeGraphicalXml, minifyGraphicalXml, network, listNetworks, toFile, outputDirectory, includeView, inlineLargeBody));

        var source = new PlcObjectSource(
            Name: doc.Name,
            Kind: doc.Kind,
            RelativePath: summary.RelativePath,
            Guid: doc.Guid,
            Declaration: shaped.Declaration,
            Implementation: shaped.Implementation,
            ImplementationLanguage: graphical is null ? doc.GetImplementationLanguage() : GraphicalCodeRenderer.LanguageOf(graphical),
            ImplementationView: shaped.ImplementationView,
            Networks: shaped.Networks,
            Network: shaped.Network,
            ImplementationFile: shaped.ImplementationFile,
            DeclarationFile: shaped.DeclarationFile,
            ImplementationLength: shaped.ImplementationLength,
            NotRenderedCount: shaped.NotRenderedCount,
            Body: shaped.Body,
            Notice: shaped.Notice);

        return Serialize(source);
    }

    [McpServerTool, Description("Searches declaration and implementation source text across the project for a substring (or, optionally, a .NET regular expression) and returns matching lines with context. " +
        "Searches the files on disk — while an XAE session is open, results can lag the IDE's unsaved state.")]
    public static string SearchPlcSource(
        PlcProjectIndex index,
        [Description("Text to search for.")] string query,
        [Description("Treat 'query' as a .NET regular expression instead of a literal substring. Default false.")] bool regex = false,
        [Description("Restrict the search to one kind: Pou, Gvl, or Dut. Omit to search all kinds.")] string? kind = null,
        [Description("Maximum number of hits to return. Default 100.")] int maxResults = 100)
    {
        if (string.IsNullOrEmpty(query))
            throw new ArgumentException("query must not be empty.", nameof(query));

        var matcher = regex
            ? (Func<string, bool>)(line => System.Text.RegularExpressions.Regex.IsMatch(line, query))
            : line => line.Contains(query, StringComparison.OrdinalIgnoreCase);

        var parsedKind = ParseKind(kind);
        var hits = new List<SearchHit>();

        foreach (var summary in index.All().Where(o => parsedKind is null || o.Kind == parsedKind))
        {
            if (hits.Count >= maxResults)
                break;

            TcPlcObjectDocument doc;
            try { doc = TcPlcObjectDocument.Load(index.ResolvePath(summary)); }
            catch { continue; } // skip files that fail to parse rather than aborting the whole search

            CollectHits(hits, summary, "Declaration", doc.GetDeclarationText(), matcher, maxResults);
            if (doc.GetImplementationText() is { } implementation)
                CollectHits(hits, summary, "Implementation", implementation, matcher, maxResults);
            else if (GraphicalCodeRenderer.Render(doc.GetGraphicalImplementationXml()) is { } view)
                // FBD/LD/SFC/CFC: search the rendered logic, so variables used in diagrams are found too.
                CollectHits(hits, summary, "ImplementationView", view, matcher, maxResults);
        }

        return Serialize(hits);
    }

    [McpServerTool, Description("Replaces the declaration block (the VAR.../END_VAR or TYPE.../END_TYPE text) of a PLC object by editing its file on disk. " +
        "While a project is open in XAE prefer write_plc_object_declaration; if this tool is used then, every XAE document of the file is closed first (unsaved edits saved) " +
        "so the IDE loads the new text. This file-based tool is meant for headless use (no IDE running). After the write the file is read again: Verified=true means it holds the new text, " +
        "otherwise Error says what it holds. The write is not known to the XAE session, so save_project and build_project do not re-check it. " +
        "Gated by the safety policy — pass dryRun=true to preview the change without writing it.")]
    public static Task<string> WritePouDeclaration(
        PlcProjectIndex index,
        SafetyGate safety,
        IOpenDocumentCloser openDocuments,
        [Description("The object's name or GUID.")] string nameOrGuid,
        [Description("The complete new declaration text to write, replacing the existing block verbatim. Give this or newDeclarationTextFile.")] string? newDeclarationText = null,
        [Description("Disambiguation hint: Pou, Gvl, or Dut.")] string? kind = null,
        [Description("If true, compute and return the change without writing it. Default false.")] bool dryRun = false,
        [Description("Absolute local path of a .txt, .st or .xml file (UTF-8) holding the new declaration, instead of newDeclarationText. The file is only read.")] string? newDeclarationTextFile = null,
        CancellationToken cancellationToken = default)
        => ApplyEdit(index, safety, openDocuments, nameOrGuid, ParseKind(kind), DeclarationEditor.Region.Declaration,
            ToolFilePaths.TextOrFile(newDeclarationText, newDeclarationTextFile, nameof(newDeclarationText), nameof(newDeclarationTextFile)), dryRun, cancellationToken);

    [McpServerTool, Description("Replaces the implementation body (the executable ST code) of a POU by editing its file on disk. GVLs and DUTs have no implementation and will be rejected. " +
        "While a project is open in XAE prefer write_plc_object_implementation; if this tool is used then, every XAE document of the file is closed first (unsaved edits saved) " +
        "so the IDE loads the new text. This file-based tool is meant for headless use (no IDE running). After the write the file is read again: Verified=true means it holds the new text, " +
        "otherwise Error says what it holds. The write is not known to the XAE session, so save_project and build_project do not re-check it. " +
        "Gated by the safety policy — pass dryRun=true to preview the change without writing it.")]
    public static Task<string> WritePouImplementation(
        PlcProjectIndex index,
        SafetyGate safety,
        IOpenDocumentCloser openDocuments,
        [Description("The POU's name or GUID.")] string nameOrGuid,
        [Description("The complete new implementation source text to write, replacing the existing body verbatim. Give this or newImplementationTextFile.")] string? newImplementationText = null,
        [Description("If true, compute and return the change without writing it. Default false.")] bool dryRun = false,
        [Description("Absolute local path of a .st, .txt or .xml file (UTF-8) holding the new implementation, instead of newImplementationText. The file is only read.")] string? newImplementationTextFile = null,
        CancellationToken cancellationToken = default)
        => ApplyEdit(index, safety, openDocuments, nameOrGuid, PlcObjectKind.Pou, DeclarationEditor.Region.Implementation,
            ToolFilePaths.TextOrFile(newImplementationText, newImplementationTextFile, nameof(newImplementationText), nameof(newImplementationTextFile)), dryRun, cancellationToken);

    [McpServerTool, Description("Returns the project's POU/GVL/DUT objects grouped by folder, mirroring the on-disk layout of the PLC project tree. " +
        "While an XAE session is open, prefer GetProjectTree — it reflects the IDE's live tree, including unsaved structural changes.")]
    public static string GetProjectStructure(PlcProjectIndex index)
    {
        var tree = index.All()
            .GroupBy(o => Path.GetDirectoryName(o.RelativePath)?.Replace('\\', '/') ?? string.Empty)
            .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g => new
            {
                Folder = g.Key,
                Objects = g.OrderBy(o => o.Name, StringComparer.OrdinalIgnoreCase)
                           .Select(o => new { o.Name, Kind = o.Kind.ToString(), o.RelativePath, o.Guid })
                           .ToArray(),
            })
            .ToArray();

        return Serialize(tree);
    }

    private static async Task<string> ApplyEdit(
        PlcProjectIndex index,
        SafetyGate safety,
        IOpenDocumentCloser openDocuments,
        string nameOrGuid,
        PlcObjectKind? kindHint,
        DeclarationEditor.Region region,
        string newText,
        bool dryRun,
        CancellationToken cancellationToken)
    {
        var summary = ResolveSingle(index, nameOrGuid, kindHint);
        var decision = safety.CheckSourceEdit(summary.RelativePath);

        if (!decision.IsAllowed)
        {
            return Serialize(new EditResult(Changed: false, Applied: false, summary.RelativePath, DiffPreview: null,
                Warnings: [decision.Reason]));
        }

        var path = index.ResolvePath(summary);
        // Close the file's XAE tab first (saving its edits), so the IDE reloads the file instead of keeping the
        // old text; then read the file, which now includes those edits.
        var closed = dryRun ? null : await openDocuments.CloseIfOpenAsync(path, cancellationToken);
        var doc = TcPlcObjectDocument.Load(path);

        var result = DeclarationEditor.Plan(doc, region, newText, dryRun, apply: d =>
        {
            if (region == DeclarationEditor.Region.Declaration) d.SetDeclarationText(newText);
            else d.SetImplementationText(newText);
            d.Save();
        });

        if (result.Applied)
        {
            index.Invalidate();
            // Read the file again: the write is only reported as verified when the file holds the new text (an
            // IDE that still had the file open can write its own copy back over it).
            var check = VerifySaved(path, region, newText);
            result = result with
            {
                Verified = check.Matches,
                Error = check.Matches ? null
                    : $"The file was written, but reading it back shows that {check.Detail}. If the project is open in XAE, the IDE may have written its own copy; " +
                      "read the object and write again (with XAE open, use write_plc_object_declaration / write_plc_object_implementation).",
            };
        }

        return Serialize(result with { Warnings = [.. result.Warnings, decision.Reason, .. closed is null ? Array.Empty<string>() : [closed]] });
    }

    /// <summary>Compares a region of the saved file with the text that was written into it.</summary>
    public static PlcTextCheck VerifySaved(string path, DeclarationEditor.Region region, string written)
    {
        string? stored;
        try
        {
            var saved = TcPlcObjectDocument.Load(path);
            stored = region == DeclarationEditor.Region.Declaration ? saved.GetDeclarationText() : saved.GetImplementationText();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException or InvalidOperationException or FormatException)
        {
            return new PlcTextCheck(false, "unknown", 0, $"the file could not be read back ({ex.Message})");
        }
        return PlcCodeComparison.Check(written, stored);
    }

    private static void CollectHits(List<SearchHit> hits, PlcObjectSummary summary, string region, string text, Func<string, bool> matcher, int maxResults)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n');
        for (var i = 0; i < lines.Length && hits.Count < maxResults; i++)
        {
            if (matcher(lines[i]))
                hits.Add(new SearchHit(summary.Name, summary.Kind, summary.RelativePath, region, i + 1, lines[i].Trim()));
        }
    }

    private static PlcObjectSummary ResolveSingle(PlcProjectIndex index, string nameOrGuid, PlcObjectKind? kind)
    {
        var matches = index.Find(nameOrGuid, kind);
        return matches.Count switch
        {
            0 => throw new InvalidOperationException($"No PLC object found matching '{nameOrGuid}'" + (kind is { } k ? $" of kind {k}" : "") + "."),
            1 => matches[0],
            _ => throw new InvalidOperationException(
                $"'{nameOrGuid}' matches {matches.Count} objects ({string.Join(", ", matches.Select(m => $"{m.Name} [{m.Kind}] at {m.RelativePath}"))}). " +
                "Narrow the search with an exact name, a GUID, or a 'kind' hint."),
        };
    }

    private static PlcObjectKind? ParseKind(string? kind) =>
        string.IsNullOrWhiteSpace(kind) ? null : Enum.Parse<PlcObjectKind>(kind, ignoreCase: true);

    private static string Serialize<T>(T value) => PlcToolJson.Serialize(value);
}
