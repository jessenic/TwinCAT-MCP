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
        "Each POU lists its Members (actions, methods, properties with Get and Set, transitions) with kind, GUID and language; the file tools address a member as Object.Member, " +
        "for example FB_Sample.M_Calc or FB_Sample.P_Value.Get. " +
        "The index follows the solution opened via OpenXaeProject (else the server's working directory); while an XAE session is open, on-disk files can lag the IDE's unsaved state — prefer GetProjectTree there.")]
    public static string ListPlcObjects(
        PlcProjectIndex index,
        [Description("Case-insensitive substring to match against object names and member addresses (FB_Sample.M_Calc). Omit to list everything.")] string? namePattern = null,
        [Description("Restrict to one kind: Pou, Gvl, or Dut. Omit to include all kinds.")] string? kind = null,
        [Description("List each POU's members. Default true.")] bool includeMembers = true)
    {
        var parsedKind = ParseKind(kind);
        IEnumerable<PlcObjectSummary> objects = index.All();

        if (parsedKind is { } k)
            objects = objects.Where(o => o.Kind == k);
        if (!string.IsNullOrWhiteSpace(namePattern))
            objects = objects.Where(o => o.Name.Contains(namePattern, StringComparison.OrdinalIgnoreCase)
                || (o.Members ?? []).Any(m => $"{o.Name}.{m.Name}".Contains(namePattern, StringComparison.OrdinalIgnoreCase)));
        if (!includeMembers)
            objects = objects.Select(o => o with { Members = null });

        return Serialize(objects.OrderBy(o => o.RelativePath, StringComparer.OrdinalIgnoreCase).ToArray());
    }

    [McpServerTool, Description("Reads the full declaration (and, for POUs, implementation) source text of a PLC object or of one of its members, identified by name or GUID, from its file on disk. " +
        "A member is addressed as Object.Member: FB_Sample.ActStart (action), FB_Sample.M_Calc (method), FB_Sample.P_Value.Get (property accessor), PRG_Seq.T_Done (SFC transition); " +
        "a member's GUID works too. An object read lists its Members. FileSha256 is the SHA-256 of the file as read: pass it as expectedFileSha256 to write_pou_declaration or write_pou_implementation. " +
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
        var target = PlcTarget.Resolve(index, nameOrGuid, ParseKind(kind));
        var summary = target.Object;
        var doc = TcPlcObjectDocument.Load(index.ResolvePath(summary));
        var member = target.MemberPath;
        var graphical = doc.GetGraphicalImplementationXml(member);
        var declaration = target.IsMember ? doc.TryGetDeclarationText(member) : doc.GetDeclarationText();
        var shaped = PlcCodeOutput.Shape(target.Address, declaration, graphical ?? doc.GetImplementationText(member),
            new CodeReadOptions(includeGraphicalXml, minifyGraphicalXml, network, listNetworks, toFile, outputDirectory, includeView, inlineLargeBody));
        var members = target.IsMember ? null : doc.Members();

        var source = new PlcObjectSource(
            Name: target.Address,
            Kind: doc.Kind,
            RelativePath: summary.RelativePath,
            Guid: target.Member is { } m ? m.Guid ?? "" : doc.Guid,
            Declaration: shaped.Declaration,
            Implementation: shaped.Implementation,
            ImplementationLanguage: graphical is null ? doc.GetImplementationLanguage(member) : GraphicalCodeRenderer.LanguageOf(graphical),
            ImplementationView: shaped.ImplementationView,
            Networks: shaped.Networks,
            Network: shaped.Network,
            ImplementationFile: shaped.ImplementationFile,
            DeclarationFile: shaped.DeclarationFile,
            ImplementationLength: shaped.ImplementationLength,
            NotRenderedCount: shaped.NotRenderedCount,
            Body: shaped.Body,
            Notice: shaped.Notice,
            Member: target.Member?.Name,
            MemberKind: target.Member?.Kind,
            Members: members is { Count: > 0 } ? members : null,
            FileSha256: doc.FileSha256);

        return Serialize(source);
    }

    [McpServerTool, Description("Searches declaration and implementation source text across the project for a substring (or, optionally, a .NET regular expression) and returns matching lines with context. " +
        "Members are searched too (actions, methods, property accessors, transitions); a hit in a member has Name Object.Member and MemberKind. " +
        "FBD, LD, SFC and CFC bodies are searched in their rendered view (Region ImplementationView). " +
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

            SearchElement(hits, summary, doc, [], doc.Name, null, matcher, maxResults);
            IReadOnlyList<PlcMemberInfo> members;
            try { members = doc.Members(); }
            catch (InvalidDataException) { continue; }
            foreach (var member in members)
            {
                if (hits.Count >= maxResults)
                    break;
                SearchElement(hits, summary, doc, member.Name.Split('.'), $"{doc.Name}.{member.Name}", member.Kind, matcher, maxResults);
            }
        }

        return Serialize(hits);
    }

    private static void SearchElement(List<SearchHit> hits, PlcObjectSummary summary, TcPlcObjectDocument doc, IReadOnlyList<string> member,
        string address, string? memberKind, Func<string, bool> matcher, int maxResults)
    {
        try
        {
            if (doc.TryGetDeclarationText(member) is { } declaration)
                CollectHits(hits, summary, address, memberKind, "Declaration", declaration, matcher, maxResults);
            if (doc.GetImplementationText(member) is { } implementation)
                CollectHits(hits, summary, address, memberKind, "Implementation", implementation, matcher, maxResults);
            else if (GraphicalCodeRenderer.Render(doc.GetGraphicalImplementationXml(member)) is { } view)
                // FBD/LD/SFC/CFC: search the rendered logic, so variables used in diagrams are found too.
                CollectHits(hits, summary, address, memberKind, "ImplementationView", view, matcher, maxResults);
        }
        catch (Exception ex) when (ex is InvalidDataException or System.Xml.XmlException or FormatException or InvalidOperationException)
        {
            // A body the renderer cannot read is skipped rather than aborting the whole search.
        }
    }

    private const string WriteProtocol =
        "A member is addressed as Object.Member (FB_Sample.M_Calc, FB_Sample.ActStart, FB_Sample.P_Value.Get, an SFC transition PRG_Seq.T_Done) or by its GUID. " +
        "Stale check: pass expectedFileSha256 (FileSha256 from read_pou_source); a file that changed since is not written and the result has Conflict=true and CurrentFileSha256. " +
        "Without it, the file's hash at the start of the call is the reference: a file that changes before the replace (for example when closing an XAE tab saves unsaved edits) is a Conflict too. " +
        "Only the one element changes in the file; the byte order mark, line ends, character references and the other members keep their exact bytes. " +
        "This file-based tool is for headless use (no IDE has the solution open). While an XAE session has the solution open, use write_plc_object_declaration / write_plc_object_implementation; " +
        "if this tool is used then, every XAE document of the file is closed first (a tab with unsaved edits is saved, which makes the call a Conflict). " +
        "After the write the file is read again: Verified=true means it holds the new text, otherwise Error says what it holds. " +
        "The write is not known to the XAE session, so save_project and build_project do not re-check it. Gated by the safety policy; dryRun=true previews the change without writing it.";

    [McpServerTool, Description("Replaces the declaration block (the VAR.../END_VAR or TYPE.../END_TYPE text) of a PLC object or member by editing its file on disk. " + WriteProtocol)]
    public static Task<string> WritePouDeclaration(
        PlcProjectIndex index,
        SafetyGate safety,
        IOpenDocumentCloser openDocuments,
        [Description("The object's name or GUID, or a member as Object.Member (FB_Sample.M_Calc).")] string nameOrGuid,
        [Description("The complete new declaration text to write, replacing the existing block verbatim. Give this or newDeclarationTextFile.")] string? newDeclarationText = null,
        [Description("Disambiguation hint: Pou, Gvl, or Dut.")] string? kind = null,
        [Description("If true, compute and return the change without writing it. Default false.")] bool dryRun = false,
        [Description("Absolute local path of a .txt, .st or .xml file (UTF-8) holding the new declaration, instead of newDeclarationText. The file is only read.")] string? newDeclarationTextFile = null,
        [Description("FileSha256 from read_pou_source. When the file changed since, nothing is written and the result has Conflict=true.")] string? expectedFileSha256 = null,
        CancellationToken cancellationToken = default)
        => ApplyEdit(index, safety, openDocuments, nameOrGuid, ParseKind(kind), DeclarationEditor.Region.Declaration,
            ToolFilePaths.TextOrFile(newDeclarationText, newDeclarationTextFile, nameof(newDeclarationText), nameof(newDeclarationTextFile)), dryRun,
            expectedFileSha256, allowRemoval: null, cancellationToken);

    [McpServerTool, Description("Replaces the implementation body of a POU or member by editing its file on disk. GVLs, DUTs and properties have no implementation and are rejected (write a property's Get or Set). " +
        "An ST body takes ST text. An FBD, LD, CFC or SFC body takes XML with the same root (NWL, CFC or SFC) as read_pou_source returns it with includeGraphicalXml=true; ST never replaces a diagram. " +
        "A graphical body is checked like write_plc_object_implementation: the format rules (only a violation the edit introduces is refused), the server's repairs (listed in Repairs), " +
        "and the removal guard: a body that drops a network, box, operand, box input, flag, CFC element or connection, or an SFC step, transition, jump, branch or action association, " +
        "is refused unless allowRemoval equals RemovalCount from a dry run. " +
        "An SFC body must keep a valid chart: one initial step, unique step names, steps and transitions alternating, jumps to existing steps, branch shapes as XAE writes them. The new body replaces the old one in the file text; everything outside it keeps its bytes. " + WriteProtocol)]
    public static Task<string> WritePouImplementation(
        PlcProjectIndex index,
        SafetyGate safety,
        IOpenDocumentCloser openDocuments,
        [Description("The POU's name or GUID, or a member as Object.Member (FB_Sample.ActStart, FB_Sample.P_Value.Get).")] string nameOrGuid,
        [Description("The complete new implementation to write, replacing the existing body: ST text, or the body XML for FBD/LD/CFC/SFC. Give this or newImplementationTextFile.")] string? newImplementationText = null,
        [Description("If true, compute and return the change without writing it. Default false.")] bool dryRun = false,
        [Description("Absolute local path of a .st, .txt or .xml file (UTF-8) holding the new implementation, instead of newImplementationText. The file is only read.")] string? newImplementationTextFile = null,
        [Description("FileSha256 from read_pou_source. When the file changed since, nothing is written and the result has Conflict=true.")] string? expectedFileSha256 = null,
        [Description("FBD/LD/CFC: the number of removals the write may make, as RemovalCount from a dry run. Omit when nothing is to be removed.")] int? allowRemoval = null,
        CancellationToken cancellationToken = default)
        => ApplyEdit(index, safety, openDocuments, nameOrGuid, PlcObjectKind.Pou, DeclarationEditor.Region.Implementation,
            ToolFilePaths.TextOrFile(newImplementationText, newImplementationTextFile, nameof(newImplementationText), nameof(newImplementationTextFile)), dryRun,
            expectedFileSha256, allowRemoval, cancellationToken);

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

    /// <summary>
    /// The file write protocol: resolve the object or member, load the file and take its hash, check the expected
    /// hash, plan and validate the change on the loaded text, close the file's XAE documents, check that the file is
    /// still the one loaded, replace it (the hash is checked once more just before), read it back.
    /// </summary>
    public static async Task<EditResult> WriteAsync(
        PlcProjectIndex index,
        SafetyGate safety,
        IOpenDocumentCloser openDocuments,
        string nameOrGuid,
        PlcObjectKind? kindHint,
        DeclarationEditor.Region region,
        string newText,
        bool dryRun,
        string? expectedFileSha256,
        int? allowRemoval,
        CancellationToken cancellationToken)
    {
        var target = PlcTarget.Resolve(index, nameOrGuid, kindHint);
        var relativePath = target.Object.RelativePath;
        var decision = safety.CheckSourceEdit(target.IsMember ? $"{relativePath} ({target.Address})" : relativePath);

        if (!decision.IsAllowed)
            return new EditResult(Changed: false, Applied: false, relativePath, DiffPreview: null, Warnings: [decision.Reason], Target: target.Address);

        var path = index.ResolvePath(target.Object);
        var doc = TcPlcObjectDocument.Load(path);
        var loaded = doc.FileSha256;
        var expected = string.IsNullOrWhiteSpace(expectedFileSha256) ? null : expectedFileSha256.Trim();

        if (expected is not null && !string.Equals(expected, loaded, StringComparison.OrdinalIgnoreCase))
            return Conflict($"'{relativePath}' changed since it was read (expected SHA-256 {Short(expected)}, now {Short(loaded)}). " +
                            "Nothing was written. Read the object again and redo the edit on the current text.", loaded, []);

        // FBD/LD rules that depend on the build use the build the project pins; without a pin it is unknown (the safe side).
        var plan = PlcFileEdit.Plan(doc, target, region, newText, allowRemoval, TwinCatBuilds.PinnedBuildFor(path));
        var warnings = new List<string>(plan.Warnings);

        if (plan.Refusal is not null)
            return new EditResult(Changed: false, Applied: false, relativePath, DiffPreview: null, [.. warnings, decision.Reason], Error: plan.Refusal,
                Target: target.Address, FileSha256Before: loaded, Repairs: plan.Repairs, Removals: plan.Removals, RemovalCount: plan.RemovalCount);
        if (plan.Unchanged)
            return new EditResult(Changed: false, Applied: false, relativePath, DiffPreview: null, [.. warnings, decision.Reason],
                Target: target.Address, FileSha256Before: loaded, FileSha256After: loaded, Repairs: plan.Repairs);

        // The change is made in memory first: text the file cannot store is refused before XAE is touched.
        plan.Apply!(doc);
        var after = TcPlcObjectDocument.Sha256(doc.RenderBytes());

        if (dryRun)
        {
            warnings.Add("Dry run: nothing was written. If the file is open in XAE, the real run closes its documents first; " +
                         "when that saves unsaved edits, the file changes and the write is refused as a Conflict.");
            return new EditResult(Changed: true, Applied: false, relativePath, plan.Diff, [.. warnings, decision.Reason], Target: target.Address,
                FileSha256Before: loaded, FileSha256After: after, Repairs: plan.Repairs, Removals: plan.Removals, RemovalCount: plan.RemovalCount);
        }

        // Close every XAE document of the file, so the IDE does not keep the old text and write it back later. Not
        // cancellable once started: a close that saves a tab must finish and be accounted for.
        var closed = await openDocuments.CloseIfOpenAsync(path, CancellationToken.None);
        var notes = closed is null ? new List<string>() : [closed];
        var now = TcPlcObjectDocument.HashFile(path);
        if (!string.Equals(now, loaded, StringComparison.OrdinalIgnoreCase))
            return Conflict(closed is not null
                ? $"Closing '{Path.GetFileName(path)}' in XAE saved changes that were not on disk yet (now {Short(now)}). Nothing was written. " +
                  "Read the object again and redo the edit on top of that version."
                : $"'{relativePath}' changed on disk during the call (now {Short(now)}). Nothing was written. Read the object again and redo the edit.", now, notes);
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            doc.Save(expectedFileSha256: loaded);
        }
        catch (PlcFileChangedException ex)
        {
            return Conflict($"'{relativePath}' changed on disk just before the replace (now {Short(ex.CurrentSha256)}). Nothing was written. " +
                            "Read the object again and redo the edit.", ex.CurrentSha256, notes);
        }

        // From here on the write has happened: it is reported, never turned into a cancellation.
        index.Invalidate();
        // Read the file again: the write is only reported as verified when the file holds the new text (an IDE that
        // still had the file open can write its own copy back over it).
        var check = VerifySaved(path, region, plan.Written, target.MemberPath);
        string? stored = null;
        try { stored = TcPlcObjectDocument.HashFile(path); }
        catch (IOException) { }
        return new EditResult(Changed: true, Applied: true, relativePath, plan.Diff, [.. warnings, decision.Reason, .. notes],
            Verified: check.Matches,
            Error: check.Matches ? null
                : $"The file was written, but reading it back shows that {check.Detail}. If the project is open in XAE, the IDE may have written its own copy; " +
                  "read the object and write again (with XAE open, use write_plc_object_declaration / write_plc_object_implementation).",
            Target: target.Address, FileSha256Before: loaded, FileSha256After: stored ?? after,
            Repairs: plan.Repairs, Removals: plan.Removals, RemovalCount: plan.RemovalCount);

        EditResult Conflict(string message, string current, IReadOnlyList<string> extra)
            => new(Changed: false, Applied: false, relativePath, DiffPreview: null, [.. extra, decision.Reason], Error: message,
                Target: target.Address, FileSha256Before: loaded, Conflict: true, CurrentFileSha256: current);
    }

    private static async Task<string> ApplyEdit(PlcProjectIndex index, SafetyGate safety, IOpenDocumentCloser openDocuments, string nameOrGuid,
        PlcObjectKind? kindHint, DeclarationEditor.Region region, string newText, bool dryRun, string? expectedFileSha256, int? allowRemoval,
        CancellationToken cancellationToken)
        => Serialize(await WriteAsync(index, safety, openDocuments, nameOrGuid, kindHint, region, newText, dryRun, expectedFileSha256, allowRemoval, cancellationToken));

    private static string Short(string hash) => hash.Length > 12 ? hash[..12] : hash;

    /// <summary>Compares a region of the saved file (of the object, or of the member at <paramref name="memberPath"/>) with the text that was written into it.</summary>
    public static PlcTextCheck VerifySaved(string path, DeclarationEditor.Region region, string written, IReadOnlyList<string>? memberPath = null)
    {
        string? stored;
        try
        {
            var saved = TcPlcObjectDocument.Load(path);
            stored = region == DeclarationEditor.Region.Declaration
                ? saved.GetDeclarationText(memberPath)
                : saved.GetGraphicalImplementationXml(memberPath) ?? saved.GetImplementationText(memberPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException or InvalidOperationException or FormatException)
        {
            return new PlcTextCheck(false, "unknown", 0, $"the file could not be read back ({ex.Message})");
        }
        return PlcCodeComparison.Check(written, stored);
    }

    private static void CollectHits(List<SearchHit> hits, PlcObjectSummary summary, string address, string? memberKind, string region, string text,
        Func<string, bool> matcher, int maxResults)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n');
        for (var i = 0; i < lines.Length && hits.Count < maxResults; i++)
        {
            if (matcher(lines[i]))
                hits.Add(new SearchHit(address, summary.Kind, summary.RelativePath, region, i + 1, lines[i].Trim(), memberKind));
        }
    }

    private static PlcObjectKind? ParseKind(string? kind) =>
        string.IsNullOrWhiteSpace(kind) ? null : Enum.Parse<PlcObjectKind>(kind, ignoreCase: true);

    private static string Serialize<T>(T value) => PlcToolJson.Serialize(value);
}
